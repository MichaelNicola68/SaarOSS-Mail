// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

[Flags]
public enum BackupAreas { None = 0, Accounts = 1, Settings = 2, Layout = 4, Favorites = 8, Drafts = 16, Signatures = 32, Contacts = 64, Rules = 128, All = 255 }

public sealed record ProfileBackup(
    DateTimeOffset Created,
    AccountConfig[]? Accounts = null,
    MailPreferences? Settings = null,
    UiLayoutSettings? Layout = null,
    string[]? ExpandedAccounts = null,
    FavoriteFolderReference[]? Favorites = null,
    PortableDrafts? Drafts = null,
    Dictionary<string, string>? Signatures = null)
{
    public Dictionary<string, string>? AccountBindings { get; init; }
    public ComposePreferences? EditorPreferences { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MailSignatureCatalog? SignatureCatalog { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AddressBookDocument? Contacts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RuleDefinitions? Rules { get; init; }
    [JsonIgnore]
    public BackupAreas Areas =>
        (Accounts is null ? 0 : BackupAreas.Accounts) | (Settings is null ? 0 : BackupAreas.Settings) |
        (Layout is null ? 0 : BackupAreas.Layout) | (Favorites is null ? 0 : BackupAreas.Favorites) |
        (Drafts is null ? 0 : BackupAreas.Drafts) | (Signatures is null && SignatureCatalog is null ? 0 : BackupAreas.Signatures) |
        (Contacts is null ? 0 : BackupAreas.Contacts) | (Rules is null ? 0 : BackupAreas.Rules);
}

public sealed record PortableDrafts(OutgoingDraft[] Entries, Guid[] RemovedIds,
    Dictionary<string, string[]> Recipients, ComposePreferences Editor);

/// <summary>Version 1: fester Header, PBKDF2-SHA256, AES-256-GCM und typisierte Daten ohne Archivpfade.</summary>
public static class ProfileBackupFile
{
    private static ReadOnlySpan<byte> Magic => "SAARBAK1"u8;
    private const int SaltOffset = 8, NonceOffset = 24, LengthOffset = 36, HeaderSize = 40, TagSize = 16;
    private const int MaxPayload = 40 * 1024 * 1024;
    private const int Iterations = 600_000;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 24, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static string SaveNew(string path, ProfileBackup data, byte[] password, CancellationToken cancel = default)
    {
        if (password.Length is < 12 or > 1024) throw new ArgumentException("Das Sicherungskennwort muss mindestens zwölf Zeichen umfassen.");
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("Eine Sicherung mit diesem Namen ist bereits vorhanden.");
        Validate(data);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        var partial = path + "." + Guid.NewGuid().ToString("N") + ".unvollstaendig";
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (plaintext.Length > MaxPayload) throw new InvalidDataException("Die Sicherung überschreitet die Größenbegrenzung.");
            var header = new byte[HeaderSize];
            Magic.CopyTo(header);
            RandomNumberGenerator.Fill(header.AsSpan(SaltOffset, 28));
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(LengthOffset), plaintext.Length);
            var cipher = new byte[plaintext.Length];
            var tag = new byte[TagSize];
            using (var aes = CreateCipher(password, header))
                aes.Encrypt(header.AsSpan(NonceOffset, 12), plaintext, cipher, tag, header);
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(header);
                file.Write(cipher);
                file.Write(tag);
                file.Flush(flushToDisk: true);
            }
            cancel.ThrowIfCancellationRequested();
            var verified = Read(partial, password);
            if (verified.Areas != data.Areas) throw new InvalidDataException("Die Kontrollprüfung der Sicherung ist fehlgeschlagen.");
            string hash;
            using (var file = File.OpenRead(partial)) hash = Convert.ToHexString(SHA256.HashData(file));
            cancel.ThrowIfCancellationRequested();
            File.Move(partial, path, overwrite: false);
            return hash;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public static ProfileBackup Read(string path, byte[] password)
    {
        if (password.Length is 0 or > 1024) throw new ArgumentException("Das Sicherungskennwort ist ungültig.");
        using var file = File.OpenRead(path);
        if (file.Length < HeaderSize + TagSize || file.Length > MaxPayload + HeaderSize + TagSize)
            throw new InvalidDataException("Die Dateigröße passt nicht zum Sicherungsformat.");
        var header = new byte[HeaderSize];
        file.ReadExactly(header);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(LengthOffset));
        if (!header.AsSpan(0, 8).SequenceEqual(Magic) || length <= 0 || file.Length != (long)HeaderSize + TagSize + length)
            throw new InvalidDataException("Unbekanntes oder unvollständiges SaarOSS-Sicherungsformat.");
        var cipher = new byte[length];
        var tag = new byte[TagSize];
        file.ReadExactly(cipher);
        file.ReadExactly(tag);
        var plaintext = new byte[length];
        try
        {
            using (var aes = CreateCipher(password, header))
                aes.Decrypt(header.AsSpan(NonceOffset, 12), cipher, tag, plaintext, header);
            var data = JsonSerializer.Deserialize<ProfileBackup>(plaintext, Json) ?? throw new InvalidDataException("Leere Sicherungsdaten.");
            Validate(data);
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static AesGcm CreateCipher(byte[] password, byte[] header)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, header.AsSpan(SaltOffset, 16), Iterations, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, TagSize); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Validate(ProfileBackup data)
    {
        if (data.Rules is { } rules) MailRuleFormat.Validate(rules);
        static bool SafeId(string? id) => id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        static bool OptionalId(string? id) => id is "" || SafeId(id);
        static bool Text(string? value, int max) => value is not null && value.Length <= max && !value.Contains('\0');
        static bool Host(string? value) => value is "" || value is { Length: <= 253 } && Uri.CheckHostName(value) != UriHostNameType.Unknown;
        static bool Email(string? value) => Text(value, 320) && System.Net.Mail.MailAddress.TryCreate(value, out var address) && address.Address == value;
        var invalid = data.Areas == BackupAreas.None || data.Accounts is { Length: > AccountManagement.Limit } ||
            data.Accounts?.Any(a => a is null || !SafeId(a.Id) || !Email(a.Email) || !Text(a.DisplayName, 512) ||
                !Text(a.Provider, 128) || !Host(a.ImapHost) || !Host(a.SmtpHost) ||
                a.ImapPort is < 1 or > 65535 || a.SmtpPort is < 1 or > 65535 ||
                !Enum.IsDefined(a.ImapSecurity) || !Enum.IsDefined(a.SmtpSecurity) || !Enum.IsDefined(a.Authentication) ||
                !Text(a.ImapLogin, 254) || !Text(a.SmtpLogin, 254) || !Text(a.OAuthClientId, 36) ||
                !AccountManagement.RefreshChoices.Contains(a.RefreshMinutes) || !AccountManagement.Colors.ContainsKey(a.Color ?? "")) == true ||
            data.ExpandedAccounts is { Length: > AccountManagement.Limit } || data.ExpandedAccounts?.Any(id => !SafeId(id)) == true ||
            data.Favorites is { Length: > 500 } || data.Favorites?.Any(f => f is null || !SafeId(f.AccountId) || !Text(f.FolderPath, 512)) == true ||
            data.Settings is { } settings && (settings.AutoRefreshMinutes is not (0 or 1 or 5 or 10 or 15 or 30 or 60) ||
                settings.IdleLockMinutes is not (0 or 1 or 5 or 10 or 15 or 30) || settings.FavoriteFolders is not { Length: 0 } ||
                settings.SmartFolders is null or { Length: > SmartFolderDefinition.Limit } ||
                settings.SmartFolders.Any(item => item is null || !item.IsValid() ||
                    item.Criteria.AccountIds?.Any(id => !SafeId(id)) == true) ||
                settings.SmartFolders.Select(item => item.Id).Distinct().Count() != settings.SmartFolders.Length) ||
            data.Signatures is { Count: > 150 } || data.Signatures?.Any(p => !SafeId(p.Key) || !Text(p.Value, 4000)) == true ||
            data.AccountBindings is { Count: > 150 } || data.AccountBindings?.Any(p => !SafeId(p.Key) || !Text(p.Value, 320)) == true;
        if (data.Drafts is { } drafts)
        {
            invalid |= drafts.Entries is null or { Length: > 150 } || drafts.RemovedIds is null or { Length: > 20_000 } ||
                drafts.Recipients is null or { Count: > 150 } || drafts.Editor is null ||
                drafts.Entries?.Any(d => d is null || d.Id == Guid.Empty || !Enum.IsDefined(d.State) ||
                    !OptionalId(d.AccountId) || !OptionalId(d.ExpectedAccountId) || d.PrivateContactScopes is { Count: > 50 } ||
                    d.PrivateContactScopes?.Any(pair => AddressBookRules.CanonicalEmail(pair.Key) is null || !OptionalId(pair.Value)) == true || d.Attachments is not { Length: 0 } ||
                    d.AttachmentsToReselect is < 0 or > 10 || !Text(d.Subject, 512) || !Text(d.Body, 256 * 1024) ||
                    !Text(d.To, 8192) || !Text(d.Cc, 8192) || !Text(d.Bcc, 8192) || !Text(d.MessageId, 512)) == true ||
                drafts.Recipients?.Any(p => !SafeId(p.Key) || p.Value is null or { Length: > 400 } ||
                    p.Value.Any(address => !Text(address, 320))) == true;
        }
        if (data.SignatureCatalog is {} catalog)
        {
            if (catalog.Entries is null or { Length: > 150 } || catalog.Defaults is null or { Count: > 150 } ||
                catalog.Entries.Any(item => item is null || item.AccountId is not null && !SafeId(item.AccountId)) ||
                catalog.Entries.Select(item => item.Id).Distinct().Count() != catalog.Entries.Length ||
                catalog.Defaults.Any(item => !SafeId(item.Key) || item.Value is null))
                throw new InvalidDataException("Die Sicherung enthält eine ungültige Signaturverwaltung.");
            foreach (var item in catalog.Entries) _ = MailSignatureFiles.Validate(item);
        }
        if (data.Contacts is { } contacts) AddressBookRules.Validate(contacts);
        if (invalid) throw new InvalidDataException("Die Sicherung enthält unzulässige Daten, Pfade oder Mengen.");
        if (data.Drafts is {} portable)
            foreach (var draft in portable.Entries)
            {
                if (!Enum.IsDefined(draft.Kind)) throw new InvalidDataException("Der Entwurf hat eine ungültige Nachrichtenart.");
                if (draft.Document is {} document) _ = SafeMailHtml.Validate(document);
                if (draft.Signature?.Edited is {} signature) _ = MailSignatureFiles.Validate(signature);
            }
    }
}
