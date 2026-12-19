// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public interface ILiveMailboxActions
{
    Task<IReadOnlyDictionary<string, int?>> RefreshUnreadAsync(AccountConfig account, string[] paths, CancellationToken token);
    Task<LiveMailboxSupport> InspectMailboxActionsAsync(AccountConfig account, MailboxIdentity expected, CancellationToken token);
    Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, MailboxIdentity expected,
        MailboxRole? expectedRole, bool unreadOnly, CancellationToken token);
    Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role, CancellationToken cancellationToken);
    Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot, MailboxAction action,
        MailboxTarget? target = null, IProgress<int>? progress = null, ICollection<MoveReceipt>? receipts = null,
        CancellationToken token = default, MailboxRole? expectedSource = null);
    Task<MailboxBatchResult> PurgeTrashAsync(AccountConfig account, TrashPurgeApproval approval, IProgress<int>? progress, CancellationToken token);
}

public sealed record LiveMailboxSupport(bool Seen, bool Flagged, bool Move, TrashPurgeSupport Purge);

public sealed partial class ReadOnlyMailTransport : ILiveMailboxActions
{
    private readonly SemaphoreSlim _writeActionGate = new(1, 1);

    public Task<IReadOnlyDictionary<string, int?>> RefreshUnreadAsync(AccountConfig account, string[] paths, CancellationToken token) =>
        UseImapAsync(account, (client, ct) => GetUnreadCountsAsync(client, paths, ct), token);

    private static LiveMailboxSupport DescribeActions(ImapClient client, IMailFolder folder)
    {
        var accepted = folder.AcceptedFlags;
        var purge = Describe(client, folder).Role != MailboxRole.Trash ? TrashPurgeSupport.TrashUnavailable :
            !HasTargetedPurge(client) ? TrashPurgeSupport.UidPlusMissing :
            accepted != MessageFlags.None && !accepted.HasFlag(MessageFlags.Deleted) ? TrashPurgeSupport.DeletedFlagUnavailable :
            TrashPurgeSupport.Available;
        return new(accepted.HasFlag(MessageFlags.Seen), accepted.HasFlag(MessageFlags.Flagged), SupportsNativeMove(client), purge);
    }

    public Task<LiveMailboxSupport> InspectMailboxActionsAsync(AccountConfig account, MailboxIdentity expected, CancellationToken token) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var folder = await OpenSnapshotFolderAsync(account, client, expected, null, ct);
            var rights = await TryReadAccessRightsAsync(client, folder, ct);
            var reported = DescribeActions(client, folder);
            return reported with
            {
                Seen = reported.Seen && (rights?.Contains(AccessRight.SetMessageSeen) ?? true),
                Flagged = reported.Flagged && (rights?.Contains(AccessRight.SetMessageFlags) ?? true),
                Move = reported.Move && (rights is null ||
                    rights.Contains(AccessRight.SetMessageDeleted) && rights.Contains(AccessRight.ExpungeFolder)),
                Purge = await InspectTrashPurgeSupportAsync(client, folder, ct)
            };
        }, token);

    public Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, MailboxIdentity expected,
        MailboxRole? expectedRole, bool unreadOnly, CancellationToken token) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var folder = await OpenSnapshotFolderAsync(account, client, expected, expectedRole, ct);
            if (expectedRole == MailboxRole.Trash) await RequireTrashPurgeAsync(client, folder, ct);
            if (expectedRole == MailboxRole.Spam) RequireMove(client);
            if (folder.Count > MailboxSnapshot.Limit)
                throw new MailboxRequestException("Für eine Ordneraktion lassen sich höchstens 100.000 Nachrichten erfassen.");
            if (folder.Count == 0) return new MailboxSnapshot(expected, []);
            var ids = await folder.SearchAsync(unreadOnly ? SearchQuery.NotSeen : SearchQuery.All, ct);
            EnsureMessageValidity(folder, expected.Validity);
            if (ids.Any(uid => uid.Validity != 0 && uid.Validity != expected.Validity)) throw new MailboxChangedException();
            return new MailboxSnapshot(expected, ids.Select(uid => uid.Id));
        }, token);

    private static async Task<IMailFolder> OpenSnapshotFolderAsync(AccountConfig account, ImapClient client, MailboxIdentity expected,
        MailboxRole? expectedRole, CancellationToken token)
    {
        if (account.Id != expected.AccountId || expected.Validity == 0) throw new MailboxChangedException();
        var folder = await client.GetFolderAsync(expected.Path, token);
        var info = Describe(client, folder);
        RequireSelectable(info);
        if (folder.FullName != expected.Path || expectedRole is { } role && info.Role != role) throw new MailboxChangedException();
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        EnsureMessageValidity(folder, expected.Validity);
        return folder;
    }

    public Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role,
        CancellationToken cancellationToken) => UseImapAsync(account, async (client, token) =>
    {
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
        return new MailboxTarget(folder.FullName, folder.UidValidity, account.Id, expectedRole);
    }, cancellationToken);

    public async Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot,
        MailboxAction action, MailboxTarget? target = null, IProgress<int>? progress = null,
        ICollection<MoveReceipt>? receipts = null, CancellationToken token = default, MailboxRole? expectedSource = null)
    {
        if (account.Id != snapshot.Mailbox.AccountId || !Enum.IsDefined(action) ||
            (action == MailboxAction.Move) != (target is not null) || target?.Path == snapshot.Mailbox.Path ||
            target is not null && target.AccountId != account.Id)
            throw new MailboxRequestException("Das Konto, der Quellordner oder das Ziel passt nicht zur bestätigten Aktion.");
        if (snapshot.Uids.Count == 0) return new(0);
        await _writeActionGate.WaitAsync(token);
        try
        {
            return await UseImapAsync(account, async (client, ct) =>
            {
                using var verifier = target is null ? null : new ImapClient();
                if (verifier is not null)
                    await OpenAsync(verifier, account, false, null, new Steps(), ct, useStoredLogin: true);
                var source = await client.GetFolderAsync(snapshot.Mailbox.Path, ct);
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
                    destination = await client.GetFolderAsync(target.Path, ct);
                    if (ReferenceEquals(destination, source)) throw new MailboxRequestException("Quelle und Ziel sind derselbe Ordner.");
                    verification = await verifier!.GetFolderAsync(target.Path, ct);
                    var verifiedRole = Describe(verifier, verification);
                    RequireSelectable(verifiedRole);
                    if (!StringComparer.Ordinal.Equals(destination.FullName, target.Path) || !StringComparer.Ordinal.Equals(verification.FullName, target.Path))
                        throw new MailboxChangedException();
                    if (target.ExpectedRole is { } role && verifiedRole.Role != role) throw new MailboxChangedException();
                    if (await TryReadAccessRightsAsync(verifier, verification, ct) is { } permissions && !permissions.Contains(AccessRight.AppendMessages))
                        throw new MailboxRequestException("Der Server erlaubt das Einfügen im Zielordner nicht mehr.");
                    await verification.OpenAsync(FolderAccess.ReadOnly, ct);
                    if (verification.UidValidity != target.Validity) throw new MailboxChangedException();
                }
                if (await source.OpenAsync(FolderAccess.ReadWrite, ct) != FolderAccess.ReadWrite)
                    throw new MailboxRequestException("Der Server erlaubt für diesen Ordner nur Lesezugriff.");
                if (source.UidValidity != snapshot.Mailbox.Validity) throw new MailboxChangedException();
                var flag = action is MailboxAction.Read or MailboxAction.Unread ? MessageFlags.Seen : MessageFlags.Flagged;
                var rights = await TryReadAccessRightsAsync(client, source, ct);
                if (target is not null && rights is not null &&
                    (!rights.Contains(AccessRight.SetMessageDeleted) || !rights.Contains(AccessRight.ExpungeFolder)))
                    throw new MailboxRequestException("Der Server meldet fehlende Verschieberechte im Quellordner.");
                var required = flag == MessageFlags.Seen ? AccessRight.SetMessageSeen : AccessRight.SetMessageFlags;
                if (target is null && (!source.PermanentFlags.HasFlag(flag) || rights is not null && !rights.Contains(required)))
                    throw new MailboxRequestException("Der Server erlaubt diese Kennzeichnung im gewählten Ordner nicht.");
                var transport = new ImapBatchTransport(client, snapshot.Mailbox, source, action, flag, target, destination, verification, receipts);
                return await MailboxBatch.ExecuteAsync(snapshot, transport, progress, ct);
            }, token);
        }
        finally { _writeActionGate.Release(); }
    }

    public async Task<MailboxBatchResult> PurgeTrashAsync(AccountConfig account, TrashPurgeApproval approval,
        IProgress<int>? progress, CancellationToken token)
    {
        var snapshot = approval.TakeSnapshot();
        if (account.Id != snapshot.Mailbox.AccountId)
            throw new MailboxRequestException("Die Löschfreigabe gehört zu einem anderen Konto.");
        await _writeActionGate.WaitAsync(token);
        try
        {
            return await UseImapAsync(account, async (client, ct) =>
            {
                var folder = await client.GetFolderAsync(snapshot.Mailbox.Path, ct);
                await RequireTrashPurgeAsync(client, folder, ct);
                if (folder.FullName != snapshot.Mailbox.Path ||
                    await folder.OpenAsync(FolderAccess.ReadWrite, ct) != FolderAccess.ReadWrite)
                    throw new MailboxRequestException("Der bestätigte Papierkorb ist nicht zum Schreiben verfügbar.");
                EnsureMessageValidity(folder, snapshot.Mailbox.Validity);
                if (!folder.PermanentFlags.HasFlag(MessageFlags.Deleted))
                    throw new TrashPurgeUnavailableException(TrashPurgeSupport.DeletedFlagUnavailable,
                        TrashPurgeRestriction(TrashPurgeSupport.DeletedFlagUnavailable));
                var transport = new ImapTrashPurgeFolder(folder, snapshot.Mailbox.Validity, () => HasTargetedPurge(client));
                return await MailboxBatch.ExecuteAsync(snapshot, new TrashPurgeBatch(snapshot.Mailbox, transport), progress, ct);
            }, token);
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

    private static async Task<AccessRights?> TryReadAccessRightsAsync(ImapClient client, IMailFolder folder, CancellationToken token)
    {
        if (!client.Capabilities.Contains(ImapCapability.Acl)) return null;
        try { return await folder.GetMyAccessRightsAsync(token); }
        catch (Exception error) when (error is NotSupportedException or ImapCommandException) { return null; }
    }

    internal sealed class ImapBatchTransport(ImapClient client, MailboxIdentity identity, IMailFolder source, MailboxAction action, MessageFlags flag,
        MailboxTarget? target, IMailFolder? destination, IMailFolder? verification, ICollection<MoveReceipt>? receipts) : IMailboxBatchTransport
    {
        public uint Validity => source.UidValidity;
        private UniqueId[] SourceIds(uint[] uids) => uids.Select(uid => new UniqueId(identity.Validity, uid)).ToArray();

        public async Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token) =>
            (await source.FetchAsync(SourceIds(uids), MessageSummaryItems.UniqueId, token)).Select(item => item.UniqueId.Id).ToArray();

        public async Task<MailboxStep> ApplyAsync(uint[] uids, CancellationToken token)
        {
            if (source.UidValidity != identity.Validity) throw new MailboxChangedException();
            token.ThrowIfCancellationRequested();
            OfflineNetwork.RequireOnline();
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
            RequireMove(client);
            await destination!.StatusAsync(StatusItems.UidValidity, token);
            if (destination.UidValidity != target.Validity || source.UidValidity != identity.Validity)
                throw new MailboxChangedException();
            token.ThrowIfCancellationRequested();
            OfflineNetwork.RequireOnline();
            var moved = await source.MoveToAsync(SourceIds(uids), destination, token);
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
    private static bool HasTargetedPurge(ImapClient client) => client.Capabilities.Contains(ImapCapability.UidPlus);

    private static async Task<TrashPurgeSupport> InspectTrashPurgeSupportAsync(ImapClient client, IMailFolder? folder,
        CancellationToken token)
    {
        if (!HasTargetedPurge(client)) return TrashPurgeSupport.UidPlusMissing;
        if (folder is null || Describe(client, folder) is not { Role: MailboxRole.Trash, Selectable: true })
            return TrashPurgeSupport.TrashUnavailable;
        if (folder.AcceptedFlags != MessageFlags.None && !folder.AcceptedFlags.HasFlag(MessageFlags.Deleted))
            return TrashPurgeSupport.DeletedFlagUnavailable;
        var rights = await TryReadAccessRightsAsync(client, folder, token);
        return rights is not null && (!rights.Contains(AccessRight.SetMessageDeleted) || !rights.Contains(AccessRight.ExpungeFolder))
            ? TrashPurgeSupport.PermissionMissing : TrashPurgeSupport.Available;
    }

    private static async Task RequireTrashPurgeAsync(ImapClient client, IMailFolder folder, CancellationToken token)
    {
        var support = await InspectTrashPurgeSupportAsync(client, folder, token);
        if (support != TrashPurgeSupport.Available) throw new TrashPurgeUnavailableException(support, TrashPurgeRestriction(support));
    }

    public static string TrashPurgeRestriction(TrashPurgeSupport support) => support switch
    {
        TrashPurgeSupport.UidPlusMissing => "Der Server bietet kein gezieltes UID EXPUNGE mit UIDPLUS.",
        TrashPurgeSupport.PermissionMissing => "Der Server meldet fehlende Löschrechte für den Papierkorb.",
        TrashPurgeSupport.DeletedFlagUnavailable => "Der Server erlaubt keine Löschmarkierungen im Papierkorb.",
        TrashPurgeSupport.TrashUnavailable => "Der Server bestätigt diesen Ordner nicht als verfügbaren Papierkorb.",
        _ => "Rufe den Papierkorb ab, damit SaarOSS Mail die sichere Löschfunktion prüfen kann."
    };

    internal sealed class ImapTrashPurgeFolder(IMailFolder folder, uint validity, Func<bool> targetedPurge) : ITrashPurgeFolder
    {
        public uint Validity => folder.UidValidity;
        public bool SupportsTargetedPurge => targetedPurge();

        private UniqueId[] Ids(uint[] uids) => uids.Select(uid => new UniqueId(validity, uid)).ToArray();

        public async Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token) =>
            (await folder.FetchAsync(Ids(uids), MessageSummaryItems.UniqueId, token)).Select(item => item.UniqueId.Id).ToArray();

        public Task MarkDeletedAsync(uint[] uids, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            OfflineNetwork.RequireOnline();
            return folder.AddFlagsAsync(Ids(uids), MessageFlags.Deleted, true, token);
        }

        public async Task<IReadOnlyList<uint>> FindMarkedAsync(uint[] uids, CancellationToken token) =>
            (await folder.FetchAsync(Ids(uids), MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token))
            .Where(item => item.Flags.GetValueOrDefault().HasFlag(MessageFlags.Deleted)).Select(item => item.UniqueId.Id).ToArray();

        public Task PurgeMarkedAsync(uint[] uids, CancellationToken token)
        {
            // Ohne UIDPLUS könnte MailKit in ein allgemeines EXPUNGE ausweichen. Die Sitzung gehört ausschließlich diesem Vorgang.
            if (!SupportsTargetedPurge || Validity != validity || uids.Length == 0 || uids.Contains(0u))
                throw new MailboxRequestException("Gezieltes UID EXPUNGE konnte nicht sicher ausgeführt werden.");
            token.ThrowIfCancellationRequested();
            OfflineNetwork.RequireOnline();
            return folder.ExpungeAsync(Ids(uids), new ExpungeRequest(), token);
        }
    }
}
