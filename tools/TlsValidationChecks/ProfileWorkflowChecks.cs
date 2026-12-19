// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class ProfileWorkflowChecks
{
    public static int Run()
    {
        var root = Directory.CreateTempSubdirectory("saaross-profil-");
        var failed = 0;
        void Check(string title, bool passed)
        {
            if (!passed) failed++;
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: {title}");
        }
        try
        {
            string sourceRoot = Path.Combine(root.FullName, "Quelle");
            string targetRoot = Path.Combine(root.FullName, "Ziel");
            string source = Directory.CreateDirectory(Path.Combine(sourceRoot, "SaarOSS Mail")).FullName;
            string target = Directory.CreateDirectory(Path.Combine(targetRoot, "SaarOSS Mail")).FullName;
            File.WriteAllText(Path.Combine(source, "accounts.json"),
                """[{"Id":"konto-a","Email":"quelle@example.invalid","Password":"nur-test-geheim","OAuthToken":"nur-test-token"},{"Id":"konto-b","Email":"zweites@example.invalid"}]""");
            File.WriteAllText(Path.Combine(target, "accounts.json"),
                """[{"Id":"konto-a","Email":"bestehend@example.invalid","DisplayName":"Vorhanden"}]""");
            File.WriteAllText(Path.Combine(source, "preferences.json"),
                """{"AutoRefreshMinutes":15,"FavoriteFolders":[{"AccountId":"konto-b","FolderPath":"INBOX"}]}""");
            var sourceStore = new OutgoingDraftStore(sourceRoot);
            var targetStore = new OutgoingDraftStore(targetRoot);
            var targetDraft = targetStore.Save(new() { AccountId = "konto-a", Subject = "vorhandener Entwurf" });
            sourceStore.SaveSignature("konto-a", "falsche Kontozuordnung");
            sourceStore.SaveSignature("konto-b", "Testsignatur");
            sourceStore.SaveEditorPreferences(new() { FontSize = 18 });
            var draft = sourceStore.Save(new()
            {
                AccountId = "konto-b", ExpectedAccountId = "konto-b", Subject = "synthetischer Entwurf",
                Body = "synthetischer vertraulicher Text", Attachments = [new(@"C:\fremd\Testdatei.txt", 12, "Test")]
            });
            var unbound = sourceStore.Save(new() { AccountId = "konto-a", ExpectedAccountId = "konto-a", Subject = "Konflikt" });
            var sourceService = new ProfileBackupService(source);
            var backup = sourceService.Capture(BackupAreas.All);
            var json = JsonSerializer.Serialize(backup);
            Check("Portabler Export enthält weder Testkennwort noch Testtoken noch ursprünglichen Anhangspfad",
                !json.Contains("nur-test-") && !json.Contains("Testdatei.txt") && !json.Contains("OAuthToken"));
            Check("Nur gewählte Layout- und Favoritenbereiche werden exportiert",
                sourceService.Capture(BackupAreas.Favorites | BackupAreas.Layout).Areas == (BackupAreas.Favorites | BackupAreas.Layout));
            Check("Verschlüsselter Entwurf wird für die Sicherung ohne Dateipfad übernommen",
                backup.Drafts!.Entries.Single(d => d.Id == draft.Id) is { Attachments.Length: 0, AttachmentsToReselect: 1, Body: "synthetischer vertraulicher Text" });
            var package = Path.Combine(root.FullName, "test.saarossbak");
            var password = "synthetische-pruefung"u8.ToArray();
            ProfileBackupFile.SaveNew(package, backup, password);
            var targetService = new ProfileBackupService(target);
            var plan = targetService.Plan(ProfileBackupFile.Read(package, password), BackupAreas.All);
            Check("Konfliktvorschau erkennt eine fremde Kontozuordnung", plan.Warnings.Any(warning => warning.Contains("Kontozuordnung")));
            var safetyCopy = Path.Combine(root.FullName, "vorher.saarossbak");
            targetService.Queue(plan, safetyCopy, password);
            Check("Überprüfbare Vorsicherung enthält ursprünglichen Entwurf",
                ProfileBackupFile.Read(safetyCopy, password).Drafts!.Entries.Single().Id == targetDraft.Id);
            Check("Dateien werden erst beim Neustart verändert", targetStore.List().Single().Id == targetDraft.Id);
            Check("Geschütztes Journal lässt sich mit dem Windows-Adapter anwenden",
                targetService.ApplyPendingRestore() == RestoreResult.Applied);
            var updated = targetService.Capture(BackupAreas.All);
            var added = updated.Accounts!.Single(account => account.Email == "zweites@example.invalid");
            var loadedDrafts = targetStore.List();
            Check("Aktives Konto und bestehender Entwurf bleiben erhalten",
                updated.Accounts!.Any(account => account.Id == "konto-a" && account.Email == "bestehend@example.invalid") &&
                loadedDrafts.Any(item => item.Id == targetDraft.Id && item.Subject == targetDraft.Subject));
            Check("Neues Konto bekommt eigene Kennung und Zuordnungen folgen ihr",
                added.Id != "konto-b" && updated.Favorites!.Single().AccountId == added.Id &&
                loadedDrafts.Single(item => item.Id == draft.Id).AccountId == added.Id &&
                targetStore.Signature(added.Id) == "Testsignatur" && updated.Settings!.AutoRefreshMinutes == 15 &&
                targetStore.EditorPreferences().FontSize == 18);
            Check("Konfliktentwurf und Signatur werden keinem fremden vorhandenen Konto zugewiesen",
                loadedDrafts.Single(item => item.Id == unbound.Id).AccountId == "" && targetStore.Signature("konto-a") == "");
            var diagnostic = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "logs")).FullName, "saaross-mail.log.old");
            File.WriteAllText(diagnostic, "Nur künstliches Diagnoseprotokoll");
            File.SetLastWriteTimeUtc(diagnostic, DateTime.UtcNow.AddDays(-2));
            var cleanup = new ProfileCleanup(target);
            var oldLog = cleanup.Inspect().Single();
            Check("Bereinigung misst nur bekannte alte Dateien", oldLog.Bytes == new FileInfo(diagnostic).Length);
            var result = cleanup.SetAside([oldLog, new("compose.dat", 0, DateTime.MinValue), new("../fremd", 0, DateTime.MinValue)]);
            Check("Bereinigung verschiebt nur bestätigte zulässige Dateien und erhält Entwürfe",
                result == (1, 2) && !File.Exists(diagnostic) && targetStore.List().Length == 3 &&
                Directory.GetFiles(Path.Combine(target, "bereinigung-ablage")).Length == 1);
            Check("Sicherungsvorgänge haben keine vertraulichen Angaben protokolliert",
                Directory.GetFiles(Path.Combine(target, "logs")).Length == 0 && !Directory.Exists(Path.Combine(source, "logs")));
        }
        finally { root.Delete(recursive: true); }
        return failed;
    }
}
