// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed class MailRuleStore(string directory, ILocalDataProtector protector)
{
    public const string FileName = "rules.dat";
    private readonly object _gate = new();
    private string PathName => Path.Combine(directory, FileName);

    public RuleDocument Load()
    {
        lock (_gate) return Read();
    }

    public RuleDocument Edit(Guid expected, RuleDefinitions update) => Change(current =>
    {
        if (expected != current.Revision) throw new InvalidOperationException("Das Regelwerk wurde inzwischen geändert. Lade es erneut.");
        return current with { Revision = Guid.NewGuid(), Definitions = update, History = Retained(current.History, update) };
    });

    public RuleLogEntry? Begin(Guid expected, RulePlanStep step)
    {
        RuleLogEntry? item = null;
        Change(current =>
        {
            CheckCurrent(current, expected, step);
            var retained = Retained(current.History, current.Definitions);
            if (retained.Any(entry => entry.Key == step.Key && entry.Status is RuleActionState.Pending or RuleActionState.Confirmed or RuleActionState.Uncertain or RuleActionState.Reverted))
                return current;
            if (retained.Length >= current.Definitions.JournalLimit)
                throw new IOException("Das Regelprotokoll ist voll. Erhöhe die Grenze oder verkürze die Aufbewahrungsdauer.");
            item = new(Guid.NewGuid(), step.Key, step.Revision, step.RuleName, step.SourceRole, step.Target, DateTimeOffset.UtcNow, RuleActionState.Pending);
            return current with { History = [.. retained, item] };
        });
        return item;
    }

    public void Finish(Guid id, RuleResult result) => Update(id, entry =>
    {
        if (entry.Status != RuleActionState.Pending || result.Status == RuleActionState.Pending) throw new InvalidOperationException("Der Regelvorgang ist nicht offen.");
        return entry with { Status = result.Status, Undo = result.Status == RuleActionState.Confirmed ? result.Undo : null, Destination = result.Destination };
    });

    public RuleLogEntry BeginUndo(Guid id)
    {
        RuleLogEntry? result = null;
        Update(id, entry =>
        {
            if (entry is not { Status: RuleActionState.Confirmed, Undo: not null, UndoPending: false })
                throw new InvalidOperationException("Diese Aktion kann nicht zuverlässig rückgängig gemacht werden.");
            return result = entry with { UndoPending = true };
        });
        return result!;
    }

    public void FinishUndo(Guid id, RuleActionState state) => Update(id, entry => entry.UndoPending
        ? entry with { UndoPending = false, Undo = null, Status = state == RuleActionState.Reverted ? state : entry.Status, UndoOutcome = state }
        : throw new InvalidOperationException("Die Rücknahme wurde nicht begonnen."));

    private void Update(Guid id, Func<RuleLogEntry, RuleLogEntry> update) => Change(current =>
    {
        var index = Array.FindIndex(current.History, entry => entry.Id == id);
        if (index < 0) throw new InvalidOperationException("Der Vorgang ist nicht mehr im Regelprotokoll vorhanden.");
        var revised = (RuleLogEntry[])current.History.Clone();
        revised[index] = update(revised[index]);
        return current with { History = revised };
    });

    public static void CheckCurrent(RuleDocument current, Guid revision, RulePlanStep step)
    {
        var source = step.Key.Message.Mailbox;
        if (current.Revision != revision || !current.Definitions.Rules.Any(rule => rule.Id == step.Key.Rule && rule.Revision == step.Revision &&
            (rule.Scope.Accounts.Length == 0 || rule.Scope.Accounts.Contains(source.AccountId, StringComparer.Ordinal)) &&
            (rule.Scope.Folder is null || rule.Scope.Folder == source.Path) &&
            (!rule.Scope.InboxOnly || step.SourceRole == MailboxRole.Inbox) &&
            (rule.Scope.IncludeSpamAndTrash || step.SourceRole is not (MailboxRole.Trash or MailboxRole.Spam)) &&
            rule.Actions.Any(action => action.Kind == step.Key.Action && (action.Kind != RuleActionKind.Move || action.Target == step.Target))))
            throw new InvalidOperationException("Die bestätigte Regel hat sich geändert. Erstelle eine neue Vorschau.");
    }

    private RuleDocument Change(Func<RuleDocument, RuleDocument> apply)
    {
        lock (_gate)
        {
            ProfileRestoreTransaction.RejectLink(directory);
            Directory.CreateDirectory(directory);
            var lockPath = PathName + ".lock";
            ProfileRestoreTransaction.RejectLink(lockPath);
            using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var current = Read();
            var updated = apply(current);
            if (ReferenceEquals(updated, current)) return current;
            var bytes = MailRuleFormat.Encode(updated, protector);
            var temporary = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { file.Write(bytes); file.Flush(flushToDisk: true); }
                ProfileRestoreTransaction.RejectLink(PathName);
                File.Move(temporary, PathName, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return updated;
        }
    }

    private RuleDocument Read()
    {
        ProfileRestoreTransaction.RejectLink(directory);
        ProfileRestoreTransaction.RejectLink(PathName);
        if (!File.Exists(PathName)) return RuleDocument.Empty;
        using var input = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is < 1 or > MailRuleFormat.FileLimit) throw new InvalidDataException("Die geschützte Regeldatei hat eine ungültige Größe.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return MailRuleFormat.Decode(bytes, protector);
    }

    private static RuleLogEntry[] Retained(RuleLogEntry[] old, RuleDefinitions settings)
    {
        var threshold = DateTimeOffset.UtcNow.AddDays(-settings.RetentionDays);
        return old.Where(entry => entry.Time >= threshold || entry.Status is RuleActionState.Pending or RuleActionState.Uncertain || entry.UndoPending).ToArray();
    }
}

public sealed record RuleResult(RuleActionState Status, RuleFlagUndo? Undo = null, MessageIdentity? Destination = null);

public sealed class RuleApproval
{
    private RulePlanStep[]? _steps;
    public Guid Revision { get; }
    public RuleApproval(RulePlan plan, IReadOnlySet<MessageIdentity> included, bool specialsConfirmed)
    {
        ArgumentNullException.ThrowIfNull(included);
        if (plan.PlanLimited) throw new InvalidOperationException("Die Vorschau ist zu groß. Grenze die bestätigte Menge ein.");
        Revision = plan.CatalogRevision;
        _steps = plan.Steps.Where(step => included.Contains(step.Key.Message)).ToArray();
        if (_steps.Any(step => step.Key.Action is RuleActionKind.Spam or RuleActionKind.Trash) && !specialsConfirmed)
            throw new InvalidOperationException("Spam und Papierkorb erfordern eine zusätzliche Bestätigung.");
    }
    internal RulePlanStep[] Take() => Interlocked.Exchange(ref _steps, null) ?? throw new InvalidOperationException("Diese Bestätigung wurde bereits verwendet.");
}

public static class MailRuleExecution
{
    public static async Task<int> ExecuteAsync(MailRuleStore store, RuleApproval approval,
        Func<RulePlanStep, CancellationToken, Task<RuleResult>> apply, CancellationToken token)
    {
        var steps = approval.Take();
        var count = 0;
        var stopped = new HashSet<MessageIdentity>();
        foreach (var step in steps)
        {
            token.ThrowIfCancellationRequested();
            if (stopped.Contains(step.Key.Message) || step.Key.Action != RuleActionKind.Notice &&
                (step.LocalOnly || step.Stale || OfflineNetwork.IsOffline)) continue;
            if (store.Begin(approval.Revision, step) is not { } entry) continue;
            RuleResult result;
            try
            {
                token.ThrowIfCancellationRequested();
                MailRuleStore.CheckCurrent(store.Load(), approval.Revision, step);
            }
            catch
            {
                store.Finish(entry.Id, new(token.IsCancellationRequested ? RuleActionState.Cancelled : RuleActionState.Conflict));
                throw;
            }
            try { result = step.Key.Action == RuleActionKind.Notice ? new(RuleActionState.Confirmed) : await apply(step, token); }
            catch (MailboxChangedException) { result = new(RuleActionState.Conflict); }
            catch (MailboxRequestException) { result = new(RuleActionState.Failed); }
            catch (Exception) { result = new(RuleActionState.Uncertain); }
            store.Finish(entry.Id, result);
            if (result.Status == RuleActionState.Confirmed) count++;
            else stopped.Add(step.Key.Message);
            if (result.Status == RuleActionState.Uncertain) break;
        }
        return count;
    }
}
