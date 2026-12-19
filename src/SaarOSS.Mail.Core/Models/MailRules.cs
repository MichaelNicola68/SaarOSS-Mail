// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Models;

public enum RuleField
{
    Sender, SenderDomain, Recipient, Subject, Body, Date, AgeDays, Size, Read, Flagged,
    HasAttachment, AttachmentName, AttachmentType, Account, Folder, KnownContact, ContactGroup,
    OpenPgpEncrypted, Signature, SecurityStatus
}

public enum RuleComparison { Contains, NotContains, Equal, NotEqual, StartsWith, EndsWith, Greater, Less, Between }
public enum RuleActionKind { Read, Unread, Flag, Unflag, Move, Archive, Notice, Stop, Spam, Trash }
public enum RuleMatch { No, Yes, Unknown }
public enum RuleActionState { Pending, Confirmed, Conflict, Uncertain, Failed, Cancelled, Reverted }

public sealed record RuleCondition(RuleField Field, RuleComparison Comparison, string Value, string? Until = null);
public sealed record RuleAction(RuleActionKind Kind, string? Target = null)
{
    public bool WritesServer => Kind is not (RuleActionKind.Notice or RuleActionKind.Stop);
    public bool IsMove => Kind is RuleActionKind.Move or RuleActionKind.Archive or RuleActionKind.Spam or RuleActionKind.Trash;
}

public sealed record RuleScope(string[] Accounts, string? Folder = null, bool InboxOnly = false, Guid? SmartFolder = null,
    bool IncludeSpamAndTrash = false);

public sealed record MailRule(Guid Id, int Revision, string Name, RuleScope Scope, bool AllConditions,
    RuleCondition[] Conditions, RuleAction[] Actions, bool Enabled = false, bool Automatic = false);

public sealed record RuleDefinitions(int Format, MailRule[] Rules, int RetentionDays = 30, int JournalLimit = 2000)
{
    public static RuleDefinitions Empty { get; } = new(1, []);
}

public sealed record RuleMessage(MailSummary Summary, MailboxRole Role, bool Active = true, bool IsLocal = false, bool Stale = false,
    string? SafeText = null, bool? OpenPgpEncrypted = null, OpenPgpSignatureStatus? Signature = null,
    PhishingStatus? SecurityStatus = null, bool? KnownContact = null, string[]? ContactGroups = null,
    Guid[]? SmartFolders = null, bool HasTrustedOverview = true);

public readonly record struct RuleKey(Guid Rule, MessageIdentity Message, RuleActionKind Action);

public sealed record RuleFlagUndo(MailboxAction RestoreAction, ulong ModSequence);

public sealed record RuleLogEntry(Guid Id, RuleKey Key, int RuleRevision, string RuleName, MailboxRole Role,
    string? Target, DateTimeOffset Time, RuleActionState Status, RuleFlagUndo? Undo = null, MessageIdentity? Destination = null,
    bool UndoPending = false, RuleActionState? UndoOutcome = null);

public sealed record RuleDocument(Guid Revision, RuleDefinitions Definitions, RuleLogEntry[] History)
{
    public static RuleDocument Empty { get; } = new(Guid.Empty, RuleDefinitions.Empty, []);
}
