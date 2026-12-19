// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class MailService
{
    public async Task<MailboxSnapshot> PreviewTrashPurgeAsync(AccountConfig account, string path, MailboxSnapshot? selection,
        CancellationToken token)
    {
        using var client = await ConnectImapAsync(account, token);
        var folder = await client.GetFolderAsync(path, token);
        await RequireTrashPurgeAsync(client, folder, token);
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        var identity = new MailboxIdentity(account.Id, folder.FullName, folder.UidValidity);
        if (identity.Validity == 0) throw new MailboxChangedException();
        if (selection is not null)
        {
            if (selection.Mailbox != identity) throw new MailboxChangedException();
            var read = new ImapTrashPurgeFolder(folder, identity.Validity, () => HasTargetedPurge(client));
            foreach (var group in selection.Uids.Chunk(64))
            {
                EnsureMessageValidity(folder, identity.Validity);
                var existing = await read.FindAsync(group, token);
                if (!group.ToHashSet().SetEquals(existing))
                    throw new MailboxRequestException("Die ausgewählten Nachrichten haben sich geändert. Rufe den Papierkorb neu ab.");
            }
            EnsureMessageValidity(folder, identity.Validity);
            return selection;
        }
        if (folder.Count > MailboxSnapshot.Limit)
            throw new MailboxRequestException("Der Papierkorb überschreitet die Prüfgrenze von 100.000 Nachrichten. Wähle einen kleineren Bereich.");
        if (folder.Count == 0) return new(identity, []);
        var uids = await folder.SearchAsync(SearchQuery.All, token);
        EnsureMessageValidity(folder, identity.Validity);
        return new(identity, uids.Select(uid => uid.Id));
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
            using var client = await ConnectImapAsync(account, token);
            var folder = await client.GetFolderAsync(snapshot.Mailbox.Path, token);
            await RequireTrashPurgeAsync(client, folder, token);
            if (folder.FullName != snapshot.Mailbox.Path ||
                await folder.OpenAsync(FolderAccess.ReadWrite, token) != FolderAccess.ReadWrite)
                throw new MailboxRequestException("Der bestätigte Papierkorb ist nicht zum Schreiben verfügbar.");
            EnsureMessageValidity(folder, snapshot.Mailbox.Validity);
            if (!folder.PermanentFlags.HasFlag(MessageFlags.Deleted))
                throw new TrashPurgeUnavailableException(TrashPurgeSupport.DeletedFlagUnavailable,
                    TrashPurgeRestriction(TrashPurgeSupport.DeletedFlagUnavailable));
            var transport = new ImapTrashPurgeFolder(folder, snapshot.Mailbox.Validity, () => HasTargetedPurge(client));
            return await MailboxBatch.ExecuteAsync(snapshot, new TrashPurgeBatch(snapshot.Mailbox, transport), progress, token);
        }
        finally { _writeActionGate.Release(); }
    }

    public async Task<int> GetTrashCountAsync(AccountConfig account, string path)
    {
        using var client = await ConnectImapAsync(account, CancellationToken.None);
        var folder = await client.GetFolderAsync(path, CancellationToken.None);
        if (Describe(client, folder).Role != MailboxRole.Trash) throw new MailboxChangedException();
        await folder.OpenAsync(FolderAccess.ReadOnly, CancellationToken.None);
        return folder.Count;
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

    private sealed class ImapTrashPurgeFolder(IMailFolder folder, uint validity, Func<bool> targetedPurge) : ITrashPurgeFolder
    {
        public uint Validity => folder.UidValidity;
        public bool SupportsTargetedPurge => targetedPurge();

        private UniqueId[] Ids(uint[] uids) => uids.Select(uid => new UniqueId(validity, uid)).ToArray();

        public async Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token) =>
            (await folder.FetchAsync(Ids(uids), MessageSummaryItems.UniqueId, token)).Select(item => item.UniqueId.Id).ToArray();

        public Task MarkDeletedAsync(uint[] uids, CancellationToken token) =>
            folder.AddFlagsAsync(Ids(uids), MessageFlags.Deleted, true, token);

        public async Task<IReadOnlyList<uint>> FindMarkedAsync(uint[] uids, CancellationToken token) =>
            (await folder.FetchAsync(Ids(uids), MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, token))
            .Where(item => item.Flags.GetValueOrDefault().HasFlag(MessageFlags.Deleted)).Select(item => item.UniqueId.Id).ToArray();

        public Task PurgeMarkedAsync(uint[] uids, CancellationToken token)
        {
            // Ohne UIDPLUS könnte MailKit in ein allgemeines EXPUNGE ausweichen. Die Sitzung gehört ausschließlich diesem Vorgang.
            if (!SupportsTargetedPurge || Validity != validity || uids.Length == 0 || uids.Contains(0u))
                throw new MailboxRequestException("Gezieltes UID EXPUNGE konnte nicht sicher ausgeführt werden.");
            return folder.ExpungeAsync(Ids(uids), new ExpungeRequest(), token);
        }
    }
}
