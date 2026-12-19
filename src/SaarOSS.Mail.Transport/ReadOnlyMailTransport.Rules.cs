// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public sealed partial class ReadOnlyMailTransport
{
    public async Task<RuleResult> ChangeRuleFlagAsync(AccountConfig account, MessageIdentity identity, MailboxRole role,
        MailboxAction action, ulong? expectedModSequence, CancellationToken token, CertificateConsentPrompt? prompt = null)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused || account.Id != identity.Mailbox.AccountId || !MailRuleEngine.ValidId(identity) ||
            action is not (MailboxAction.Read or MailboxAction.Unread or MailboxAction.Flag or MailboxAction.Unflag))
            throw new MailboxChangedException();
        await _writeActionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await UseImapAsync(account, async (client, ct) =>
            {
                var folder = await client.GetFolderAsync(identity.Mailbox.Path, ct).ConfigureAwait(false);
                var source = Describe(client, folder);
                RequireSelectable(source);
                if (folder.FullName != identity.Mailbox.Path || source.Role != role) throw new MailboxChangedException();
                if (await folder.OpenAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false) != FolderAccess.ReadWrite ||
                    folder.UidValidity != identity.Mailbox.Validity) throw new MailboxChangedException();
                if (!folder.Supports(FolderFeature.ModSequences)) return new RuleResult(RuleActionState.Conflict);
                var flag = action is MailboxAction.Read or MailboxAction.Unread ? MessageFlags.Seen : MessageFlags.Flagged;
                var rights = await TryReadAccessRightsAsync(client, folder, ct).ConfigureAwait(false);
                var required = flag == MessageFlags.Seen ? AccessRight.SetMessageSeen : AccessRight.SetMessageFlags;
                if (!folder.PermanentFlags.HasFlag(flag) || rights is not null && !rights.Contains(required))
                    return new RuleResult(RuleActionState.Conflict);
                var uid = new UniqueId(identity.Mailbox.Validity, identity.Uid);
                const MessageSummaryItems fields = MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.ModSeq;
                var first = (await folder.FetchAsync([uid], fields, ct).ConfigureAwait(false)).SingleOrDefault(item => item.UniqueId == uid);
                if (folder.UidValidity != identity.Mailbox.Validity || first?.Flags is not { } before || first.ModSeq is not > 0 ||
                    expectedModSequence is { } expected && first.ModSeq != expected) return new(RuleActionState.Conflict);
                var set = action is MailboxAction.Read or MailboxAction.Flag;
                if (before.HasFlag(flag) == set) return new(expectedModSequence.HasValue ? RuleActionState.Conflict : RuleActionState.Confirmed);
                OfflineNetwork.RequireOnline();
                ct.ThrowIfCancellationRequested();
                var request = new StoreFlagsRequest(set ? StoreAction.Add : StoreAction.Remove, flag) { UnchangedSince = first.ModSeq };
                if (!await folder.StoreAsync(uid, request, ct).ConfigureAwait(false)) return new(RuleActionState.Conflict);
                var final = (await folder.FetchAsync([uid], fields, ct).ConfigureAwait(false)).SingleOrDefault(item => item.UniqueId == uid);
                if (folder.UidValidity != identity.Mailbox.Validity || final?.Flags is not { } after || after.HasFlag(flag) != set)
                    return new(RuleActionState.Uncertain);
                var restore = action switch
                {
                    MailboxAction.Read => MailboxAction.Unread, MailboxAction.Unread => MailboxAction.Read,
                    MailboxAction.Flag => MailboxAction.Unflag, _ => MailboxAction.Flag
                };
                return new(RuleActionState.Confirmed, expectedModSequence is null && final.ModSeq is > 0 && final.ModSeq != first.ModSeq
                    ? new RuleFlagUndo(restore, final.ModSeq.Value) : null);
            }, token, prompt).ConfigureAwait(false);
        }
        finally { _writeActionGate.Release(); }
    }
}
