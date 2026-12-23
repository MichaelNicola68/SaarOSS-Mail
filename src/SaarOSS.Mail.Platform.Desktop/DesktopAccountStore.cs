// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Platform;

public sealed record DesktopMailPreferences(bool Offline = true, OfflineFolderScope[]? Favorites = null,
    string[]? ExpandedAccounts = null, bool FavoritesExpanded = true, bool SmartExpanded = true, bool AccountsExpanded = true,
    Dictionary<string, DateTimeOffset>? LastSuccessfulFetches = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int IdleLockMinutes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RefreshMinutes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FetchAtStartup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarkReadAfterDisplay { get; init; }
    public bool MarkReadOnSwitch { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OfflineLimits? OfflineStorage { get; init; }
}

public sealed class DesktopAccountStore(DesktopProfile profile) : IAccountCredentialJournal
{
    public AccountConfig[] LoadAccounts()
    {
        var accounts = Read<AccountConfig[]>("konten.json", 512 * 1024) ?? [];
        if (accounts.Length > AccountManagement.Limit || accounts.Any(account =>
            account is null || !Guid.TryParseExact(account.Id, "N", out _) ||
            !Guid.TryParseExact(account.CredentialRevision, "N", out _)) ||
            accounts.Select(account => account.Id).Distinct(StringComparer.Ordinal).Count() != accounts.Length)
            throw new InvalidDataException("Im getrennten Avalonia-Profil stehen ungültige Konto- oder Zugangskennungen.");
        foreach (var account in accounts)
        {
            AccountManagement.Validate(account);
            if (AccountManagement.Duplicate(account, accounts))
                throw new InvalidDataException("Im Avalonia-Profil ist eine Postfachadresse mehrfach hinterlegt.");
        }
        return accounts;
    }

    public Task SaveAccounts(AccountConfig[] accounts)
    {
        Write("konten.json", accounts);
        return Task.CompletedTask;
    }

    public DesktopMailPreferences LoadPreferences() => Read<DesktopMailPreferences>("mailansicht.json", 256 * 1024) ?? new();
    public void SavePreferences(DesktopMailPreferences preferences) => Write("mailansicht.json", preferences);

    public FolderNavigationSettings LoadFolderNavigation(string accountId)
    {
        var settings = Read<FolderNavigationSettings>(FolderNavigationName(accountId), 8 * 1024 * 1024) ?? new();
        ValidateFolderNavigation(settings);
        return settings;
    }

    public void SaveFolderNavigation(string accountId, FolderNavigationSettings settings)
    {
        ValidateFolderNavigation(settings);
        Write(FolderNavigationName(accountId), settings);
    }

    private static string FolderNavigationName(string accountId) => Guid.TryParseExact(accountId, "N", out var id)
        ? $"ordnerfolge-{id:N}.json" : throw new InvalidDataException("Die Kontokennung für die Ordneransicht ist ungültig.");

    private static void ValidateFolderNavigation(FolderNavigationSettings settings)
    {
        static bool Valid(string? path) => path is { Length: > 0 and <= 1024 } && !path.Contains('\0');
        if (settings.PersonalOrder is { } order &&
            (order.Length > FolderNavigation.Limit || order.Any(path => !Valid(path)) ||
             order.Distinct(StringComparer.Ordinal).Count() != order.Length) ||
            settings.OutboxPath is { } outbox && !Valid(outbox))
            throw new InvalidDataException("Die gespeicherte Ordneransicht enthält ungültige Einträge.");
    }

    public IDisposable Acquire() => new FileStream(CheckedPath("wechsel.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public AccountCredentialChange? Read()
    {
        var change = Read<AccountCredentialChange>("zugangswechsel.json", 4096);
        if (change is not null && !Valid(change)) throw new InvalidDataException("Der Zugangsdatenwechsel enthält ungültige Kennungen.");
        return change;
    }

    public void Stage(AccountCredentialChange change)
    {
        if (!Valid(change)) throw new InvalidDataException("Der Zugangsdatenwechsel enthält ungültige Kennungen.");
        if (File.Exists(CheckedPath("zugangswechsel.json"))) throw new InvalidOperationException("Eine vorherige Änderung der Zugangsdaten muss zuerst überprüft werden.");
        Write("zugangswechsel.json", change);
    }

    public void Complete() => File.Delete(CheckedPath("zugangswechsel.json"));

    private static bool Valid(AccountCredentialChange change) => change.New is { } next && ValidReference(next) &&
        (change.Previous is not { } previous || ValidReference(previous) && previous.AccountId == next.AccountId && previous.Revision != next.Revision);

    private static bool ValidReference(AccountCredentialReference reference) =>
        Guid.TryParseExact(reference.AccountId, "N", out _) && Guid.TryParseExact(reference.Revision, "N", out _) &&
        Enum.IsDefined(reference.Authentication);

    private string CheckedPath(string name)
    {
        DesktopProfile.EnsurePrivateDirectory(profile.Data);
        var path = Path.Combine(profile.Data, name);
        DesktopProfile.RefuseLink(path);
        return path;
    }

    private T? Read<T>(string name, int maximum)
    {
        var path = CheckedPath(name);
        if (!File.Exists(path)) return default;
        using var input = File.OpenRead(path);
        if (input.Length > maximum) throw new InvalidDataException("Die Avalonia-Profildatei ist größer als zulässig.");
        return JsonSerializer.Deserialize<T>(input) ?? throw new InvalidDataException("Die Avalonia-Profildatei ist nicht lesbar.");
    }

    private void Write<T>(string name, T value)
    {
        var path = CheckedPath(name);
        var temporary = Path.Combine(profile.Data, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, value);
                output.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}

public static class DesktopSecrets
{
    public static ICredentialStore Passwords(DesktopProfile profile) => Store(profile, "Kennwoerter");
    public static IOAuthTokenStore Tokens(DesktopProfile profile) => OperatingSystem.IsWindows()
        ? new ProtectedOAuthTokenStore(new WindowsDraftProtection(), Path.Combine(profile.Data, "oauth"), DesktopProfile.EnsurePrivateDirectory, DesktopProfile.RefuseLink)
        : new WalletTokens(Store(profile, "OAuth"));

    private static ICredentialStore Store(DesktopProfile profile, string suffix) => OperatingSystem.IsWindows()
        ? new WindowsCredentialStore(profile.CredentialNamespace + "/" + suffix)
        : new SecretServiceCredentialStore(profile.CredentialNamespace + "/" + suffix);

    public static void CheckAvailability(ICredentialStore store)
    {
        if (store is SecretServiceCredentialStore linux) linux.CheckAvailability();
    }

    private sealed class WalletTokens(ICredentialStore store) : IOAuthTokenStore
    {
        public OAuthMailToken? Read(string key)
        {
            try { return JsonSerializer.Deserialize<OAuthMailToken>(store.Read(key)); }
            catch (AccountCredentialMissingException) { return null; }
            catch (JsonException) { throw new OAuthMailException("Der geschützte OAuth-Eintrag ist unlesbar.", true); }
        }
        public void Save(string key, OAuthMailToken token) => store.Save(key, "", JsonSerializer.Serialize(token));
        public void Delete(string key) => store.Delete(key);
    }
}
