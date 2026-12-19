// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed class ProfileBackupService
{
    private readonly ProfileRestoreTransaction _transaction;
    private readonly ILocalDataProtector _protector;

    public ProfileBackupService(string profile, ILocalDataProtector? protector = null)
    {
        _protector = protector ?? PlatformServices.Protection;
        _transaction = new(profile, _protector);
    }

    public ProfileBackup Capture(BackupAreas areas) => Snapshot(areas, ReadCurrent(areas));
    public bool HasPendingRestore => _transaction.HasPending;
    public RestoreResult ApplyPendingRestore() => _transaction.ApplyQueued();

    public ProfileRestorePlan Plan(ProfileBackup backup, BackupAreas selected)
    {
        selected &= backup.Areas;
        if (selected == BackupAreas.None) throw new InvalidOperationException("Wähle mindestens einen Datenbereich.");
        var original = ReadCurrent(BackupAreas.All);
        var current = Snapshot(BackupAreas.All, original);
        var existingAccounts = original[ProfileFile.Accounts] is { } accountBytes
            ? JsonSerializer.Deserialize<AccountConfig[]>(accountBytes) ?? throw new InvalidDataException("Die Kontodatei ist unlesbar.") : [];
        var accounts = existingAccounts.ToList();
        var importedIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var changes = new List<ProfileChange>();
        bool Selected(BackupAreas area) => selected.HasFlag(area);
        void Add(ProfileFile file, byte[] data) => changes.Add(new(file, original[file], data));

        if (Selected(BackupAreas.Accounts))
        {
            foreach (var account in backup.Accounts!)
            {
                var conflict = accounts.Any(existing => existing.Id.Equals(account.Id, StringComparison.OrdinalIgnoreCase) ||
                    existing.Email.Equals(account.Email, StringComparison.OrdinalIgnoreCase));
                if (conflict) { warnings.Add($"{account.Email}: bestehendes Konto bleibt erhalten."); continue; }
                if (accounts.Count >= AccountManagement.Limit) { warnings.Add($"{account.Email}: Kontenlimit erreicht."); continue; }
                var fresh = AccountManagement.Portable(account);
                fresh.Id = Guid.NewGuid().ToString("N");
                fresh.Paused = true;
                if (accounts.Any(existing => existing.DefaultSender)) fresh.DefaultSender = false;
                accounts.Add(fresh);
                importedIds[account.Id] = fresh.Id;
            }
            if (accounts.Count != existingAccounts.Length)
            {
                Add(ProfileFile.Accounts, JsonSerializer.SerializeToUtf8Bytes(accounts));
                warnings.Add($"{accounts.Count - existingAccounts.Length} neue Konten werden pausiert eingerichtet. Zugangsdaten müssen anschließend separat eingerichtet werden.");
            }
        }

        var knownIds = accounts.Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        // A matching identifier with a different address must not bind a restored draft to the wrong account.
        var bindings = backup.AccountBindings ?? backup.Accounts?.GroupBy(account => account.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Email) ?? [];
        var conflictingIds = bindings.Where(binding => accounts.Any(account => account.Id == binding.Key &&
                !account.Email.Equals(binding.Value, StringComparison.OrdinalIgnoreCase)))
            .Select(binding => binding.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var id in conflictingIds) warnings.Add($"Kontozuordnung für {bindings[id]} stimmt nicht überein.");
        string Map(string id) => importedIds.TryGetValue(id, out var localId) ? localId :
            knownIds.Contains(id) && !conflictingIds.Contains(id) ? id : "";
        string Bound(string id) => bindings.ContainsKey(id) ? Map(id) : "";
        if (Selected(BackupAreas.Settings) || Selected(BackupAreas.Favorites))
        {
            var settings = Selected(BackupAreas.Settings) ? backup.Settings! : current.Settings!;
            var favorites = Selected(BackupAreas.Favorites) ? current.Favorites!.Concat(backup.Favorites!
                    .Select(favorite => favorite with { AccountId = Bound(favorite.AccountId) }).Where(favorite => favorite.AccountId.Length > 0)).Distinct().ToArray()
                : current.Favorites!;
            if (favorites.Length > 500) throw new InvalidDataException("Zu viele Favoriten nach der Zusammenführung.");
            var savedSmartFolders = current.Settings!.SmartFolders.ToList();
            if (Selected(BackupAreas.Settings))
            {
                foreach (var definition in backup.Settings!.SmartFolders)
                {
                    if (savedSmartFolders.Count >= SmartFolderDefinition.Limit ||
                        savedSmartFolders.Any(existing => existing.Id == definition.Id || existing.Name.Equals(definition.Name, StringComparison.CurrentCultureIgnoreCase)))
                    {
                        warnings.Add($"Smart-Ordner „{definition.Name}“ konnte wegen eines Konflikts oder der Anzahlgrenze nicht ergänzt werden.");
                        continue;
                    }
                    var assigned = definition.Criteria.AccountIds;
                    var remapped = assigned?.Select(Bound).Where(id => id.Length > 0).Distinct().ToArray();
                    if (assigned is not null && remapped!.Length < assigned.Length)
                        warnings.Add($"Smart-Ordner „{definition.Name}“ enthält Konten, die nicht zugeordnet werden konnten.");
                    savedSmartFolders.Add(definition with { Criteria = definition.Criteria with { AccountIds = remapped } });
                }
            }
            Add(ProfileFile.Preferences, JsonSerializer.SerializeToUtf8Bytes(settings with
                { FavoriteFolders = favorites, SmartFolders = savedSmartFolders.ToArray() }));
        }
        if (Selected(BackupAreas.Layout))
        {
            Add(ProfileFile.Layout, JsonSerializer.SerializeToUtf8Bytes(backup.Layout!.Normalize()));
            Add(ProfileFile.Navigation, JsonSerializer.SerializeToUtf8Bytes((backup.ExpandedAccounts ?? []).Select(Bound).Where(id => id.Length > 0).Distinct().ToArray()));
        }
        if (Selected(BackupAreas.Drafts) || Selected(BackupAreas.Signatures) || Selected(BackupAreas.Settings) && backup.EditorPreferences is not null)
        {
            var compose = OutgoingDraftStore.Decode(original[ProfileFile.Drafts], _protector);
            if (Selected(BackupAreas.Drafts))
            {
                var existingIds = compose.Drafts.Select(d => d.Id).ToHashSet();
                foreach (var id in backup.Drafts!.RemovedIds)
                    if (!existingIds.Contains(id)) compose.RemovedIds.Add(id);
                foreach (var draft in backup.Drafts.Entries)
                {
                    if (compose.RemovedIds.Contains(draft.Id) || !existingIds.Add(draft.Id)) continue;
                    if (compose.Drafts.Count >= 150) throw new InvalidDataException("Zu viele Entwürfe nach der Zusammenführung.");
                    var selectedSignature = draft.Signature;
                    if (selectedSignature?.Edited is { AccountId: { } source } edited)
                    {
                        var target = Bound(source);
                        selectedSignature = selectedSignature with { Edited = target.Length == 0 ? null : edited with { AccountId = target } };
                    }
                    compose.Drafts.Add(draft with { AccountId = Bound(draft.AccountId), ExpectedAccountId = Bound(draft.ExpectedAccountId),
                        Signature = selectedSignature, PrivateContactScopes = draft.PrivateContactScopes?.ToDictionary(binding => binding.Key, binding => Bound(binding.Value), StringComparer.Ordinal) });
                }
                foreach (var pair in backup.Drafts.Recipients)
                    if (Bound(pair.Key) is { Length: > 0 } id) compose.Recipients.TryAdd(id, pair.Value);
                warnings.Add("Bestehende Entwürfe bleiben erhalten. Importierte Anhänge müssen bei Bedarf neu ausgewählt werden.");
            }
            if (Selected(BackupAreas.Signatures))
            {
                foreach (var pair in backup.Signatures ?? [])
                    if (Bound(pair.Key) is { Length: > 0 } id) compose.Signatures.TryAdd(id, pair.Value);
                if (backup.SignatureCatalog is {} catalog)
                    compose.Catalog = (compose.Catalog ?? MailSignatureCatalog.Empty).Merge(catalog, Bound);
                warnings.Add("Gemeinsame Signaturen und Signaturen eindeutig zugeordneter Konten werden ergänzt. Vorhandene Signaturen und Vorgaben haben Vorrang.");
            }
            if (Selected(BackupAreas.Settings) && backup.EditorPreferences is { } editor) compose.Editor = editor.Normalize();
            Add(ProfileFile.Drafts, OutgoingDraftStore.Encode(compose, _protector));
        }
        if (Selected(BackupAreas.Contacts))
        {
            var existing = current.Contacts ?? new AddressBookDocument();
            var merged = ContactRestore.Merge(existing, backup.Contacts!, Bound);
            warnings.Add($"Adressbuch: {merged.Added} Kontakte und {merged.GroupsAdded} Gruppen werden ergänzt. {merged.Conflicts} Überschneidungen bleiben im vorhandenen Stand. {merged.Unassigned} Einträge ohne eindeutiges Konto werden übersprungen.");
            if (merged.Added > 0 || merged.GroupsAdded > 0 || merged.Book.Preferences != existing.Preferences)
                Add(ProfileFile.Contacts, ProtectedContactStore.Encode(merged.Book with { Revision = Guid.NewGuid() }, _protector));
        }
        if (Selected(BackupAreas.Rules))
        {
            var old = MailRuleFormat.Decode(original[ProfileFile.Rules], _protector);
            var validSmart = current.Settings!.SmartFolders.Select(item => item.Id).ToHashSet();
            if (Selected(BackupAreas.Settings)) validSmart.UnionWith(backup.Settings!.SmartFolders.Select(item => item.Id));
            var candidates = new List<MailRule>();
            foreach (var rule in backup.Rules!.Rules)
            {
                var ids = rule.Scope.Accounts.Select(Bound).ToArray();
                var conditions = rule.Conditions.Select(condition => condition.Field != RuleField.Account ? condition :
                    condition with { Value = Bound(condition.Value) }).ToArray();
                if (ids.Any(id => id.Length == 0) || conditions.Any(condition => condition.Value.Length == 0) ||
                    rule.Scope.SmartFolder is { } id && !validSmart.Contains(id))
                {
                    warnings.Add($"Regel „{rule.Name}“ übersprungen. Ihr Konto oder Smart-Ordner konnte nicht eindeutig zugeordnet werden.");
                    continue;
                }
                candidates.Add(rule with { Scope = rule.Scope with { Accounts = ids }, Conditions = conditions });
            }
            var settings = original[ProfileFile.Rules] is null ? old.Definitions with
                { RetentionDays = backup.Rules.RetentionDays, JournalLimit = backup.Rules.JournalLimit } : old.Definitions;
            var merged = MailRuleFormat.Merge(settings, candidates);
            var added = merged.Rules.Length - old.Definitions.Rules.Length;
            warnings.Add($"Regeln: {added} werden deaktiviert ergänzt. {candidates.Count - added} Überschneidungen bleiben im vorhandenen Stand.");
            if (added > 0 || original[ProfileFile.Rules] is null)
                Add(ProfileFile.Rules, MailRuleFormat.Encode(old with { Revision = Guid.NewGuid(), Definitions = merged }, _protector));
        }
        return new(changes.ToArray(), current, warnings.ToArray());
    }

    public string Queue(ProfileRestorePlan plan, string safetyBackup, byte[] password, CancellationToken cancel = default)
    {
        if (plan.Changes.Length == 0) throw new InvalidOperationException("Die Auswahl ergibt keine Änderungen.");
        var hash = ProfileBackupFile.SaveNew(safetyBackup, plan.Previous, password, cancel);
        cancel.ThrowIfCancellationRequested();
        _transaction.Queue(plan.Changes);
        return hash;
    }

    private Dictionary<ProfileFile, byte[]?> ReadCurrent(BackupAreas areas)
    {
        var raw = new Dictionary<ProfileFile, byte[]?>();
        foreach (var file in Enum.GetValues<ProfileFile>())
        {
            var include = file switch
            {
                ProfileFile.Accounts => areas != BackupAreas.None,
                ProfileFile.Preferences => (areas & (BackupAreas.Settings | BackupAreas.Favorites)) != 0,
                ProfileFile.Layout or ProfileFile.Navigation => areas.HasFlag(BackupAreas.Layout),
                ProfileFile.Contacts => areas.HasFlag(BackupAreas.Contacts),
                ProfileFile.Rules => areas.HasFlag(BackupAreas.Rules),
                _ => (areas & (BackupAreas.Drafts | BackupAreas.Signatures | BackupAreas.Settings)) != 0
            };
            raw[file] = include ? _transaction.Read(file) : null;
        }
        return raw;
    }

    private ProfileBackup Snapshot(BackupAreas areas, Dictionary<ProfileFile, byte[]?> raw)
    {
        T Data<T>(ProfileFile file, T empty) => raw[file] is { } bytes
            ? JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Eine lokale Profildatei ist unlesbar.") : empty;
        var prefs = Data(ProfileFile.Preferences, new MailPreferences());
        var compose = OutgoingDraftStore.Decode(raw[ProfileFile.Drafts], _protector);
        var drafts = compose.Drafts.Select(draft => draft with { Attachments = [],
            AttachmentsToReselect = Math.Min(10, draft.Attachments.Length + draft.AttachmentsToReselect) }).ToArray();
        return new(DateTimeOffset.UtcNow,
            areas.HasFlag(BackupAreas.Accounts) ? Data<AccountConfig[]>(ProfileFile.Accounts, []).Select(AccountManagement.Portable).ToArray() : null,
            areas.HasFlag(BackupAreas.Settings) ? prefs with { FavoriteFolders = [] } : null,
            areas.HasFlag(BackupAreas.Layout) ? Data(ProfileFile.Layout, new UiLayoutSettings()) : null,
            areas.HasFlag(BackupAreas.Layout) ? Data<string[]>(ProfileFile.Navigation, []) : null,
            areas.HasFlag(BackupAreas.Favorites) ? prefs.FavoriteFolders : null,
            areas.HasFlag(BackupAreas.Drafts) ? new(drafts, compose.RemovedIds.ToArray(), compose.Recipients, compose.Editor) : null,
            areas.HasFlag(BackupAreas.Signatures) ? compose.Signatures : null)
        {
            AccountBindings = (areas & (BackupAreas.Signatures | BackupAreas.Drafts | BackupAreas.Favorites | BackupAreas.Layout | BackupAreas.Contacts | BackupAreas.Rules)) != 0 ||
                areas.HasFlag(BackupAreas.Settings) && prefs.SmartFolders.Any(definition => definition.Criteria.AccountIds is not null)
                ? Data<AccountConfig[]>(ProfileFile.Accounts, []).ToDictionary(account => account.Id, account => account.Email)
                : null,
            Contacts = areas.HasFlag(BackupAreas.Contacts) && raw[ProfileFile.Contacts] is { } contactBytes ? ProtectedContactStore.Decode(contactBytes, _protector) :
                areas == BackupAreas.Contacts ? new AddressBookDocument() : null,
            EditorPreferences = areas.HasFlag(BackupAreas.Settings) ? compose.Editor : null,
            SignatureCatalog = areas.HasFlag(BackupAreas.Signatures) ? compose.Catalog : null,
            Rules = areas.HasFlag(BackupAreas.Rules) && (raw[ProfileFile.Rules] is not null || areas == BackupAreas.Rules)
                ? MailRuleFormat.Decode(raw[ProfileFile.Rules], _protector).Definitions : null
        };
    }
}

public sealed record ProfileRestorePlan(ProfileChange[] Changes, ProfileBackup Previous, string[] Warnings);
