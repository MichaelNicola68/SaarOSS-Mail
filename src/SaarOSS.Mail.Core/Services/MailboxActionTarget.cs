// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Services;

public enum MailboxActionScope { Visible, WholeFolder, Reader, ContextMenu }

public readonly record struct MailboxActionTarget(MailboxActionScope Scope, int Count, MessageIdentity? Single = null)
{
    public static MailboxActionTarget Resolve(MailboxIdentity? mailbox, int checkedCount, MailboxSnapshot? whole,
        MessageIdentity? reader, MessageIdentity? contextual, bool filtered)
    {
        if (mailbox is not MailboxIdentity current) return default;
        if (whole is not null)
            return !filtered && whole.Mailbox == current ? new(MailboxActionScope.WholeFolder, whole.Uids.Count) : default;
        if (checkedCount > 0) return new(MailboxActionScope.Visible, checkedCount);
        var fallback = contextual ?? reader;
        return fallback is { Uid: > 0 } message && message.Mailbox == current
            ? new(contextual.HasValue ? MailboxActionScope.ContextMenu : MailboxActionScope.Reader, 1, message)
            : default;
    }
}

public sealed record MailboxActionSupport(bool Seen, bool Flagged, bool NativeMove, bool SourceMoveAllowed,
    bool Archive, bool Trash, bool Spam, TrashPurgeSupport TrashPurge = TrashPurgeSupport.Unknown);
