// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class MailService
{
    internal async Task<MailSummary[]> ReadRuleScopeAsync(AccountConfig account, MailboxFolder source, int maximum,
        CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        using var mailbox = await OpenOfflineSourceAsync(account, source.Path, token);
        var generation = mailbox.UidValidity;
        var snapshot = await mailbox.InventoryAsync(token);
        if (snapshot.Length > maximum)
            throw new MailboxRequestException("Der Ordner überschreitet die Prüfgrenze von 5.000 Nachrichten. Verwende eine kleinere bestätigte Auswahl.");
        var result = new List<MailSummary>(snapshot.Length);
        foreach (var group in snapshot.Chunk(120))
        {
            var found = await mailbox.SummariesAsync(group, token);
            if (mailbox.UidValidity != generation || !group.Order().SequenceEqual(found.Select(item => item.Uid).Order()))
                throw new MailboxChangedException();
            result.AddRange(found);
        }
        return result.ToArray();
    }

    internal async Task<RuleResult?> ChangeRuleFlagAsync(AccountConfig account, MessageIdentity identity, MailboxRole role,
        MailboxAction action, ulong? expectedModSequence, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused || account.Id != identity.Mailbox.AccountId || !MailRuleEngine.ValidId(identity) || action == MailboxAction.Move)
            throw new MailboxChangedException();
        await _writeActionGate.WaitAsync(token);
        try
        {
            using var client = await ConnectImapAsync(account, token);
            var folder = await client.GetFolderAsync(identity.Mailbox.Path, token);
            var source = Describe(client, folder);
            RequireSelectable(source);
            if (folder.FullName != identity.Mailbox.Path || source.Role != role) throw new MailboxChangedException();
            if (await folder.OpenAsync(FolderAccess.ReadWrite, token) != FolderAccess.ReadWrite || folder.UidValidity != identity.Mailbox.Validity)
                throw new MailboxChangedException();
            if (!folder.Supports(FolderFeature.ModSequences)) return expectedModSequence is null ? null : new(RuleActionState.Conflict);
            var flag = action is MailboxAction.Read or MailboxAction.Unread ? MessageFlags.Seen : MessageFlags.Flagged;
            var rights = await TryReadAccessRightsAsync(client, folder, token);
            var required = flag == MessageFlags.Seen ? AccessRight.SetMessageSeen : AccessRight.SetMessageFlags;
            if (!folder.PermanentFlags.HasFlag(flag) || rights is not null && !rights.Contains(required))
                throw new MailboxRequestException("Der Server erlaubt die bestätigte Kennzeichnung nicht mehr.");
            var uid = new UniqueId(identity.Mailbox.Validity, identity.Uid);
            const MessageSummaryItems fields = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.ModSeq;
            var first = (await folder.FetchAsync([uid], fields, token)).SingleOrDefault(item => item.UniqueId == uid);
            if (folder.UidValidity != identity.Mailbox.Validity || first?.Flags is not { } before || first.ModSeq is not > 0 ||
                expectedModSequence is { } expected && first.ModSeq != expected) return new(RuleActionState.Conflict);
            var set = action is MailboxAction.Read or MailboxAction.Flag;
            if (before.HasFlag(flag) == set) return new(expectedModSequence.HasValue ? RuleActionState.Conflict : RuleActionState.Confirmed);
            OfflineNetwork.RequireOnline();
            token.ThrowIfCancellationRequested();
            var request = new StoreFlagsRequest(set ? StoreAction.Add : StoreAction.Remove, flag) { UnchangedSince = first.ModSeq };
            if (!await folder.StoreAsync(uid, request, token)) return new(RuleActionState.Conflict);
            var final = (await folder.FetchAsync([uid], fields, token)).SingleOrDefault(item => item.UniqueId == uid);
            if (folder.UidValidity != identity.Mailbox.Validity || final?.Flags is not { } after || after.HasFlag(flag) != set)
                return new(RuleActionState.Uncertain);
            var restore = action switch
            {
                MailboxAction.Read => MailboxAction.Unread, MailboxAction.Unread => MailboxAction.Read,
                MailboxAction.Flag => MailboxAction.Unflag, _ => MailboxAction.Flag
            };
            return new(RuleActionState.Confirmed, expectedModSequence is null && final.ModSeq is > 0 && final.ModSeq != first.ModSeq
                ? new RuleFlagUndo(restore, final.ModSeq.Value) : null);
        }
        finally { _writeActionGate.Release(); }
    }
}
