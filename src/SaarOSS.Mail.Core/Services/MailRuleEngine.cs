// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record RulePlanStep(RuleKey Key, int Revision, string RuleName, string Subject, MailboxRole SourceRole,
    string? Target, MailboxRole? TargetRole, bool LocalOnly, bool Stale);

public sealed record RulePlan(Guid CatalogRevision, int Examined, int Matched, int Unknown, int OutsideScope,
    bool InputIncomplete, bool PlanLimited, RulePlanStep[] Steps, string[] Conflicts);

public static class MailRuleEngine
{
    public const int MaximumMessages = 100_000;
    public const int MaximumSteps = 1200;

    public static bool AutomaticAllowed(MailRule rule) =>
        rule.Scope.SmartFolder is null && !rule.Scope.IncludeSpamAndTrash && rule.Actions.All(action => !action.WritesServer);

    public static RuleComparison[] Comparisons(RuleField field) => field switch
    {
        RuleField.Date => [RuleComparison.Equal, RuleComparison.NotEqual, RuleComparison.Greater, RuleComparison.Less, RuleComparison.Between],
        RuleField.AgeDays or RuleField.Size => [RuleComparison.Equal, RuleComparison.NotEqual, RuleComparison.Greater, RuleComparison.Less, RuleComparison.Between],
        RuleField.Read or RuleField.Flagged or RuleField.HasAttachment or RuleField.KnownContact or RuleField.OpenPgpEncrypted or
            RuleField.Signature or RuleField.SecurityStatus or RuleField.Account or RuleField.Folder => [RuleComparison.Equal, RuleComparison.NotEqual],
        _ => [RuleComparison.Contains, RuleComparison.NotContains, RuleComparison.Equal, RuleComparison.NotEqual, RuleComparison.StartsWith, RuleComparison.EndsWith]
    };

    public static bool ValidId(MessageIdentity id) => id.Mailbox.Validity != 0 && id.Uid != 0 &&
        MailRuleFormat.Text(id.Mailbox.AccountId, 128) && MailRuleFormat.Text(id.Mailbox.Path, 1024);

    public static bool InScope(MailRule rule, RuleMessage message) => message.Active && message.Role != MailboxRole.Protected &&
        (rule.Scope.IncludeSpamAndTrash || message.Role is not (MailboxRole.Spam or MailboxRole.Trash)) &&
        (rule.Scope.Accounts.Length == 0 || rule.Scope.Accounts.Contains(message.Summary.AccountId, StringComparer.Ordinal)) &&
        (rule.Scope.Folder is null || rule.Scope.Folder == message.Summary.FolderPath) &&
        (!rule.Scope.InboxOnly || message.Role == MailboxRole.Inbox) &&
        (rule.Scope.SmartFolder is null || message.SmartFolders?.Contains(rule.Scope.SmartFolder.Value) == true);

    public static RuleMatch Matches(MailRule rule, RuleMessage message, DateTimeOffset now)
    {
        var anyUnknown = false;
        foreach (var condition in rule.Conditions)
        {
            var result = Match(condition, message, now);
            if (rule.AllConditions && result == RuleMatch.No || !rule.AllConditions && result == RuleMatch.Yes) return result;
            anyUnknown |= result == RuleMatch.Unknown;
        }
        return anyUnknown ? RuleMatch.Unknown : rule.AllConditions ? RuleMatch.Yes : RuleMatch.No;
    }

    public static RulePlan Plan(RuleDocument catalog, IEnumerable<RuleMessage> messages,
        IReadOnlyDictionary<string, MailboxFolder[]> folders, DateTimeOffset now, bool inputIncomplete,
        Guid? singleRule = null, bool automatic = false, CancellationToken token = default)
    {
        MailRuleFormat.Validate(catalog.Definitions);
        var applicable = catalog.Definitions.Rules.Where(rule => singleRule is { } id ? rule.Id == id : rule.Enabled)
            .Where(rule => !automatic || rule.Enabled && rule.Automatic && AutomaticAllowed(rule)).ToArray();
        var completed = catalog.History.Where(entry => entry.Status is RuleActionState.Pending or RuleActionState.Confirmed or RuleActionState.Uncertain or RuleActionState.Reverted)
            .Select(entry => entry.Key).ToHashSet();
        var moved = catalog.History.Where(entry => entry.Destination is not null).Select(entry => entry.Destination!.Value).ToHashSet();
        var steps = new List<RulePlanStep>();
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<MessageIdentity>();
        int examined = 0, matched = 0, unknown = 0, outside = 0;
        bool limited = false;
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            var identity = message.Summary.Identity;
            if (!ValidId(identity) || !seen.Add(identity)) { inputIncomplete = true; continue; }
            if (examined == MaximumMessages) { inputIncomplete = true; break; }
            examined++;
            var wasInScope = false;
            var hasMatch = false;
            var incomplete = false;
            var statusActions = 0;
            foreach (var rule in applicable)
            {
                if (!InScope(rule, message)) continue;
                wasInScope = true;
                var match = Matches(rule, message, now);
                incomplete |= match == RuleMatch.Unknown;
                if (match != RuleMatch.Yes) continue;
                hasMatch = true;
                var stop = false;
                foreach (var action in rule.Actions)
                {
                    if (action.Kind == RuleActionKind.Stop) { stop = true; break; }
                    var key = new RuleKey(rule.Id, identity, action.Kind);
                    if (completed.Contains(key))
                    { AddConflict(rule, "Diese Aktion ist für die Kennung bereits protokolliert oder ungeklärt."); continue; }
                    var dimension = action.Kind switch
                    {
                        RuleActionKind.Read or RuleActionKind.Unread => 1,
                        RuleActionKind.Flag or RuleActionKind.Unflag => 2,
                        _ when action.IsMove => 4,
                        _ => 0
                    };
                    if (dimension != 0 && (statusActions & dimension) != 0)
                    { AddConflict(rule, "Eine frühere Aktion derselben Gruppe hat Vorrang."); continue; }
                    if (action.IsMove && moved.Contains(identity))
                    { AddConflict(rule, "Eine zuvor per Regel verschobene Nachricht wird vor einer Verschiebeschleife geschützt."); continue; }
                    if (!Target(action, identity, folders, out var destination))
                    { AddConflict(rule, "Das Ziel fehlt, ist mehrdeutig oder für diese Aktion gesperrt."); continue; }
                    if (message.IsLocal && action.WritesServer) AddConflict(rule, "Lokale Kopien können simuliert werden. Für Serveränderungen ist eine neue Online-Vorschau erforderlich.");
                    if (steps.Count == MaximumSteps) { limited = true; continue; }
                    if (dimension != 0) statusActions |= dimension;
                    steps.Add(new(key, rule.Revision, rule.Name, automatic ? "" : message.Summary.Subject, message.Role,
                        destination?.Path, destination?.Role, message.IsLocal, message.Stale));
                    if (action.IsMove) { stop = true; break; }
                }
                if (stop) break;
            }
            if (hasMatch) matched++;
            if (incomplete) unknown++;
            if (!wasInScope) outside++;
        }
        return new(catalog.Revision, examined, matched, unknown, outside, inputIncomplete, limited, steps.ToArray(), conflicts.ToArray());

        void AddConflict(MailRule rule, string reason)
        {
            if (conflicts.Count < 120) conflicts.Add(rule.Name + " · " + reason);
        }
    }

    private static bool Target(RuleAction action, MessageIdentity id, IReadOnlyDictionary<string, MailboxFolder[]> folders, out MailboxFolder? destination)
    {
        destination = null;
        if (!action.IsMove) return true;
        if (!folders.TryGetValue(id.Mailbox.AccountId, out var available)) return false;
        var role = action.Kind switch
        {
            RuleActionKind.Archive => MailboxRole.Archive,
            RuleActionKind.Spam => MailboxRole.Spam,
            RuleActionKind.Trash => MailboxRole.Trash,
            _ => (MailboxRole?)null
        };
        var targets = available.Where(folder => folder.Selectable && folder.Path != id.Mailbox.Path &&
            (role.HasValue ? folder.Role == role : folder.Path == action.Target && folder.Role is not (MailboxRole.Spam or MailboxRole.Trash or MailboxRole.Protected)))
            .Take(2).ToArray();
        if (targets.Length != 1) return false;
        destination = targets[0];
        return true;
    }

    private static RuleMatch Match(RuleCondition condition, RuleMessage message, DateTimeOffset now)
    {
        var row = message.Summary;
        if (condition.Field is RuleField.Date or RuleField.Size or RuleField.AgeDays)
        {
            if (!message.HasTrustedOverview || (condition.Field == RuleField.Size ? row.Size <= 0 : row.Date == default)) return RuleMatch.Unknown;
            var current = condition.Field switch
            {
                RuleField.Date => DateOnly.FromDateTime(row.Date.UtcDateTime).DayNumber,
                RuleField.AgeDays => Math.Max(0, (long)(now - row.Date).TotalDays),
                _ => row.Size
            };
            var first = MailRuleFormat.Measure(condition.Field, condition.Value);
            return From(condition.Comparison switch
            {
                RuleComparison.Equal => current == first,
                RuleComparison.NotEqual => current != first,
                RuleComparison.Greater => current > first,
                RuleComparison.Less => current < first,
                RuleComparison.Between => current >= first && current <= MailRuleFormat.Measure(condition.Field, condition.Until!),
                _ => false
            });
        }
        if (condition.Field is RuleField.Read or RuleField.Flagged or RuleField.HasAttachment or RuleField.KnownContact or RuleField.OpenPgpEncrypted)
        {
            bool? actual = condition.Field switch
            {
                RuleField.Read when message.HasTrustedOverview => row.IsRead,
                RuleField.Flagged when message.HasTrustedOverview => row.IsFlagged,
                RuleField.HasAttachment when message.HasTrustedOverview => row.HasAttachments || row.Attachments.Length > 0,
                RuleField.KnownContact => message.KnownContact,
                RuleField.OpenPgpEncrypted => message.OpenPgpEncrypted,
                _ => null
            };
            return actual is null ? RuleMatch.Unknown : From((actual.Value == (condition.Value == "ja")) == (condition.Comparison == RuleComparison.Equal));
        }
        string? value = condition.Field switch
        {
            RuleField.Sender => Known(row.SenderAddress),
            RuleField.SenderDomain => AddressBookRules.CanonicalEmail(row.SenderAddress)?.Split('@')[^1],
            RuleField.Recipient when row.Recipients != "Keine Empfängerangabe" => Known(row.Recipients),
            RuleField.Subject when row.Subject != "(Ohne Betreff)" => Known(row.Subject),
            RuleField.Body => message.SafeText,
            RuleField.Account => row.AccountId,
            RuleField.Folder => row.FolderPath,
            RuleField.Signature => message.Signature?.ToString(),
            RuleField.SecurityStatus when message.SecurityStatus is not (PhishingStatus.NotChecked or PhishingStatus.Incomplete) => message.SecurityStatus?.ToString(),
            _ => null
        };
        if (value is not null)
        {
            var comparison = condition.Field is RuleField.Folder or RuleField.Account ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return From(Compare(value, condition, comparison));
        }
        var values = condition.Field switch
        {
            RuleField.AttachmentName when message.HasTrustedOverview => row.AttachmentNames,
            RuleField.AttachmentType when message.HasTrustedOverview && (!row.HasAttachments || row.Attachments.Length > 0) => row.Attachments.Select(item => item.MimeType),
            RuleField.ContactGroup => message.ContactGroups,
            _ => null
        };
        if (values is null) return RuleMatch.Unknown;
        var negative = condition.Comparison is RuleComparison.NotEqual or RuleComparison.NotContains;
        foreach (var item in values)
            if (Compare(item, condition, StringComparison.OrdinalIgnoreCase) != negative) return From(!negative);
        return From(negative);
    }

    private static string? Known(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static RuleMatch From(bool value) => value ? RuleMatch.Yes : RuleMatch.No;

    private static bool Compare(string actual, RuleCondition condition, StringComparison comparison) => condition.Comparison switch
    {
        RuleComparison.Contains => actual.Contains(condition.Value, comparison),
        RuleComparison.NotContains => !actual.Contains(condition.Value, comparison),
        RuleComparison.Equal => actual.Equals(condition.Value, comparison),
        RuleComparison.NotEqual => !actual.Equals(condition.Value, comparison),
        RuleComparison.StartsWith => actual.StartsWith(condition.Value, comparison),
        RuleComparison.EndsWith => actual.EndsWith(condition.Value, comparison),
        _ => false
    };
}
