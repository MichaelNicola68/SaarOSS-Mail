// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class ContactDataChecks
{
    internal static async Task<int> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("saaross-adressbuch-").FullName;
        try { return await RunInFolderAsync(root); }
        finally
        {
            // Der temporäre Ordner gehört nur diesem Lauf. Keine Umleitungen verfolgen.
            if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) ||
                Directory.EnumerateFileSystemEntries(root).Any(f => File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("Umleitung im temporären Testordner. Bereinigung gestoppt.");
            Directory.Delete(root, true);
        }
    }

    private static async Task<int> RunInFolderAsync(string root)
    {
        var clock = Stopwatch.StartNew();
        var store = new ProtectedContactStore(root, new WindowsDraftProtection());
        var addressBook = new AddressBookAccess(store);
        Require((await addressBook.ReadAsync()).Contacts.Length == 0, "In einem frischen Adressbuch befinden sich unerwartete Kontakte.");
        var group = new ContactGroup(Guid.NewGuid(), null, "Synthetischer Verteiler", Distribution: true);
        var contacts = Enumerable.Range(0, 10_000).Select(number => new MailContact
        {
            DisplayName = $"Synthetisch {number:D5}", Company = number == 42 ? "Firma zum Finden" : "Prüffirma",
            Emails = [$"kontakt{number:D5}@example.invalid"], Favorite = number == 42,
            GroupIds = number < 20 ? [group.Id] : []
        }).ToArray();
        var saved = await addressBook.SaveAsync(new() { Contacts = contacts, Groups = [group] });
        var loaded = await new AddressBookAccess(new ProtectedContactStore(root, new WindowsDraftProtection())).ReadAsync();
        var protectedTime = clock.ElapsedMilliseconds;
        var encrypted = await File.ReadAllBytesAsync(Path.Combine(root, ProtectedContactStore.FileName));
        Require(loaded.Revision == saved.Revision && loaded.Contacts.Length == 10_000 && loaded.Groups.Single().Distribution &&
            encrypted.AsSpan().IndexOf("kontakt00042@example.invalid"u8) < 0, "Verschlüsselte Kontakte oder Verteiler gingen bei der Wiederherstellung verloren.");
        clock.Restart();
        var index = new ContactIndex(loaded.Contacts);
        for (var iteration = 0; iteration < 40; iteration++)
            Require(index.Search("Firma zum Finden", null).Single().Id == contacts[42].Id, "Firmensuche findet den Kontakt nicht.");
        Require(index.Search("", null, group: group.Id).Length == 20 && index.Search("", null, favorite: true).Length == 1 &&
            index.Suggest("Firma zum Finden", 16, null, []).Single().Address == contacts[42].MainEmail, "Gruppen, Favoriten oder Vervollständigung fehlen.");
        Console.WriteLine($"BESTANDEN · 10.000 DPAPI-geschützte Kontakte gespeichert und geladen ({protectedTime} ms). Index und 40 Firmensuchen: {clock.ElapsedMilliseconds} ms.");

        var privateContact = new MailContact { AccountId = "pruefkonto", DisplayName = "Privater Testkontakt", Emails = ["privat@konto.example.invalid"] };
        var mixed = new ContactIndex([contacts[42], privateContact]);
        Require(mixed.Search("privater", "fremd").Length == 0 && mixed.Search("privater", "pruefkonto").Single().Id == privateContact.Id,
            "Ein kontobezogener Kontakt war im fremden Konto sichtbar.");
        var matching = ContactWatcher.Check(mixed, "pruefkonto", privateContact.Name, privateContact.MainEmail);
        var changed = ContactWatcher.Check(mixed, "pruefkonto", privateContact.Name, "prviat@konto.example.invalid");
        Require(matching.All(finding => !finding.AttentionRequired) && changed.Any(finding => finding.AttentionRequired) &&
            ContactChanges.Recipients([contacts[42].MainEmail, contacts[42].MainEmail], null, [contacts[42]]).DuplicateCount == 1,
            "Lokale Abweichungen oder doppelte Empfänger wurden nicht richtig erkannt.");
        Console.WriteLine("BESTANDEN · Kontentrennung, Vorschläge, harmlose Treffer, ähnliche Adressen und doppelte Empfänger");

        var password = Encoding.UTF8.GetBytes("Synthetisch-Zur-Kontaktpruefung-42");
        try
        {
            var backup = Path.Combine(root, "Kontakte.saarbak");
            var snapshot = saved with { Contacts = contacts.Take(21).ToArray() };
            ProfileBackupFile.SaveNew(backup, new ProfileBackup(DateTimeOffset.UtcNow) { Contacts = snapshot }, password);
            var read = ProfileBackupFile.Read(backup, password).Contacts!;
            var restore = ContactRestore.Merge(new() { Contacts = [contacts[0] with { GroupIds = [] }] }, read, _ => "");
            Require(restore is { Added: 20, GroupsAdded: 1, Conflicts: 1 } && restore.Book.Contacts.Length == 21,
                "Selektive Wiederherstellung hat einen bestehenden Kontakt verändert oder eine Gruppe verloren.");
            var bytes = await File.ReadAllBytesAsync(backup);
            var csv = Path.Combine(root, "Kontakte.csv");
            ContactTransferFiles.WriteNewExport(csv, ContactTransferFiles.ExportCsv([contacts[0] with { Notes = "=1+1" }]), bom: true);
            Require(File.ReadAllText(csv).Contains("'=1+1", StringComparison.Ordinal) &&
                !Directory.EnumerateFiles(root, "*.tmp").Any(), "CSV-Export hat den Formelschutz oder die unmittelbare Zieldatei verloren.");
            bytes[^1] ^= 0x80;
            var damaged = Path.Combine(root, "Beschaedigt.saarbak");
            await File.WriteAllBytesAsync(damaged, bytes);
            try { ProfileBackupFile.Read(damaged, password); throw new InvalidOperationException("Manipulierte Sicherung wurde angenommen."); }
            catch (CryptographicException) { }
            Require(store.Load().Revision == saved.Revision, "Die fehlerhafte Sicherung hat den vorhandenen Datenstand verändert.");
            Console.WriteLine("BESTANDEN · Portable verschlüsselte Sicherung, Konflikterhalt und Abwehr einer manipulierten Sicherung");
        }
        finally { CryptographicOperations.ZeroMemory(password); }

        var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Pfad zum Prüflauf fehlt.");
        var start = new ProcessStartInfo(processPath) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--adressbuch-abbruch-kind");
        start.ArgumentList.Add(root);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Testprozess zum Abbruch fehlt.");
        var staging = Path.Combine(root, "bereitzumAbbruch");
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(staging) && !child.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(45);
            Require(File.Exists(staging) && !child.HasExited &&
                File.Exists(Path.Combine(root, ProtectedContactStore.FileName + ".pending")), "Der lokale Testprozess erreichte den kontrollierten Abbruchpunkt nicht.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        var dataFile = Path.Combine(root, ProtectedContactStore.FileName);
        Require(child.HasExited && child.ExitCode != 0 && File.Exists(dataFile + ".pending"),
            "Der Abbruch vor dem Austausch der Kontaktdatei konnte nicht bestätigt werden.");
        // Nur dieser Abbruchtest wartet auf die Freigabe. Die Anwendung sperrt unverändert.
        await WaitForReleaseAsync(dataFile + ".lock", TimeSpan.FromSeconds(10));
        var restored = store.Load();
        var after = await File.ReadAllBytesAsync(dataFile);
        Require(restored.Revision == saved.Revision && restored.Contacts.Length == 10_000 &&
            encrypted.AsSpan().SequenceEqual(after) && !File.Exists(dataFile + ".pending") &&
            store.Load().Revision == saved.Revision, "Der Kontaktstand nach dem Abbruch stimmt nicht überein.");
        Console.WriteLine("BESTANDEN | 10.000 Kontakte nach Abbruch zweimal geladen. Verschlüsselte Datei bytegleich.");
        var control = Path.Combine(root, "Kontrollsperre.lock");
        using (var held = new FileStream(control, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                await WaitForReleaseAsync(control, TimeSpan.FromMilliseconds(250));
                throw new InvalidOperationException("Eine aktive Kontrollsperre wurde übergangen.");
            }
            catch (TimeoutException) { Console.WriteLine("BESTANDEN | Kontrollsperre blieb wirksam."); }
        }
        await WaitForReleaseAsync(control, TimeSpan.FromSeconds(2));
        return 0;
    }

    internal static async Task WaitForReleaseAsync(string path, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        var conflicts = 0;
        while (true)
        {
            try
            {
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Console.WriteLine($"FREI | {Path.GetFileName(path)} | {clock.ElapsedMilliseconds} ms | Konflikte {conflicts}");
                return;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020) ||
                                         ex.HResult == unchecked((int)0x80070021) ||
                                         (!OperatingSystem.IsWindows() && ex.HResult == 11))
            {
                if (++conflicts == 1) Console.WriteLine($"BELEGT | {Path.GetFileName(path)} | 0x{ex.HResult:X8}");
                if (clock.Elapsed >= limit)
                    throw new TimeoutException($"{Path.GetFileName(path)} nach {clock.ElapsedMilliseconds} ms noch gesperrt.", ex);
                await Task.Delay(50);
            }
        }
    }

    internal static int CrashChild(string root)
    {
        root = Path.GetFullPath(root);
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!string.Equals(Path.GetDirectoryName(root)?.TrimEnd(Path.DirectorySeparatorChar),
            temp.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith("saaross-adressbuch-", StringComparison.Ordinal)) return 2;
        var store = new ProtectedContactStore(root, new WindowsDraftProtection());
        var before = store.Load();
        store.Save(before with { Contacts = before.Contacts.Skip(1).ToArray() }, staged: () =>
        {
            File.WriteAllText(Path.Combine(root, "bereitzumAbbruch"), "Synthetischer Testzustand");
            Thread.Sleep(TimeSpan.FromSeconds(20));
            throw new OperationCanceledException("Testprozess beenden.");
        });
        return 2;
    }
}
