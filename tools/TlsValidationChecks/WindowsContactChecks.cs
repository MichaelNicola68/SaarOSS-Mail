// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class WindowsContactChecks
{
    internal const string ChildArgument = "--test-adressbuch-abbruch";
    private const string Marker = "saaross-adressbuch-test.marker";

    private static ILocalDataProtector Protection() => new WindowsDraftProtection();

    internal static int Child(string[] args)
    {
        if (args is not [ChildArgument, var directory] || !Path.GetFileName(directory).StartsWith("kontakte-windows-", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(directory, Marker))) return 2;
        var store = new ProtectedContactStore(directory, Protection());
        var book = store.Load();
        store.Save(book with { Contacts = [] }, staged: () => Environment.Exit(73));
        return 2;
    }

    internal static async Task<int> RunAsync()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT") ?? Path.GetTempPath(), "kontakte-windows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, Marker), "Synthetische Prüfung");
        var failed = 0;
        var checks = 0;
        var protection = Protection();
        var store = new ProtectedContactStore(root, protection);
        var original = new MailContact { DisplayName = "Beispiel Öztürk", Emails = ["beispiel@kontakt.example.invalid"], Favorite = true };
        try
        {
            var photoBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVR4nGNgAAIAAAUAAen63NgAAAAASUVORK5CYII=");
            var imageType = typeof(ProfileBackupService).Assembly.GetType("SaarOSS.Mail.Views.ContactPhotoAdapter", throwOnError: true)!;
            var normalize = imageType.GetMethod("Normalize", BindingFlags.Static | BindingFlags.NonPublic)!;
            var photo = (byte[])normalize.Invoke(null, [photoBytes, ".png"])!;
            Check("Windows-Bildverarbeitung dekodiert und normalisiert PNG für Kontaktfotos", ContactPhotoRules.IsNormalized(photo));
            try { normalize.Invoke(null, [photoBytes, ".jpg"]); Check("Falsche Bildendung wird abgelehnt", false); }
            catch (TargetInvocationException ex) { Check("Falsche Bildendung wird abgelehnt", ex.InnerException is InvalidDataException); }

            var initial = store.Save(new AddressBookDocument { Contacts = [original with { Photo = photo }] });
            var file = Path.Combine(root, ProtectedContactStore.FileName);
            var contents = File.ReadAllBytes(file);
            Check("Windows DPAPI schützt Kontakt und Foto im Profil", contents.AsSpan().IndexOf("beispiel@kontakt.example.invalid"u8) < 0 &&
                store.Load().Contacts.Single().Photo!.SequenceEqual(photo));
            var host = Environment.ProcessPath!;
            var launch = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                launch.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            launch.ArgumentList.Add(ChildArgument);
            launch.ArgumentList.Add(root);
            using var child = Process.Start(launch)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync(timeout.Token);
            var stagedPath = file + ".pending";
            Check("Prozessende erfolgt nach Schreiben der verschlüsselten Staging-Datei", child.ExitCode == 73 && File.Exists(stagedPath));
            Check("Wiederanlauf lädt letzte vollständige Fassung und räumt Staging auf", store.Load().Revision == initial.Revision &&
                !File.Exists(stagedPath) && File.ReadAllBytes(file).SequenceEqual(contents));

            var settings = new ProfileBackupService(root, protection);
            var data = settings.Capture(BackupAreas.Contacts);
            var backup = Path.Combine(root, "export.saarbak");
            var password = "erfundenes-windows-pruefkennwort"u8.ToArray();
            ProfileBackupFile.SaveNew(backup, data, password);
            var restoredRoot = Path.Combine(root, "anderes-Profil");
            Directory.CreateDirectory(restoredRoot);
            var restored = new ProfileBackupService(restoredRoot, protection);
            var plan = restored.Plan(ProfileBackupFile.Read(backup, password), BackupAreas.Contacts);
            var before = Path.Combine(root, "vor-wiederherstellung.saarbak");
            restored.Queue(plan, before, password);
            var restoredStore = new ProtectedContactStore(restoredRoot, protection);
            Check("Selektive Windows-Wiederherstellung legt nur den Bereich Adressbuch an", plan.Changes is [{ File: ProfileFile.Contacts }] &&
                restored.ApplyPendingRestore() == RestoreResult.Applied && restoredStore.Load().Contacts.Single().Photo!.SequenceEqual(photo) &&
                !File.Exists(Path.Combine(restoredRoot, "accounts.json")));
            Check("Windows-Konfliktvorschau verändert bestehende Kontakte nicht", restored.Plan(data, BackupAreas.Contacts).Changes.Length == 0);

            var synthetic = new AccountConfig { Id = "anderes-konto", Email = "test@sender.example.invalid" };
            var draft = new OutgoingDraft { AccountId = synthetic.Id, To = original.MainEmail, Subject = "Synthetische Prüfung", Body = "Nur lokale Prüfung",
                PrivateContactScopes = new() { [original.MainEmail] = "ursprung" } };
            var guarded = OutgoingReviewer.Review(draft, synthetic, [], "");
            Check("Versand-Wächter blockiert kontofremden übernommenen Empfänger", !guarded.CanSend &&
                guarded.Findings.Any(item => item.Blocking && item.Title.Contains("Kontobezogener Empfänger")));
            var accepted = OutgoingReviewer.Review(draft with { PrivateContactScopes = new() { [original.MainEmail] = synthetic.Id } }, synthetic, [], "");
            Check("Passendes Konto bleibt nach lokaler Versandprüfung freigabefähig", accepted.CanSend);
            CryptographicOperations.ZeroMemory(password);
        }
        catch (Exception ex) { Check("Windows-Kontaktprüfungen vollständig abgeschlossen · " + ex.GetType().Name + ": " + ex.Message, false); }
        finally { File.Delete(Path.Combine(root, Marker)); }
        Console.WriteLine($"{checks - failed}/{checks} Windows-Adressbuchprüfungen bestanden.");
        return failed;

        void Check(string title, bool result)
        {
            checks++;
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }
}

