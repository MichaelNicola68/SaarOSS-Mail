// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

internal sealed class DesktopProfileBackup
{
    internal const BackupAreas Supported = BackupAreas.All & ~BackupAreas.Rules;
    private static readonly ProfileFile[] Files =
        [ProfileFile.Accounts, ProfileFile.Preferences, ProfileFile.Layout, ProfileFile.Drafts, ProfileFile.Contacts];
    private readonly DesktopProfile _profile;
    private readonly ILocalDataProtector _composeKey, _contactKey;
    private readonly ProfileRestoreTransaction _restore;

    internal DesktopProfileBackup(DesktopProfile profile)
    {
        _profile = profile;
        _composeKey = ComposeProtection.ForProfile(profile);
        _contactKey = ComposeProtection.ForContacts(profile);
        _restore = new(profile.Data, _composeKey, FilePath);
    }

    private string FilePath(ProfileFile file) => file switch
    {
        ProfileFile.Accounts => Path.Combine(_profile.Data, "konten.json"),
        ProfileFile.Preferences => Path.Combine(_profile.Data, "mailansicht.json"),
        ProfileFile.Layout => Path.Combine(_profile.Configuration, "ansicht.json"),
        ProfileFile.Drafts => Path.Combine(_profile.Data, "nachrichteneditor", "compose.dat"),
        ProfileFile.Contacts => Path.Combine(_profile.Data, "adressbuch", ProtectedContactStore.FileName),
        _ => throw new InvalidDataException("Profilbereich ist in Avalonia nicht verfügbar.")
    };

    internal bool Pending => _restore.HasPending;
    internal RestoreResult ApplyPending() => _restore.ApplyQueued();
    internal ProfileBackup Capture(BackupAreas areas) => Snapshot(Read(), areas & Supported);

    internal sealed record Plan(ProfileChange[] Changes, ProfileBackup Previous, string[] Summary);

    internal Plan Prepare(ProfileBackup backup, BackupAreas areas)
    {
        areas &= Supported & backup.Areas;
        var source = Read();
        var current = Snapshot(source, Supported);
        var accounts = Decode<AccountConfig[]>(source, ProfileFile.Accounts, []).ToList();
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        var bindings = backup.AccountBindings ?? backup.Accounts?.ToDictionary(item => item.Id, item => item.Email, StringComparer.Ordinal) ?? [];
        var warnings = new List<string>();
        var changes = new List<ProfileChange>();
        bool Includes(BackupAreas area) => areas.HasFlag(area);
        void Change(ProfileFile file, byte[] after) => changes.Add(new(file, source[file], after));

        if (Includes(BackupAreas.Accounts))
        {
            var added = 0;
            foreach (var item in backup.Accounts!)
            {
                if (bindings.GetValueOrDefault(item.Id) is not { } address ||
                    !string.Equals(address, item.Email, StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"Konto „{item.Email}“ übersprungen. Die Sicherung enthält keine eindeutige Zuordnung.");
                    continue;
                }
                var match = accounts.FirstOrDefault(entry => string.Equals(entry.Email, item.Email, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    remap[item.Id] = match.Id;
                    warnings.Add($"Vorhandenes Konto „{match.Email}“ und sein geschützter Zugang bleiben erhalten.");
                    continue;
                }
                if (accounts.Any(entry => entry.Id == item.Id) || accounts.Count >= AccountManagement.Limit)
                {
                    warnings.Add($"Konto „{item.Email}“ wegen Kennungskonflikt oder Kontenlimit übersprungen.");
                    continue;
                }
                var fresh = AccountManagement.Portable(item);
                fresh.Id = Guid.NewGuid().ToString("N");
                fresh.CredentialRevision = Guid.NewGuid().ToString("N");
                fresh.Paused = true;
                fresh.DefaultSender = false;
                AccountManagement.Validate(fresh);
                accounts.Add(fresh);
                remap[item.Id] = fresh.Id;
                added++;
            }
            if (added > 0) Change(ProfileFile.Accounts, JsonSerializer.SerializeToUtf8Bytes(accounts));
            warnings.Add($"{added} Konten werden pausiert ergänzt. Neue Konten benötigen eine eigene Anmeldung.");
        }

        string Map(string id)
        {
            if (remap.TryGetValue(id, out var mapped)) return mapped;
            if (!bindings.TryGetValue(id, out var address)) return "";
            var matching = accounts.Where(item => string.Equals(item.Email, address, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (accounts.Any(item => item.Id == id && !string.Equals(item.Email, address, StringComparison.OrdinalIgnoreCase))) return "";
            return matching.Length == 1 ? matching[0].Id : "";
        }

        var prefs = Decode(source, ProfileFile.Preferences, new DesktopMailPreferences());
        var adjusted = prefs;
        if (Includes(BackupAreas.Layout))
        {
            Change(ProfileFile.Layout, JsonSerializer.SerializeToUtf8Bytes(backup.Layout!.Normalize()));
            adjusted = adjusted with { ExpandedAccounts = (backup.ExpandedAccounts ?? []).Select(Map).Where(id => id.Length > 0).Distinct().ToArray() };
            warnings.Add("Fensterlayout, Designs, Nachrichtenspalten und zugeordnete aufgeklappte Konten werden übernommen.");
        }
        if (Includes(BackupAreas.Favorites))
        {
            var imported = backup.Favorites!.Select(item => new OfflineFolderScope(Map(item.AccountId), item.FolderPath))
                .Where(item => item.AccountId.Length > 0);
            var merged = (prefs.Favorites ?? []).Concat(imported).Distinct().ToArray();
            if (merged.Length > 400) throw new InvalidDataException("Die Zusammenführung überschreitet das Limit für Favoriten.");
            adjusted = adjusted with { Favorites = merged };
            warnings.Add($"{merged.Length - (prefs.Favorites?.Distinct().Count() ?? 0)} Favoriten werden ergänzt.");
        }
        if (Includes(BackupAreas.Settings))
        {
            adjusted = adjusted with { IdleLockMinutes = backup.Settings!.IdleLockMinutes };
            warnings.Add("Editoreinstellungen und die gespeicherte Leerlaufzeit werden übernommen. Der aktuelle Online-/Offline-Modus bleibt erhalten.");
        }
        if (adjusted != prefs) Change(ProfileFile.Preferences, JsonSerializer.SerializeToUtf8Bytes(adjusted));

        if (Includes(BackupAreas.Drafts) || Includes(BackupAreas.Signatures) || Includes(BackupAreas.Settings) && backup.EditorPreferences is not null)
        {
            var compose = OutgoingDraftStore.Decode(source[ProfileFile.Drafts], _composeKey);
            if (Includes(BackupAreas.Drafts)) MergeDrafts(backup.Drafts!, compose, Map, warnings);
            if (Includes(BackupAreas.Signatures))
            {
                foreach (var pair in backup.Signatures ?? [])
                    if (Map(pair.Key) is { Length: > 0 } id) compose.Signatures.TryAdd(id, pair.Value);
                if (backup.SignatureCatalog is { } catalog)
                    compose.Catalog = (compose.Catalog ?? MailSignatureCatalog.Empty).Merge(catalog, Map);
                warnings.Add("Signaturen und Standardzuordnungen werden ergänzt. Vorhandene Zuordnungen haben Vorrang.");
            }
            if (Includes(BackupAreas.Settings) && backup.EditorPreferences is { } editor) compose.Editor = editor.Normalize();
            Change(ProfileFile.Drafts, OutgoingDraftStore.Encode(compose, _composeKey));
        }

        if (Includes(BackupAreas.Contacts))
        {
            var merged = ContactRestore.Merge(current.Contacts!, backup.Contacts!, Map);
            warnings.Add($"Adressbuch · {merged.Added} neue Kontakte und {merged.GroupsAdded} neue Gruppen. " +
                $"{merged.Conflicts} Konflikte werden übersprungen. {merged.Unassigned} Einträge haben keine passende Kontozuordnung.");
            if (merged.Added + merged.GroupsAdded > 0)
                Change(ProfileFile.Contacts, ProtectedContactStore.Encode(merged.Book with { Revision = Guid.NewGuid() }, _contactKey));
        }
        if (backup.Areas.HasFlag(BackupAreas.Rules))
            warnings.Add("Regeln aus der WPF-Ausgabe stehen in diesem Wiederherstellungsassistenten nicht zur Verfügung.");
        return new(changes.ToArray(), current, warnings.ToArray());
    }

    internal string Queue(Plan plan, string previous, byte[] password)
    {
        if (plan.Changes.Length == 0) throw new InvalidOperationException("Die Auswahl enthält keine Änderungen.");
        foreach (var change in plan.Changes)
            DesktopProfile.EnsurePrivateDirectory(Path.GetDirectoryName(FilePath(change.File))!);
        var hash = ProfileBackupFile.SaveNew(previous, plan.Previous, password);
        _restore.Queue(plan.Changes);
        return hash;
    }

    private Dictionary<ProfileFile, byte[]?> Read() => Files.ToDictionary(file => file, _restore.Read);

    private ProfileBackup Snapshot(Dictionary<ProfileFile, byte[]?> raw, BackupAreas areas)
    {
        bool Includes(BackupAreas area) => areas.HasFlag(area);
        var prefs = Decode(raw, ProfileFile.Preferences, new DesktopMailPreferences());
        var accounts = Decode<AccountConfig[]>(raw, ProfileFile.Accounts, []);
        var compose = (areas & (BackupAreas.Drafts | BackupAreas.Signatures | BackupAreas.Settings)) == 0
            ? new OutgoingDraftStore.StoreState() : OutgoingDraftStore.Decode(raw[ProfileFile.Drafts], _composeKey);
        return new(DateTimeOffset.UtcNow, Includes(BackupAreas.Accounts) ? accounts.Select(AccountManagement.Portable).ToArray() : null,
            Includes(BackupAreas.Settings) ? new MailPreferences { IdleLockMinutes = prefs.IdleLockMinutes } : null,
            Includes(BackupAreas.Layout) ? Decode(raw, ProfileFile.Layout, new UiLayoutSettings()).Normalize() : null,
            Includes(BackupAreas.Layout) ? prefs.ExpandedAccounts ?? [] : null,
            Includes(BackupAreas.Favorites) ? (prefs.Favorites ?? []).Select(item => new FavoriteFolderReference(item.AccountId, item.Path)).ToArray() : null,
            Includes(BackupAreas.Drafts) ? new PortableDrafts(compose.Drafts.Select(Portable).ToArray(), compose.RemovedIds.ToArray(), compose.Recipients, compose.Editor) : null,
            Includes(BackupAreas.Signatures) ? compose.Signatures : null)
        {
            AccountBindings = accounts.ToDictionary(item => item.Id, item => item.Email),
            EditorPreferences = Includes(BackupAreas.Settings) ? compose.Editor : null,
            SignatureCatalog = Includes(BackupAreas.Signatures) ? compose.Catalog : null,
            Contacts = Includes(BackupAreas.Contacts) ? ProtectedContactStore.Decode(raw[ProfileFile.Contacts], _contactKey) : null
        };
    }

    private static OutgoingDraft Portable(OutgoingDraft item) => item with
    {
        Attachments = [],
        AttachmentsToReselect = Math.Min(10, item.Attachments.Length + item.AttachmentsToReselect)
    };

    private static void MergeDrafts(PortableDrafts incoming, OutgoingDraftStore.StoreState state, Func<string, string> map, List<string> summary)
    {
        var existing = state.Drafts.Select(item => item.Id).ToHashSet();
        foreach (var id in incoming.RemovedIds)
            if (!existing.Contains(id)) state.RemovedIds.Add(id);
        var count = 0;
        foreach (var item in incoming.Entries)
        {
            if (item.Quote is { } quote && !ComposeQuote.IsValid(quote)) throw new InvalidDataException("Ein gesichertes Zitat überschreitet die Grenzen.");
            if (state.RemovedIds.Contains(item.Id) || !existing.Add(item.Id)) continue;
            if (state.Drafts.Count >= 150) throw new InvalidDataException("Die Zusammenführung überschreitet das Entwurfslimit.");
            var signature = item.Signature;
            if (signature?.Edited is { AccountId: { } source } edited)
            {
                var target = map(source);
                signature = signature with { Edited = target.Length == 0 ? null : edited with { AccountId = target } };
            }
            state.Drafts.Add(item with
            {
                AccountId = map(item.AccountId), ExpectedAccountId = map(item.ExpectedAccountId), Signature = signature,
                PrivateContactScopes = item.PrivateContactScopes?.ToDictionary(pair => pair.Key, pair => map(pair.Value), StringComparer.Ordinal)
            });
            count++;
        }
        foreach (var pair in incoming.Recipients)
            if (map(pair.Key) is { Length: > 0 } id) state.Recipients.TryAdd(id, pair.Value);
        summary.Add($"{count} Entwürfe und Versandzustände werden ergänzt. {incoming.Entries.Length - count} vorhandene oder entfernte IDs bleiben erhalten. " +
            "Lokale Entwurfsanhänge müssen gegebenenfalls neu ausgewählt werden.");
    }

    private static T Decode<T>(Dictionary<ProfileFile, byte[]?> raw, ProfileFile file, T fallback) => raw[file] is { } bytes
        ? JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Eine Profildatei ist unlesbar.") : fallback;
}
