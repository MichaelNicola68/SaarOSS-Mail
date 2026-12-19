// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record MailboxDetails(MailboxFolder Folder, int Messages, int Unread, uint Validity);
public sealed record MailboxNameChange(string Path, char Separator);

public sealed partial class MailService
{
    public async Task<MailboxFolder[]> ListMailboxesAsync(AccountConfig account, CancellationToken token = default)
    {
        using var client = await ConnectImapAsync(account, token);
        return await ImapReadSupport.ListMailboxesAsync(client, token);
    }

    public async Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> ReadNavigationAsync(AccountConfig account, CancellationToken token)
    {
        using var client = await ConnectImapAsync(account, token);
        var folders = await ImapReadSupport.ListMailboxesAsync(client, token);
        var unread = await ImapReadSupport.GetUnreadCountsAsync(client, folders.Where(folder => folder.Selectable).Select(folder => folder.Path), token);
        return (folders, unread);
    }

    public async Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, string path, CancellationToken token = default)
    {
        using var client = await ConnectImapAsync(account, token);
        var folder = await client.GetFolderAsync(path, token);
        RequireSelectable(Describe(client, folder));
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        var validity = folder.UidValidity;
        if (folder.Count > MailboxSnapshot.Limit)
            throw new MailboxRequestException("Mehr als 100.000 Nachrichten können pro Ordneraktion nicht erfasst werden. Wähle einen kleineren Bereich.");
        var ids = await folder.SearchAsync(SearchQuery.All, token);
        if (validity != folder.UidValidity || ids.Any(uid => uid.Validity != 0 && uid.Validity != validity)) throw new MailboxChangedException();
        return new(new(account.Id, folder.FullName, validity), ids.Select(uid => uid.Id));
    }

    public async Task<MailboxDetails> InspectMailboxAsync(AccountConfig account, string path, CancellationToken token = default)
    {
        using var client = await ConnectImapAsync(account, token);
        var folder = await client.GetFolderAsync(path, token);
        var info = Describe(client, folder);
        if (!info.Selectable) return new(info, -1, -1, 0);
        await folder.StatusAsync(StatusItems.Count | StatusItems.Unread | StatusItems.UidValidity, token);
        return new(info, folder.Count, folder.Unread, folder.UidValidity);
    }

    public async Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role,
        CancellationToken token = default)
    {
        using var client = await ConnectImapAsync(account, token);
        RequireMove(client);
        var folder = path is not null ? await client.GetFolderAsync(path, token) : role == MailboxRole.Inbox ? client.Inbox :
            FindSpecialFolder(client, SpecialForRole(role));
        if (folder is null) throw new MailboxRequestException("Der Server stellt den benötigten Zielordner nicht bereit.");
        RequireSelectable(Describe(client, folder));
        if (await TryReadAccessRightsAsync(client, folder, token) is { } rights && !rights.Contains(AccessRight.AppendMessages))
            throw new MailboxRequestException("Der Server erlaubt das Einfügen in den ausgewählten Zielordner nicht.");
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        if (folder.UidValidity == 0) throw new MailboxRequestException("Der Server hat die Kennung des Zielordners nicht bestätigt.");
        var expectedRole = role == MailboxRole.Custom ? (MailboxRole?)null : role;
        if (expectedRole.HasValue && Describe(client, folder).Role != expectedRole) throw new MailboxChangedException();
        return new(folder.FullName, folder.UidValidity, account.Id, expectedRole);
    }

    public async Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot,
        MailboxAction action, MailboxTarget? target = null, IProgress<int>? progress = null,
        ICollection<MoveReceipt>? receipts = null, CancellationToken token = default, MailboxRole? expectedSource = null)
    {
        if (account.Id != snapshot.Mailbox.AccountId || !Enum.IsDefined(action) ||
            (action == MailboxAction.Move) != (target is not null) || target?.Path == snapshot.Mailbox.Path ||
            target is { AccountId.Length: > 0 } scoped && scoped.AccountId != account.Id)
            throw new MailboxRequestException("Das Konto, der Quellordner oder das Ziel passt nicht zur bestätigten Aktion.");
        if (snapshot.Uids.Count == 0) return new(0);
        await _writeActionGate.WaitAsync(token);
        try
        {
            using var client = await ConnectImapAsync(account, token);
            using var verifier = target is null ? null : await ConnectImapAsync(account, token);
            var source = await client.GetFolderAsync(snapshot.Mailbox.Path, token);
            var sourceInfo = Describe(client, source);
            RequireSelectable(sourceInfo);
            if (!StringComparer.Ordinal.Equals(source.FullName, snapshot.Mailbox.Path)) throw new MailboxChangedException();
            if (expectedSource.HasValue && sourceInfo.Role != expectedSource.Value)
                throw new MailboxRequestException("Die Rolle des Quellordners wurde vom Server nicht mehr bestätigt.");
            IMailFolder? destination = null;
            IMailFolder? verification = null;
            if (target is not null)
            {
                RequireMove(client);
                destination = await client.GetFolderAsync(target.Path, token);
                if (ReferenceEquals(destination, source)) throw new MailboxRequestException("Quelle und Ziel sind derselbe Ordner.");
                verification = await verifier!.GetFolderAsync(target.Path, token);
                var verifiedRole = Describe(verifier, verification);
                RequireSelectable(verifiedRole);
                if (!StringComparer.Ordinal.Equals(destination.FullName, target.Path) || !StringComparer.Ordinal.Equals(verification.FullName, target.Path))
                    throw new MailboxChangedException();
                if (target.ExpectedRole is { } role && verifiedRole.Role != role) throw new MailboxChangedException();
                if (await TryReadAccessRightsAsync(verifier, verification, token) is { } permissions && !permissions.Contains(AccessRight.AppendMessages))
                    throw new MailboxRequestException("Der Server erlaubt das Einfügen im Zielordner nicht mehr.");
                await verification.OpenAsync(FolderAccess.ReadOnly, token);
                if (verification.UidValidity != target.Validity) throw new MailboxChangedException();
            }
            if (await source.OpenAsync(FolderAccess.ReadWrite, token) != FolderAccess.ReadWrite)
                throw new MailboxRequestException("Der Server erlaubt für diesen Ordner nur Lesezugriff.");
            if (source.UidValidity != snapshot.Mailbox.Validity) throw new MailboxChangedException();
            var flag = action is MailboxAction.Read or MailboxAction.Unread ? MessageFlags.Seen : MessageFlags.Flagged;
            var rights = await TryReadAccessRightsAsync(client, source, token);
            if (target is not null && rights is not null &&
                (!rights.Contains(AccessRight.SetMessageDeleted) || !rights.Contains(AccessRight.ExpungeFolder)))
                throw new MailboxRequestException("Der Server meldet fehlende Verschieberechte im Quellordner.");
            var required = flag == MessageFlags.Seen ? AccessRight.SetMessageSeen : AccessRight.SetMessageFlags;
            if (target is null && (!source.PermanentFlags.HasFlag(flag) || rights is not null && !rights.Contains(required)))
                throw new MailboxRequestException("Der Server erlaubt diese Kennzeichnung im gewählten Ordner nicht.");
            var transport = new ImapBatchTransport(snapshot.Mailbox, source, action, flag, target, destination, verification, receipts);
            return await MailboxBatch.ExecuteAsync(snapshot, transport, progress, token);
        }
        finally { _writeActionGate.Release(); }
    }

    public async Task<MailboxNameChange> ChangeMailboxAsync(AccountConfig account, string path, string name, bool rename, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new MailboxRequestException("Gib einen Ordnernamen mit höchstens 120 Zeichen ein.");
        await _writeActionGate.WaitAsync(token);
        try
        {
            using var client = await ConnectImapAsync(account, token);
            var folder = await client.GetFolderAsync(path, token);
            var info = Describe(client, folder);
            if (folder.DirectorySeparator != '\0' && name.Contains(folder.DirectorySeparator))
                throw new MailboxRequestException("Der Name darf kein Ordnertrennzeichen des Servers enthalten.");
            if (rename)
            {
                if (info is not { Role: MailboxRole.Custom, Selectable: true } || folder.ParentFolder is null)
                    throw new MailboxRequestException("Systemordner und nicht auswählbare Ordner werden nicht umbenannt.");
                if (folder.Name == name) throw new MailboxRequestException("Der Ordner trägt diesen Namen bereits.");
                var parents = new Queue<IMailFolder>();
                parents.Enqueue(folder);
                var seen = new HashSet<string>(StringComparer.Ordinal) { folder.FullName };
                while (parents.TryDequeue(out var parent))
                {
                    if (parent.Attributes.HasFlag(FolderAttributes.NoInferiors) || parent.Attributes.HasFlag(FolderAttributes.HasNoChildren)) continue;
                    foreach (var child in await parent.GetSubfoldersAsync(false, token))
                    {
                        if (!seen.Add(child.FullName)) continue;
                        if (seen.Count > 2000 || Describe(client, child).Role != MailboxRole.Custom)
                            throw new MailboxRequestException("Die Unterordner enthalten geschützte Ordner oder überschreiten die Prüfgrenze von 2.000 Ordnern.");
                        parents.Enqueue(child);
                    }
                }
                await folder.RenameAsync(folder.ParentFolder, name, token);
                return new(folder.FullName, folder.DirectorySeparator);
            }
            if (!info.AllowsChildren) throw new MailboxRequestException("Der Server erlaubt unter diesem Ordner keine Unterordner.");
            var created = await folder.CreateAsync(name, true, token);
            return created is not null ? new(created.FullName, created.DirectorySeparator) :
                throw new MailboxRequestException("Der Server hat die Anlage nicht eindeutig bestätigt. Bitte Ordnerliste neu abrufen.");
        }
        finally { _writeActionGate.Release(); }
    }

    private static void RequireSelectable(MailboxFolder folder)
    {
        if (!folder.Selectable) throw new MailboxRequestException("Dieser Serverordner lässt sich nicht als Nachrichtenordner öffnen.");
    }

    private static void RequireMove(ImapClient client)
    {
        if (!SupportsNativeMove(client))
            throw new MailboxRequestException("Der Server unterstützt kein direktes MOVE mit UIDPLUS. Verschieben ist für dieses Konto deaktiviert.");
    }

    private static bool SupportsNativeMove(ImapClient client) =>
        client.Capabilities.Contains(ImapCapability.Move) && client.Capabilities.Contains(ImapCapability.UidPlus);

    private static async Task<MailboxActionSupport> InspectActionSupportAsync(ImapClient client, IMailFolder folder,
        CancellationToken token)
    {
        var accepted = folder.AcceptedFlags;
        var nativeMove = SupportsNativeMove(client);
        var rights = await TryReadAccessRightsAsync(client, folder, token);
        var sourceMoveAllowed = rights is null ||
            rights.Contains(AccessRight.SetMessageDeleted) && rights.Contains(AccessRight.ExpungeFolder);
        return new MailboxActionSupport(
            (accepted == MessageFlags.None || accepted.HasFlag(MessageFlags.Seen)) && (rights?.Contains(AccessRight.SetMessageSeen) ?? true),
            (accepted == MessageFlags.None || accepted.HasFlag(MessageFlags.Flagged)) && (rights?.Contains(AccessRight.SetMessageFlags) ?? true),
            nativeMove, sourceMoveAllowed,
            nativeMove && sourceMoveAllowed && await IsUsableTargetAsync(SpecialFolder.Archive),
            nativeMove && sourceMoveAllowed && await IsUsableTargetAsync(SpecialFolder.Trash),
            nativeMove && sourceMoveAllowed && await IsUsableTargetAsync(SpecialFolder.Junk),
            await InspectTrashPurgeSupportAsync(client, Describe(client, folder).Role == MailboxRole.Trash
                ? folder : FindSpecialFolder(client, SpecialFolder.Trash), token));

        async Task<bool> IsUsableTargetAsync(SpecialFolder role)
        {
            var target = FindSpecialFolder(client, role);
            return target is not null && Describe(client, target).Selectable &&
                ((await TryReadAccessRightsAsync(client, target, token))?.Contains(AccessRight.AppendMessages) ?? true);
        }
    }

    private static async Task<AccessRights?> TryReadAccessRightsAsync(ImapClient client, IMailFolder folder, CancellationToken token)
    {
        if (!client.Capabilities.Contains(ImapCapability.Acl)) return null;
        try { return await folder.GetMyAccessRightsAsync(token); }
        catch (Exception error) when (error is NotSupportedException or ImapCommandException) { return null; }
    }

    private sealed class ImapBatchTransport(MailboxIdentity identity, IMailFolder source, MailboxAction action, MessageFlags flag,
        MailboxTarget? target, IMailFolder? destination, IMailFolder? verification, ICollection<MoveReceipt>? receipts) : IMailboxBatchTransport
    {
        public uint Validity => source.UidValidity;
        private UniqueId[] SourceIds(uint[] uids) => uids.Select(uid => new UniqueId(identity.Validity, uid)).ToArray();

        public async Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token) =>
            (await source.FetchAsync(SourceIds(uids), MessageSummaryItems.UniqueId, token)).Select(item => item.UniqueId.Id).ToArray();

        public async Task<MailboxStep> ApplyAsync(uint[] uids, CancellationToken token)
        {
            if (source.UidValidity != identity.Validity) throw new MailboxChangedException();
            if (target is null)
            {
                var ids = SourceIds(uids);
                var enabled = action is MailboxAction.Read or MailboxAction.Flag;
                if (enabled) await source.AddFlagsAsync(ids, flag, true, token);
                else await source.RemoveFlagsAsync(ids, flag, true, token);
                var after = await source.FetchAsync(ids, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token);
                var confirmed = source.UidValidity == identity.Validity
                    ? uids.Intersect(after.Where(item => item.Flags.HasValue && item.Flags.Value.HasFlag(flag) == enabled)
                        .Select(item => item.UniqueId.Id)).Count() : 0;
                return new(confirmed, 0, uids.Length - confirmed,
                    confirmed == uids.Length ? "" : "Der Server hat den neuen Nachrichtenstatus nur teilweise bestätigt.");
            }
            if (verification!.UidValidity != target.Validity) throw new MailboxChangedException();
            var moved = await source.MoveToAsync(SourceIds(uids), destination!, token);
            var previous = await source.FetchAsync(SourceIds(uids), MessageSummaryItems.UniqueId, token);
            var remaining = previous.Select(item => item.UniqueId.Id).ToHashSet();
            var mapped = moved.Where(pair => pair.Value.IsValid && pair.Value.Validity == target.Validity &&
                !remaining.Contains(pair.Key.Id) && uids.Contains(pair.Key.Id)).ToArray();
            var verified = mapped.Length == 0 ? [] : await verification.FetchAsync(
                mapped.Select(pair => pair.Value).Distinct().ToArray(), MessageSummaryItems.UniqueId, token);
            var verifiedIds = verified.Select(item => item.UniqueId.Id).ToHashSet();
            var count = 0;
            if (source.UidValidity == identity.Validity && verification.UidValidity == target.Validity)
                foreach (var pair in mapped.Where(pair => verifiedIds.Contains(pair.Value.Id)))
                {
                    count++;
                    receipts?.Add(new(new(identity, pair.Key.Id), new(new(identity.AccountId, target.Path, target.Validity), pair.Value.Id)));
                }
            return new(count, 0, uids.Length - count, count == uids.Length ? "" : "Der Server hat das Verschieben nur teilweise bestätigt.");
        }
    }
}
