// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public static class MailRuleFormat
{
    public const int Limit = 100;
    public const int FileLimit = 12 * 1024 * 1024;
    private const int TransferLimit = 2 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 20, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static void Validate(RuleDefinitions data)
    {
        if (data.Format != 1 || data.Rules is null or { Length: > Limit } || data.RetentionDays is < 1 or > 365 ||
            data.JournalLimit is < 100 or > 10000)
            throw new InvalidDataException("Das Regelwerk verwendet ein unbekanntes Format oder überschreitet die eingestellten Grenzen.");
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in data.Rules)
        {
            if (rule is null || rule.Id == Guid.Empty || !ids.Add(rule.Id) || !Text(rule.Name, 90) || !names.Add(rule.Name.Trim()) ||
                rule.Revision is < 1 or >= int.MaxValue || rule.Scope is null ||
                rule.Scope.Accounts is null or { Length: > AccountManagement.Limit } || rule.Scope.Accounts.Any(id => !Text(id, 128)) ||
                rule.Scope.Accounts.Distinct(StringComparer.Ordinal).Count() != rule.Scope.Accounts.Length ||
                rule.Scope.Folder is not null && !Text(rule.Scope.Folder, 1024) || rule.Scope.SmartFolder == Guid.Empty ||
                rule.Conditions is null or { Length: < 1 or > 20 } || rule.Actions is null or { Length: < 1 or > 8 })
                throw new InvalidDataException("Mindestens eine Regel hat eine ungültige Kennung, einen doppelten Namen oder keine Bedingungen und Aktionen.");
            foreach (var condition in rule.Conditions) ValidateCondition(condition);
            foreach (var action in rule.Actions)
                if (action is null || !Enum.IsDefined(action.Kind) ||
                    (action.Kind == RuleActionKind.Move ? !Text(action.Target, 1024) : action.Target is not null))
                    throw new InvalidDataException("Die Regel enthält eine unbekannte Aktion oder ein ungültiges Ordnerziel.");
            if (rule.Actions.DistinctBy(action => action.Kind).Count() != rule.Actions.Length ||
                rule.Actions.Count(action => action.IsMove) > 1 ||
                rule.Actions.Select((value, index) => (value, index)).Any(item =>
                    (item.value.IsMove || item.value.Kind == RuleActionKind.Stop) && item.index != rule.Actions.Length - 1))
                throw new InvalidDataException("Verschieben oder Verarbeitung beenden muss die letzte Aktion sein. Jede Aktion darf einmal vorkommen.");
            if (rule.Automatic && !MailRuleEngine.AutomaticAllowed(rule))
                throw new InvalidDataException("Automatische Regeln dürfen nur lokale Hinweise für bestätigte gewöhnliche Ordner erzeugen.");
        }
    }

    internal static bool Text(string? value, int maximum) => value is { Length: > 0 } && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static void ValidateCondition(RuleCondition? condition)
    {
        if (condition is null || !Enum.IsDefined(condition.Field) || !MailRuleEngine.Comparisons(condition.Field).Contains(condition.Comparison) ||
            !Text(condition.Value, condition.Field == RuleField.Folder ? 1024 : 512) ||
            (condition.Comparison == RuleComparison.Between ? !Text(condition.Until, 32) : condition.Until is not null))
            throw new InvalidDataException("Die Regel enthält eine unbekannte oder unvollständige Bedingung.");
        if (condition.Field is RuleField.Date or RuleField.AgeDays or RuleField.Size)
        {
            var first = Measure(condition.Field, condition.Value);
            if (condition.Until is { } last && Measure(condition.Field, last) < first)
                throw new InvalidDataException("Das Ende des Bereichs liegt vor seinem Beginn.");
        }
        if (condition.Field is RuleField.Read or RuleField.Flagged or RuleField.HasAttachment or RuleField.KnownContact or RuleField.OpenPgpEncrypted &&
            condition.Value is not ("ja" or "nein") ||
            condition.Field == RuleField.Signature && !Enum.GetNames<OpenPgpSignatureStatus>().Contains(condition.Value) ||
            condition.Field == RuleField.SecurityStatus && (!Enum.GetNames<PhishingStatus>().Contains(condition.Value) || condition.Value is "NotChecked" or "Incomplete"))
            throw new InvalidDataException("Wähle für diese Bedingung einen unterstützten Status aus.");
    }

    internal static long Measure(RuleField field, string input)
    {
        if (field == RuleField.Date && DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.DayNumber;
        if (field != RuleField.Date && long.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number;
        throw new InvalidDataException("Datumswerte müssen das Format JJJJ-MM-TT haben. Alter und Größe brauchen eine nicht negative Ganzzahl.");
    }

    public static RuleDefinitions ReadTransfer(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 2 or > TransferLimit) throw new InvalidDataException("Die Regeldatei überschreitet das Importlimit von 2 MiB oder ist leer.");
        try
        {
            var rules = JsonSerializer.Deserialize<RuleDefinitions>(file, Json) ?? throw new InvalidDataException("In der Datei fehlt das Regelwerk.");
            Validate(rules);
            return rules with { Rules = rules.Rules.Select(rule => rule with { Enabled = false, Automatic = false }).ToArray() };
        }
        catch (JsonException) { throw new InvalidDataException("Die Regeldatei ist unvollständig oder enthält unbekannte Angaben."); }
    }

    public static void Export(string path, RuleDefinitions rules)
    {
        Validate(rules);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(rules with { Rules = rules.Rules.Select(rule => rule with { Enabled = false, Automatic = false }).ToArray() }, Json);
        try
        {
            if (bytes.Length > TransferLimit) throw new InvalidDataException("Diese Regelauswahl überschreitet das Exportlimit von 2 MiB.");
            OpenPgpKeyBackup.SaveNewFile(path, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static bool SameRule(MailRule first, MailRule second) =>
        first.AllConditions == second.AllConditions && first.Scope.Folder == second.Scope.Folder &&
        first.Scope.InboxOnly == second.Scope.InboxOnly && first.Scope.SmartFolder == second.Scope.SmartFolder &&
        first.Scope.IncludeSpamAndTrash == second.Scope.IncludeSpamAndTrash &&
        first.Scope.Accounts.Order(StringComparer.Ordinal).SequenceEqual(second.Scope.Accounts.Order(StringComparer.Ordinal)) &&
        first.Conditions.SequenceEqual(second.Conditions) && first.Actions.SequenceEqual(second.Actions);

    public static RuleDefinitions Merge(RuleDefinitions existing, IEnumerable<MailRule> incoming)
    {
        var accepted = existing.Rules.ToList();
        foreach (var rule in incoming)
        {
            if (accepted.Any(candidate => candidate.Id == rule.Id || candidate.Name.Equals(rule.Name, StringComparison.OrdinalIgnoreCase) || SameRule(candidate, rule))) continue;
            accepted.Add(rule with { Enabled = false, Automatic = false });
        }
        var merged = existing with { Rules = accepted.ToArray() };
        Validate(merged);
        return merged;
    }

    public static byte[] Encode(RuleDocument document, ILocalDataProtector protector)
    {
        Validate(document.Definitions);
        ValidateHistory(document.History);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        try
        {
            if (bytes.Length > FileLimit - 8192) throw new InvalidDataException("Das Regelwerk überschreitet die geschützte Speichergrenze.");
            return protector.Protect(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static RuleDocument Decode(byte[]? raw, ILocalDataProtector protector)
    {
        if (raw is null) return RuleDocument.Empty;
        if (raw.Length is < 1 or > FileLimit) throw new InvalidDataException("Die geschützte Regeldatei ist zu groß oder leer.");
        var plain = protector.Unprotect(raw);
        try
        {
            if (plain.Length > FileLimit) throw new InvalidDataException("Das entschlüsselte Regelwerk überschreitet die Größenbegrenzung.");
            var document = JsonSerializer.Deserialize<RuleDocument>(plain, Json) ?? throw new InvalidDataException("Die Regeldatei ist unlesbar.");
            if (document.Definitions is null) throw new InvalidDataException("Im Regelwerk fehlt der Definitionsbereich.");
            Validate(document.Definitions);
            ValidateHistory(document.History);
            return document;
        }
        catch (JsonException) { throw new InvalidDataException("Die geschützte Regeldatei enthält ungültige Daten."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void ValidateHistory(RuleLogEntry[] history)
    {
        if (history is null or { Length: > 10000 } || history.Any(entry => entry is null || entry.Id == Guid.Empty ||
            entry.Key.Rule == Guid.Empty || !MailRuleEngine.ValidId(entry.Key.Message) || entry.Key.Action == RuleActionKind.Stop ||
            !Enum.IsDefined(entry.Key.Action) || !Enum.IsDefined(entry.Status) || !Enum.IsDefined(entry.Role) ||
            entry.UndoOutcome is { } outcome && !Enum.IsDefined(outcome) ||
            !Text(entry.RuleName, 90) || entry.RuleRevision < 1 || entry.Target is not null && !Text(entry.Target, 1024) ||
            entry.Destination is { } destination && (!MailRuleEngine.ValidId(destination) || destination.Mailbox.AccountId != entry.Key.Message.Mailbox.AccountId) ||
            entry.Undo is { } undo && (undo.ModSequence == 0 || !Enum.IsDefined(undo.RestoreAction) || undo.RestoreAction == MailboxAction.Move)) ||
            history.Select(entry => entry.Id).Distinct().Count() != history.Length)
            throw new InvalidDataException("Das geschützte Regelprotokoll ist ungültig.");
    }
}
