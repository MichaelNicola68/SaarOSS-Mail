// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

/// <summary>Die WPF-Entwurfszustände in einer getrennten, geschützten Avalonia-Ablage.</summary>
public sealed class OutgoingDraftStore
{
    internal const int MaxStoreBytes = 24 * 1024 * 1024;
    private readonly string _directory;
    private readonly ILocalDataProtector _protector;

    public OutgoingDraftStore(DesktopProfile profile) : this(Path.Combine(profile.Data, "nachrichteneditor"), ComposeProtection.ForProfile(profile)) { }

    internal OutgoingDraftStore(string directory, ILocalDataProtector protector)
    {
        _directory = directory;
        _protector = protector;
    }

    public OutgoingDraft[] List() => Access(false, state => state.Drafts.OrderByDescending(draft => draft.ModifiedAt).ToArray());
    public string Signature(string accountId) => Access(false, state => state.Signatures.GetValueOrDefault(accountId, ""));
    public string[] KnownRecipients(string accountId) => Access(false, state => state.Recipients.GetValueOrDefault(accountId, []).ToArray());
    public ComposePreferences EditorPreferences() => Access(false, state => state.Editor.Normalize());
    public MailSignatureCatalog SignatureCatalog() => Access(false, state => state.Catalog ?? MailSignatureCatalog.Empty);

    public void SaveManagedSignature(MailSignature signature, bool replace)
    {
        var safe = MailSignatureFiles.Validate(signature);
        Access(true, state =>
        {
            var catalog = state.Catalog ?? MailSignatureCatalog.Empty;
            var old = catalog.Entries.FirstOrDefault(entry => entry.Id == safe.Id);
            if (replace != (old is not null))
                throw new InvalidOperationException("Die Signatur wurde inzwischen geändert. Öffne die Verwaltung erneut.");
            if (old is not null && old.AccountId != safe.AccountId)
                throw new InvalidOperationException("Kopiere eine Signatur, wenn du ihren Kontobereich ändern möchtest.");
            if (old is null && catalog.Entries.Length >= 150) throw new InvalidOperationException("Die Signaturverwaltung ist voll.");
            state.Catalog = catalog with { Entries = [.. catalog.Entries.Where(entry => entry.Id != safe.Id), safe] };
            return true;
        });
    }

    public void RemoveManagedSignature(Guid id) => Access(true, state =>
    {
        var catalog = state.Catalog ?? MailSignatureCatalog.Empty;
        var defaults = catalog.Defaults.ToDictionary(pair => pair.Key, pair => new SignatureDefaults(
            pair.Value.New == id ? null : pair.Value.New, pair.Value.Reply == id ? null : pair.Value.Reply,
            pair.Value.Forward == id ? null : pair.Value.Forward), StringComparer.Ordinal);
        state.Catalog = new(catalog.Entries.Where(item => item.Id != id).ToArray(), defaults);
        return true;
    });

    public void SaveSignatureDefaults(string account, SignatureDefaults defaults) => Access(true, state =>
    {
        var catalog = state.Catalog ?? MailSignatureCatalog.Empty;
        if (string.IsNullOrWhiteSpace(account) || new[] { defaults.New, defaults.Reply, defaults.Forward }.Any(id =>
            id.HasValue && !catalog.Entries.Any(entry => entry.Id == id && (entry.AccountId is null || entry.AccountId == account))))
            throw new InvalidOperationException("Eine ausgewählte Standardsignatur ist für das Konto nicht mehr verfügbar.");
        catalog.Defaults[account] = defaults;
        state.Catalog = catalog;
        return true;
    });

    public void SaveEditorPreferences(ComposePreferences preferences) =>
        Access(true, state => state.Editor = preferences.Normalize());

    public void SaveSignature(string accountId, string signature)
    {
        if (string.IsNullOrWhiteSpace(accountId) || signature.Length > 4000 || signature.Contains('\0'))
            throw new InvalidOperationException("Die Signatur muss einem Konto zugeordnet sein und darf höchstens 4.000 Zeichen enthalten.");
        Access(true, state => { state.Signatures[accountId] = signature; return true; });
    }

    public OutgoingDraft Save(OutgoingDraft draft) => Access(true, state => StoreDraft(state, draft, OutgoingState.Editable, ""));

    public OutgoingDraft Begin(OutgoingDraft draft, string messageId) =>
        Access(true, state => StoreDraft(state, draft, OutgoingState.Submitting, messageId));

    public void RemoveLocalEntry(OutgoingDraft draft)
    {
        Access(true, state =>
        {
            var existing = state.Drafts.Find(item => item.Id == draft.Id);
            if (existing is null || existing.Revision != draft.Revision ||
                existing.State is not (OutgoingState.Editable or OutgoingState.Accepted))
                throw new InvalidOperationException("Der lokale Eintrag kann in diesem Zustand nicht entfernt werden.");
            state.Drafts.Remove(existing);
            state.RemovedIds.Add(draft.Id);
            return true;
        });
    }

    public OutgoingDraft Finish(OutgoingDraft locked, OutgoingState outcome, bool? savedCopy = null, IEnumerable<string>? recipients = null)
    {
        return Access(true, state =>
        {
            var index = state.Drafts.FindIndex(draft => draft.Id == locked.Id);
            if (index < 0 || state.Drafts[index].Revision != locked.Revision ||
                state.Drafts[index].State is not (OutgoingState.Submitting or OutgoingState.Accepted))
                throw new InvalidOperationException("Der Versandzustand wurde inzwischen geändert.");
            if (state.Drafts[index].State == OutgoingState.Accepted && outcome != OutgoingState.Accepted)
                throw new InvalidOperationException("Eine bestätigte SMTP-Übergabe kann nicht zurückgesetzt werden.");
            var updated = locked with { Revision = Guid.NewGuid(), State = outcome, SentCopySaved = savedCopy, ModifiedAt = DateTimeOffset.Now };
            state.Drafts[index] = updated;
            if (outcome == OutgoingState.Accepted && recipients is not null)
                state.Recipients[locked.AccountId] = recipients.Concat(state.Recipients.GetValueOrDefault(locked.AccountId, []))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(400).ToArray();
            return updated;
        });
    }

    private static OutgoingDraft StoreDraft(StoreState state, OutgoingDraft draft, OutgoingState next, string messageId)
    {
        if (draft.State != OutgoingState.Editable || draft.Id == Guid.Empty || state.RemovedIds.Contains(draft.Id) ||
            draft.Body.Length > 256 * 1024 || draft.Subject.Length > 512 ||
            draft.To.Length > 8192 || draft.Cc.Length > 8192 || draft.Bcc.Length > 8192 ||
            draft.Attachments.Length > 10 || draft.PrivateContactScopes is { Count: > 50 } ||
            draft.Quote is { } quote && !ComposeQuote.IsValid(quote))
            throw new InvalidOperationException("Der Entwurf ist gesperrt oder überschreitet die lokalen Größenlimits.");
        if (draft.Document is { } document)
        {
            var safe = SafeMailHtml.Validate(document);
            draft = draft with { Document = safe.Document, Body = safe.PlainText };
        }
        if (draft.Signature?.Edited is {} edited)
            draft = draft with { Signature = draft.Signature with { Edited = MailSignatureFiles.Validate(edited) } };
        var index = state.Drafts.FindIndex(item => item.Id == draft.Id);
        if (index >= 0 && (state.Drafts[index].State != OutgoingState.Editable || state.Drafts[index].Revision != draft.Revision) ||
            index < 0 && draft.Revision != Guid.Empty)
            throw new InvalidOperationException("Der Entwurf wurde inzwischen bearbeitet oder zur Übergabe gesperrt. Öffne ihn erneut.");
        if (index < 0 && state.Drafts.Count >= 150)
            throw new InvalidOperationException("Die lokale Ablage enthält bereits 150 Entwürfe.");
        var updated = draft with { Revision = Guid.NewGuid(), State = next, MessageId = messageId,
            SentCopySaved = null, ModifiedAt = DateTimeOffset.Now, AutomaticallySaved = next == OutgoingState.Editable && draft.AutomaticallySaved };
        if (index < 0) state.Drafts.Add(updated);
        else state.Drafts[index] = updated;
        return updated;
    }

    private T Access<T>(bool write, Func<StoreState, T> action)
    {
        DesktopProfile.EnsurePrivateDirectory(_directory);
        var path = Path.Combine(_directory, "compose.dat");
        var lockPath = Path.Combine(_directory, "compose.lock");
        DesktopProfile.RefuseLink(lockPath);
        using var gate = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        DesktopProfile.RefuseLink(path);
        var state = Read(path);
        var result = action(state);
        if (write) Write(path, state);
        return result;
    }

    private StoreState Read(string path)
    {
        if (!File.Exists(path)) return new StoreState();
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxStoreBytes) throw new InvalidDataException("Die geschützte Entwurfsablage ist ungültig.");
        var encrypted = new byte[(int)file.Length];
        file.ReadExactly(encrypted);
        return Decode(encrypted, _protector);
    }

    internal static StoreState Decode(byte[]? encrypted, ILocalDataProtector protector)
    {
        if (encrypted is null) return new StoreState();
        if (encrypted.Length is <= 0 or > MaxStoreBytes) throw new InvalidDataException("Die Entwurfsablage ist ungültig.");
        var plain = protector.Unprotect(encrypted);
        try { return JsonSerializer.Deserialize<StoreState>(plain) ?? throw new InvalidDataException("Die Entwurfsablage konnte nicht gelesen werden."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static byte[] Encode(StoreState state, ILocalDataProtector protector)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(state);
        byte[] encrypted;
        try { encrypted = protector.Protect(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (encrypted.Length > MaxStoreBytes) throw new InvalidOperationException("Die lokale Entwurfsablage überschreitet ihre Größenbegrenzung.");
        return encrypted;
    }

    private void Write(string path, StoreState state)
    {
        var encrypted = Encode(state, _protector);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            DesktopProfile.RefuseLink(path);
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal sealed class StoreState
    {
        public List<OutgoingDraft> Drafts { get; init; } = [];
        public Dictionary<string, string> Signatures { get; init; } = [];
        public Dictionary<string, string[]> Recipients { get; init; } = [];
        public HashSet<Guid> RemovedIds { get; init; } = [];
        public ComposePreferences Editor { get; set; } = new();
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public MailSignatureCatalog? Catalog { get; set; }
    }
}
