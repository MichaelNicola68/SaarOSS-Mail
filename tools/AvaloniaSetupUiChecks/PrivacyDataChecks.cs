// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class PrivacyDataChecks
{
    internal static async Task<int> RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var area = Directory.CreateTempSubdirectory("saaross-profiltest-");
        var backup = Path.Combine(area.FullName, "Profil.saarbak");
        var previous = Path.Combine(area.FullName, "Vorsicherung.saarbak");
        var secret = "Nur-synthetisches-Profilkennwort"u8.ToArray();
        using var source = DesktopProfile.Open(Guid.NewGuid());
        var targetId = Guid.NewGuid();
        var account = new AccountConfig { DisplayName = "Synthetisches Konto", Email = "profil@example.invalid",
            ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid",
            ImapPort = 993, SmtpPort = 587, ImapSecurity = MailEncryption.Tls, SmtpSecurity = MailEncryption.StartTls };
        var sourceStore = new DesktopAccountStore(source);
        await sourceStore.SaveAccounts([account]);
        sourceStore.SavePreferences(new(Favorites: [new(account.Id, "INBOX")], ExpandedAccounts: [account.Id]));
        source.SaveLayout(new() { NavigationWidth = 370, Appearance = new() { Mode = AppearanceMode.Dark } });
        var compose = new OutgoingDraftStore(source);
        var quote = ComposeQuote.Capture("Synthetisches Zitat", new("Synthetischer Originaltext", true), "", false, 0);
        var draft = compose.Save(new() { AccountId = account.Id, Subject = "Synthetischer Betreff", Body = "Nur zu Prüfzwecken", Quote = quote });
        var signature = new MailSignature(Guid.NewGuid(), "Synthetische Signatur", account.Id, "Signaturtext");
        compose.SaveManagedSignature(signature, false);
        compose.SaveSignatureDefaults(account.Id, new(signature.Id, signature.Id, signature.Id));
        var contacts = new ProtectedContactStore(Path.Combine(source.Data, "adressbuch"), ComposeProtection.ForContacts(source));
        var firstContact = new MailContact { DisplayName = "Synthetischer Kontakt", Emails = ["kontakt@example.invalid"] };
        contacts.Save(new() { Contacts = [firstContact] });

        try
        {
            var snapshot = new DesktopProfileBackup(source).Capture(DesktopProfileBackup.Supported);
            var hash = ProfileBackupFile.SaveNew(backup, snapshot, secret);
            var protectedBytes = await File.ReadAllBytesAsync(backup);
            Require(hash == Convert.ToHexString(SHA256.HashData(protectedBytes)) &&
                !Encoding.UTF8.GetString(protectedBytes).Contains(account.Email), "Profilsicherung ist nicht korrekt geschützt.");
            var decoded = ProfileBackupFile.Read(backup, secret);
            Require(decoded.Drafts?.Entries.Single().Quote?.OriginalText == quote.OriginalText &&
                decoded.Contacts?.Contacts.Single().Id == firstContact.Id, "Sicherungsdatei enthält das Zitat oder den Kontakt nicht.");
            Console.WriteLine("BESTANDEN · Verschlüsselte Profilsicherung erhält Entwurf, Zitat und Kontakte und stimmt mit SHA-256 überein.");

            var damaged = protectedBytes.ToArray();
            damaged[^1] ^= 0x80;
            var invalid = Path.Combine(area.FullName, "Beschaedigt.saarbak");
            await File.WriteAllBytesAsync(invalid, damaged);
            try { ProfileBackupFile.Read(invalid, secret); throw new InvalidOperationException("Manipulation wurde nicht abgewiesen."); }
            catch (CryptographicException) { }
            Console.WriteLine("BESTANDEN · Manipulierte Sicherungsdatei abgewiesen.");

            var local = account.Copy();
            local.Id = Guid.NewGuid().ToString("N");
            local.CredentialRevision = Guid.NewGuid().ToString("N");
            using (var target = DesktopProfile.Open(targetId))
            {
                var existing = new DesktopAccountStore(target);
                await existing.SaveAccounts([local]);
                var restore = new DesktopProfileBackup(target);
                var plan = restore.Prepare(decoded, DesktopProfileBackup.Supported);
                Require(plan.Summary.Any(item => item.Contains("Vorhandenes Konto")) && plan.Changes.All(item => item.File != ProfileFile.Accounts),
                    "Konfliktvorschau schützt die vorhandene Kontokennung nicht.");
                restore.Queue(plan, previous, secret);
                Require(restore.Pending && target.LoadLayout().NavigationWidth != 370 &&
                    ProfileBackupFile.Read(previous, secret).Accounts?.Single().Id == local.Id, "Vorsicherung oder Startschranke fehlt.");
            }
            using (var target = DesktopProfile.Open(targetId))
            {
                var restore = new DesktopProfileBackup(target);
                var existing = new DesktopAccountStore(target);
                Require(restore.ApplyPending() == RestoreResult.Applied && !restore.Pending &&
                    existing.LoadAccounts().Single().CredentialRevision == local.CredentialRevision &&
                    existing.LoadPreferences().Favorites?.Single().AccountId == local.Id && target.LoadLayout().NavigationWidth == 370,
                    "Kontozuordnung, Favoriten oder Fensterlayout gingen verloren.");
                var restored = new OutgoingDraftStore(target);
                Require(restored.List().Single(item => item.Id == draft.Id) is { } result && result.AccountId == local.Id &&
                    result.Quote?.OriginalText == quote.OriginalText &&
                    restored.SignatureCatalog().Resolve(local.Id, CompositionKind.Reply, null)?.Id == signature.Id,
                    "Entwurf, Zitat oder Signaturzuordnung fehlen nach der Wiederherstellung.");
                Console.WriteLine("BESTANDEN · Konfliktvorschau, Vorsicherung und Anwendung nach Neustart erhalten Zugangsdatenverweis, Favoriten, Layout und Signaturzuordnung.");

                var path = Path.Combine(target.Data, Guid.NewGuid().ToString("N") + ".tmp");
                var keep = Path.Combine(target.Data, "unbekannt.tmp");
                await File.WriteAllTextAsync(path, "Synthetische temporäre Datei");
                await File.WriteAllTextAsync(keep, "Andere synthetische Datei");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20));
                File.SetLastWriteTimeUtc(keep, DateTime.UtcNow.AddDays(-20));
                var list = DesktopPrivacy.TemporaryFiles(target);
                Require(list.Length == 1 && DesktopPrivacy.Quarantine(target, list) == 1 &&
                    !File.Exists(path) && File.Exists(keep) && Directory.GetFiles(Path.Combine(target.Backups, "temporaere-dateien")).Length == 1,
                    "Temporäre Dateien wurden nicht kontrolliert behandelt.");
                target.RecordCrash("synthetisch", new IOException("geheim@example.invalid"));
                Require(DesktopPrivacy.Diagnostics(target).Contains("IOException") &&
                    !DesktopPrivacy.Diagnostics(target).Contains("geheim@example.invalid") &&
                    DesktopPrivacy.Inspect(target).Any(item => item.Title == "Kennwörter und OAuth-Zugänge" && item.Bytes is null),
                    "Die Übersicht oder der Diagnosebericht enthält unerwartete Angaben.");
                Console.WriteLine("BESTANDEN · Temporäre Dateien selektiv verschoben und Diagnose ohne Nachrichten oder Zugangsdaten.");

                var stale = restore.Prepare(decoded, BackupAreas.Layout);
                restore.Queue(stale, Path.Combine(area.FullName, "Vorsicherung-Konflikt.saarbak"), secret);
                target.SaveLayout(new() { NavigationWidth = 380 });
                Require(restore.ApplyPending() == RestoreResult.ProfileChanged && target.LoadLayout().NavigationWidth == 380,
                    "Eine veraltete Vorschau konnte neuere Einstellungen überschreiben.");
                Console.WriteLine("BESTANDEN · Veraltete Wiederherstellung überschreibt keine neueren Einstellungen.");
            }
            return 0;
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
