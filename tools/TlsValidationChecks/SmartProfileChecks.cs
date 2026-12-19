// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class SmartProfileChecks
{
    internal static async Task<int> RunAsync()
    {
        const string variable = "SAAROSS_MAIL_DATA_ROOT";
        var previous = Environment.GetEnvironmentVariable(variable);
        var root = Path.Combine(previous ?? Path.GetTempPath(), "smart-profil-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(variable, root);
        try
        {
            var failed = 0;
            var account = new AccountConfig { Id = "smart-lokal", DisplayName = "Isoliertes Konto", Email = "lokal@example.invalid",
                ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid", CredentialRevision = Guid.NewGuid().ToString("N") };
            var local = new SmartFolderDefinition(Guid.NewGuid(), "Lokaler Filter", new() { AccountIds = [account.Id], Sender = "lokal" });
            await new AccountStore().SaveAsync([account]);
            await new MailPreferencesStore().SaveAsync(new() { SmartFolders = [local] });
            var profile = Path.Combine(root, "SaarOSS Mail");
            var service = new ProfileBackupService(profile);
            var original = service.Capture(BackupAreas.Settings | BackupAreas.Accounts);
            var password = Encoding.UTF8.GetBytes("Synthetisches Testkennwort 2026");
            var path = Path.Combine(root, "smart-sicherung.smbak");
            ProfileBackupFile.SaveNew(path, original, password);
            var restored = ProfileBackupFile.Read(path, password);
            Check("Verschlüsselte Profilsicherung erhält Smart-Ordner, Konto-Filter und Herkunftsbindung",
                restored.Settings?.SmartFolders is [{ } definition] && definition.Id == local.Id &&
                definition.Criteria.AccountIds!.SequenceEqual([account.Id]) && restored.AccountBindings?[account.Id] == account.Email &&
                File.ReadAllBytes(path).AsSpan().IndexOf(Encoding.UTF8.GetBytes("Lokaler Filter")) < 0);
            var source = new AccountConfig { Id = "smart-import", DisplayName = "Importiertes Postfach", Email = "import@example.invalid",
                ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid" };
            var imported = new SmartFolderDefinition(Guid.NewGuid(), "Importierter Filter", new() { AccountIds = [source.Id] });
            var unknown = new SmartFolderDefinition(Guid.NewGuid(), "Unbekannt", new() { AccountIds = ["unbekannt"] });
            var backup = new ProfileBackup(DateTimeOffset.UtcNow, Accounts: [source],
                Settings: new() { SmartFolders = [imported, unknown] }) { AccountBindings = new() { [source.Id] = source.Email } };
            var plan = service.Plan(backup, BackupAreas.Accounts | BackupAreas.Settings);
            var plannedAccounts = JsonSerializer.Deserialize<AccountConfig[]>(plan.Changes.Single(change => change.File == ProfileFile.Accounts).After)!;
            var plannedSettings = JsonSerializer.Deserialize<MailPreferences>(plan.Changes.Single(change => change.File == ProfileFile.Preferences).After)!;
            var importedAccount = plannedAccounts.Single(item => item.Email == source.Email);
            Check("Kontenimport erhält die internen geschützten Zugangsdatenverweise bereits vorhandener Konten",
                plannedAccounts.Single(item => item.Id == account.Id).CredentialRevision == account.CredentialRevision &&
                importedAccount.CredentialRevision.Length == 0 && importedAccount.Paused);
            Check("Wiederherstellung ordnet importierte Filter zu und weitet unbekannte Konten nicht auf alle aus",
                plannedSettings.SmartFolders.Single(item => item.Id == imported.Id).Criteria.AccountIds!.SequenceEqual([importedAccount.Id]) &&
                plannedSettings.SmartFolders.Single(item => item.Id == unknown.Id).Criteria.AccountIds is { Length: 0 } &&
                plannedSettings.SmartFolders.Any(item => item.Id == local.Id));
            var safety = Path.Combine(root, "smart-vor-restore.smbak");
            _ = service.Queue(plan, safety, password);
            var applied = service.ApplyPendingRestore();
            var active = await new MailPreferencesStore().LoadAsync();
            Check("Wiederhergestellte Smart-Ordner bleiben nach erneutem Laden im Testprofil vorhanden",
                applied == RestoreResult.Applied && active.SmartFolders.Length == 3 && active.SmartFolders.Any(item => item.Id == imported.Id));
            return failed;

            void Check(string title, bool result)
            {
                if (!result) failed++;
                Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
            }
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }
}

