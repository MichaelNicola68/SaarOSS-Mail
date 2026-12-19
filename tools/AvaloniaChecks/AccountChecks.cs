// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class AccountChecks
{
    internal static async Task<int> RunAsync()
    {
        using var profile = DesktopProfile.Open(Guid.NewGuid());
        var metadata = new DesktopAccountStore(profile);
        var credentials = DesktopSecrets.Passwords(profile);
        var tokens = DesktopSecrets.Tokens(profile);
        var changed = new AccountChanges(credentials, tokens, journal: metadata);
        var original = Account();
        AccountConfig[] current = [];
        var syntheticPassword = "SaarOSS-synthetisches-Kennwort-0302";
        var tokenKey = Guid.NewGuid().ToString("N");
        AccountConfig? pending = null;
        try
        {
            Check("Neues Profil öffnet manuell offline und enthält keine Konten", metadata.LoadPreferences().Offline && metadata.LoadAccounts().Length == 0);
            Check("Microsoft-Katalog verlangt OAuth, WEB.DE und GMX haben unveränderte App-Kennwort- und TLS-Vorgaben",
                MailProviderCatalog.Detect("pruefpostfach@outlook.com")?.Authentication == AccountAuthentication.OAuth &&
                MailProviderCatalog.Detect("pruefpostfach@web.de") is { Imap: "imap.web.de", SmtpPort: 587, Authentication: AccountAuthentication.AppPassword } &&
                MailProviderCatalog.Detect("pruefpostfach@gmx.de") is { Imap: "imap.gmx.net", SmtpPort: 587, Authentication: AccountAuthentication.AppPassword });

            current = await changed.SaveAsync([], original, new(syntheticPassword), metadata.SaveAccounts);
            var saved = current.Single();
            var key = AccountChanges.CredentialKey(saved);
            Check("Windows speichert ausschließlich im getrennten Credential-Manager-Eintrag",
                profile.CredentialNamespace.StartsWith("SaarOSS.Mail.Avalonia/Pruefung/", StringComparison.Ordinal) &&
                credentials.Read(key) == syntheticPassword && metadata.LoadAccounts().Single().CredentialRevision == saved.CredentialRevision);
            Check("Kennwort ist in keiner Konten- oder Journal-Datei vorhanden",
                Directory.EnumerateFiles(profile.Data).All(file => !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains(syntheticPassword, StringComparison.Ordinal)));

            var edit = saved.Copy();
            edit.ImapHost = "imap-neu.example.invalid";
            Check("Endpunktänderung ohne bestätigten Zugang bleibt gesperrt",
                await ThrowsAsync<InvalidOperationException>(() => changed.SaveAsync(current, edit, null, metadata.SaveAccounts)));
            Check("Fehlgeschlagene atomare Speicherung erhält vorheriges Konto und Kennwort",
                await ThrowsAsync<IOException>(() => changed.SaveAsync(current, edit, new("Neue-synthetische-Angabe"),
                    _ => throw new IOException("Synthetischer Dateifehler."))) &&
                metadata.LoadAccounts().Single().ImapHost == saved.ImapHost && credentials.Read(key) == syntheticPassword && metadata.Read() is null);

            pending = edit.Copy();
            pending.CredentialRevision = Guid.NewGuid().ToString("N");
            metadata.Stage(new(AccountCredentialReference.Of(pending), AccountCredentialReference.Of(saved)));
            var pendingKey = AccountChanges.CredentialKey(pending);
            credentials.Save(pendingKey, pending.Email, "Synthetischer-neuer-Eintrag");
            await changed.RecoverAsync(() => Task.FromResult<IReadOnlyList<AccountConfig>>(metadata.LoadAccounts()));
            Check("Abbruch vor dem Profiltausch räumt nur die neue Revision auf",
                Throws<AccountCredentialMissingException>(() => credentials.Read(pendingKey)) && credentials.Read(key) == syntheticPassword);
            metadata.Stage(new(AccountCredentialReference.Of(pending), AccountCredentialReference.Of(saved)));
            credentials.Save(pendingKey, pending.Email, "Synthetischer-neuer-Eintrag");
            await metadata.SaveAccounts([pending]);
            current = [pending];
            await changed.RecoverAsync(() => Task.FromResult<IReadOnlyList<AccountConfig>>(metadata.LoadAccounts()));
            Check("Abbruch nach dem Profiltausch erhält die bestätigte neue Revision",
                Throws<AccountCredentialMissingException>(() => credentials.Read(key)) &&
                credentials.Read(pendingKey) == "Synthetischer-neuer-Eintrag" && metadata.Read() is null);

            var paused = pending.Copy();
            paused.Paused = true;
            paused.Color = "#1769AA";
            paused.RefreshMinutes = 5;
            paused.DisplayName = "Geänderter synthetischer Anzeigename";
            current = await changed.SaveAsync(current, paused, null, metadata.SaveAccounts);
            Check("Pause, Name, Farbe und Abrufintervall bleiben nach erneutem Lesen gespeichert",
                metadata.LoadAccounts().Single() is { Paused: true, Color: "#1769AA", RefreshMinutes: 5, DisplayName: "Geänderter synthetischer Anzeigename" } &&
                !AccountManagement.Due(paused, 1, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));
            var favorites = new OfflineFolderScope(paused.Id, "INBOX");
            metadata.SavePreferences(new(false, [favorites], [paused.Id], LastSuccessfulFetches: new() { [paused.Id] = DateTimeOffset.UtcNow }));
            Check("Favorit und letzter Abruf bleiben im getrennten Profil", metadata.LoadPreferences() is { Offline: false, Favorites: [var folder] }
                && folder == favorites && metadata.LoadPreferences().LastSuccessfulFetches?.ContainsKey(paused.Id) == true);

            var token = new OAuthMailToken("Synthetisches-Access-Token", "Synthetisches-Refresh-Token", DateTimeOffset.UtcNow.AddHours(1));
            tokens.Save(tokenKey, token);
            Check("DPAPI-Tokenablage erhält beide Test-Token ohne Klartextdatei",
                tokens.Read(tokenKey) == token && Directory.EnumerateFiles(Path.Combine(profile.Data, "oauth"))
                    .All(file => !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("Synthetisches-", StringComparison.Ordinal)));
            Check("Linux-Adapter meldet Fehlen der Zielplattform ausdrücklich",
                Throws<SecretServiceException>(() => new SecretServiceCredentialStore("only-test").CheckAvailability()));
            current = await changed.RemoveAsync(current, paused.Id, metadata.SaveAccounts);
            Check("Entfernen betrifft nur die gewählte Kontometadaten- und Zugangsdatenrevision",
                current.Length == 0 && metadata.LoadAccounts().Length == 0 && Throws<AccountCredentialMissingException>(() => credentials.Read(pendingKey)) && tokens.Read(tokenKey) == token);
            return 0;
        }
        finally
        {
            tokens.Delete(tokenKey);
            foreach (var account in current.Concat(pending is null ? [] : [pending]).DistinctBy(AccountChanges.CredentialKey))
                credentials.Delete(AccountChanges.CredentialKey(account));
        }
    }

    internal static AccountConfig Account() => new()
    {
        DisplayName = "Synthetisches Postfach", Email = "pruefung@example.invalid", ImapHost = "imap.example.invalid",
        SmtpHost = "smtp.example.invalid", RefreshMinutes = 0
    };

    internal static void Check(string title, bool value)
    {
        Console.WriteLine($"{(value ? "BESTANDEN" : "FEHLER")} · {title}");
        if (!value) throw new InvalidOperationException(title);
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }
}
