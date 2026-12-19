// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class AddressBookChecks
{
    internal static int Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "saaross-kontakte-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var failed = 0;
        var count = 0;
        var group = new ContactGroup(Guid.NewGuid(), "privat", "Verteiler", "#1769AA", true);
        var shared = AddressBookRules.Prepare(new MailContact { DisplayName = "Märta Öztürk", Company = "Fünf", Favorite = true,
            Emails = ["marta@verein.example.invalid", "alternativ@verein.example.invalid"], PreferredEmail = "alternativ@verein.example.invalid",
            Categories = ["Prüfung", "Lokal, einmal"], Notes = "Zeile 1\nZeile 2", Birthday = new(1991, 8, 24),
            PostalAddresses = [new(ContactAddressKind.Private,"Straße 1","12345","München","Deutschland"),
                new(ContactAddressKind.Business,"Weg 2","54321","Köln","Deutschland"),
                new(ContactAddressKind.Business,"Weg 3","85900","Zürich","Schweiz")] });
        var secret = AddressBookRules.Prepare(new MailContact { AccountId = "privat", DisplayName = "Nur Konto", Emails = ["privat@betrieb.example.invalid"], GroupIds = [group.Id] });
        var original = new AddressBookDocument { Contacts = [shared, secret], Groups = [group] };
        var contacts = new ContactIndex(original.Contacts);
        try
        {
            Check("Gemeinsames Adressbuch und Kontofilter trennen Sichtbarkeit", contacts.Search("", "andere").SequenceEqual([shared]) && contacts.Search("", "privat").Length == 2);
            Check("Favorit und Kategorien filtern in Kombination", contacts.Search("Fünf", null, category: "Prüfung", favorite: true).SequenceEqual([shared]));
            Check("Verteiler bleiben demselben Konto zugeordnet", contacts.Search("", "privat", group: group.Id).SequenceEqual([secret]) &&
                Throws<InvalidDataException>(() => AddressBookRules.Validate(original with { Contacts = [shared with { GroupIds = [group.Id] }] })));
            Check("Adressvorschläge zeigen bevorzugte Adresse und unterscheidbaren Versandverlauf", contacts.Suggest("Mär", 3, null, [])[0].Address == shared.PreferredEmail &&
                contacts.Suggest("Fünf", 4, null, []).All(value => value.StoredContact) &&
                !contacts.Suggest("ander", 5, "privat", ["anders@verlauf.example.invalid"])[0].StoredContact);
            Check("Adressvorschläge verlieren kontofremde Kontakte", contacts.Suggest("priv", 4, "andere", []).Length == 0);
            Check("Ungültige bevorzugte Adresse wird blockiert", Throws<InvalidDataException>(() => AddressBookRules.Prepare(shared with { PreferredEmail = "fremd@example.invalid" })));
            Check("Mehrfach vorkommende Adresse wird für den Verteiler einmal übernommen", ContactChanges.Recipients([shared.MainEmail, shared.MainEmail.ToUpperInvariant()], "privat", [shared]) is { Addresses.Length: 1, DuplicateCount: 1 });
            Check("Kontofremde Adresse oder freie Adresse kann der Verteiler nicht einschleusen", Throws<InvalidDataException>(() => ContactChanges.Recipients(secret.Emails, "andere", [secret])));
            Check("Gruppe entfernen erhält alle Kontakte", ContactChanges.RemoveGroup(original, group.Id) is { Contacts.Length: 2, Groups.Length: 0 } removed && removed.Contacts[1].GroupIds.Length == 0);
            Check("Alternative Adresse zählt als lokale Übereinstimmung", ContactWatcher.Check(contacts, null, shared.Name, shared.MainEmail, shared.Emails[0]).Single().Status == ContactStatus.Matches);
            Check("Bekannter Anzeigename mit fremder Adresse wird erkannt", ContactWatcher.Check(contacts, null, shared.Name, "fremd@example.invalid").Any(result => result.Status == ContactStatus.Different));
            Check("Vertauschte und fehlende Zeichen im Domainnamen werden erkannt", ContactWatcher.Check(contacts, null, "", "marta@vre ein.example.invalid".Replace(" ", "")).Any(result => result.Status == ContactStatus.Lookalike) &&
                ContactWatcher.Check(contacts, null, "", "marta@verin.example.invalid").Any(result => result.Status == ContactStatus.Lookalike));
            Check("Unbekannte Adresse löst allein keinen Alarm aus", ContactWatcher.Check(contacts, null, "Neue Person", "unbekannt@example.invalid").Single() is { Status: ContactStatus.Unknown, AttentionRequired: false });
            Check("Unsichtbare Unicode-Zeichen und abweichende Antwortadresse werden erkannt",
                ContactWatcher.Check(contacts, null, "", "mar\u202Eta@example.invalid").Any(result => result.Status == ContactStatus.Lookalike) &&
                ContactWatcher.Check(contacts, null, "", shared.MainEmail, "antwort@umweg.example.invalid").Any(result => result.Status == ContactStatus.Different));
            Check("Punycode und übersteuernde Richtung im Namen werden lokal erkannt", ContactWatcher.Check(contacts, null, "", "marta@verеin.example.invalid").Any(result => result.Status == ContactStatus.Lookalike) &&
                ContactWatcher.Check(contacts, null, "Synthetisch\u202E", "anderer@example.invalid").Any(result => result.Status == ContactStatus.Lookalike));
            var twin = shared with { Id = Guid.NewGuid(), Emails = ["maerta@zweiter.example.invalid"], PreferredEmail = "", Surname = "Test" };
            var twinBook = original with { Contacts = [shared, secret, twin] };
            Check("Harmlose Namensgleichheit mit exakter Adresse bleibt Übereinstimmung", ContactWatcher.Check(new(twinBook.Contacts), null, shared.Name, shared.MainEmail).Single().Status == ContactStatus.Matches);
            Check("Namensgleichheit ohne übereinstimmende Adresse ist mehrdeutig", ContactWatcher.Check(new(twinBook.Contacts), null, shared.Name, "andere@dritter.example.invalid").Any(result => result.Status == ContactStatus.Ambiguous));
            Check("Mehrdeutige Zuordnung gleicher E-Mail-Adressen wird gemeldet", ContactWatcher.Check(new([shared, twin with { Emails = shared.Emails }]), null, "", shared.MainEmail).Any(result => result.Status == ContactStatus.Ambiguous));
            Check("Dubletten werden adressbuchübergreifend erfasst", new ContactIndex([shared]).FindDuplicates(twin with { Emails = shared.Emails, AccountId = "privat" }).Single().Reason.Contains("anderen"));
            Check("Bestätigte Zusammenführung übernimmt nur gewählte Felder", ContactChanges.Merge(twinBook, shared, twin, new HashSet<ContactField> { ContactField.Surname }, true).Contacts is [var merged, _] &&
                merged.Id == shared.Id && merged.Surname == "Test" && merged.Emails.Length == 3 && merged.Notes == shared.Notes);
            Check("Zusammenführung verschiedener Adressbücher bleibt gesperrt", Throws<InvalidOperationException>(() => ContactChanges.Merge(original, shared, secret, new HashSet<ContactField>(), false)));
            var card = ContactTransferFiles.ExportVCard([shared with { Notes = string.Concat(Enumerable.Repeat("Möwe 🕊,;\\\n", 12)) }]);
            var cardResult = ContactTransferFiles.ImportVCard(Encoding.UTF8.GetBytes(card), null).Rows.Single().Contact;
            Check("vCard-Rundlauf erhält internationale Zeichen, Faltung, mehrere Anschriften und bevorzugte Adresse",
                cardResult.Name == shared.Name && cardResult.Notes.StartsWith("Möwe 🕊,;\\\n") && cardResult.MainEmail == shared.MainEmail &&
                cardResult.PostalAddresses.SequenceEqual(shared.PostalAddresses) && cardResult.Categories.SequenceEqual(shared.Categories));
            var remote = "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Foto\r\nPHOTO:https://kontakt.example.invalid/foto.png\r\nEND:VCARD\r\n";
            Check("Externe vCard-Bildquellen werden übersprungen", ContactTransferFiles.ImportVCard(Encoding.UTF8.GetBytes(remote), null) is
                { Rows: [{ ImportedPhoto: null }], IgnoredImages: 1 });
            Check("Abgeschnittene vCard wird abgewiesen", Throws<InvalidDataException>(() => ContactTransferFiles.ImportVCard("BEGIN:VCARD\nVERSION:4.0\nFN:Rest"u8.ToArray(), null)));
            var csv = ContactTransferFiles.ExportCsv([shared with { Notes = "\t=1+1", DisplayName = "\uFF1D1+1", Company = "Beispiel; GmbH" }]);
            var table = ContactTransferFiles.ReadCsv(Encoding.UTF8.GetBytes(csv));
            var csvResult = ContactTransferFiles.MapCsv(table, table.Headers.Select(ContactTransferFiles.GuessColumn).ToArray()).Rows.Single().Contact;
            Check("CSV behandelt Semikolon, Mehrfachadresse, Umlaute und gefährliche Zellanfänge", csv.Contains("\"'\uFF1D1+1\"") && csv.Contains("\"'\t=1+1\"") &&
                csvResult.Company == "Beispiel; GmbH" && csvResult.MainEmail == shared.MainEmail);
            var windows1252 = new byte[] { 78, 97, 109, 101, 10, 77, 228, 114, 116, 97, 10 };
            Check("CSV liest Windows-1252 und UTF-16", ContactTransferFiles.ReadCsv(windows1252).Rows[0][0] == "Märta" &&
                ContactTransferFiles.DecodeText([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Märta")]) == "Märta");
            Check("Manipulierter CSV-Inhalt und große Eingaben werden verworfen", Throws<InvalidDataException>(() => ContactTransferFiles.ReadCsv("Name;Notiz\n\"ungeschlossen;x"u8.ToArray())) &&
                Throws<InvalidDataException>(() => ContactTransferFiles.DecodeText(new byte[ContactTransferFiles.MaximumInput + 1])));
            var target = Path.Combine(root, "export.csv");
            ContactTransferFiles.WriteNew(target, csv);
            Check("Vorhandener Export bleibt bytegenau erhalten", Throws<IOException>(() => ContactTransferFiles.WriteNew(target, "anderer Stand")) &&
                File.ReadAllText(target) == csv);
            Check("Relative und UNC-Importpfade werden abgelehnt", Throws<InvalidDataException>(() => ContactTransferFiles.ReadLocalFile("export.csv")) &&
                Throws<InvalidDataException>(() => ContactTransferFiles.ReadLocalFile(@"\\test.example.invalid\kontakte\x.csv")));
            Check("Ausführbare, manipulierte und übergroße Fotos werden abgewehrt",
                Throws<InvalidDataException>(() => ContactPhotoRules.Inspect("MZ synthetisches pruefmaterial"u8)) &&
                Throws<InvalidDataException>(() => ContactPhotoRules.Inspect(Convert.FromHexString("89504E470D0A1A0A0000000D494844520000FFFF00000020"))) &&
                Throws<InvalidDataException>(() => ContactPhotoRules.Inspect(new byte[ContactPhotoRules.MaximumInput + 1])));

            var protector = new TestProtector();
            var store = new ProtectedContactStore(root, protector);
            var created = store.Save(original);
            var encrypted = File.ReadAllBytes(Path.Combine(root, ProtectedContactStore.FileName));
            Check("Geschützter Speicher enthält weder Adresse noch Notizen im Klartext", encrypted.AsSpan().IndexOf("alternativ@verein.example.invalid"u8) < 0 &&
                encrypted.AsSpan().IndexOf("Zeile 1"u8) < 0 && store.Load().Contacts.Length == 2);
            Check("Falscher Schlüssel und veränderter Authentifizierungstag werden abgewiesen",
                Throws<CryptographicException>(() => ProtectedContactStore.Decode(encrypted, new TestProtector())) &&
                Throws<CryptographicException>(() => ProtectedContactStore.Decode(encrypted.Select((b, index) => index == 14 ? (byte)(b ^ 1) : b).ToArray(), protector)));
            Check("Schreibfehler und veraltete Revision erhalten den letzten vollständigen Stand", Throws<IOException>(() => store.Save(created with { Contacts = [shared] }, staged: () => throw new IOException())) &&
                Throws<IOException>(() => store.Save(original)) && store.Load().Contacts.Length == 2 && !File.Exists(Path.Combine(root, "contacts.dat.pending")));
            var edited = store.Save(created with { Contacts = [shared with { Company = "Bearbeitet" }] });
            Check("Bearbeitung und kontrollierte Entfernung bleiben beim erneuten Laden erhalten", store.Load().Contacts is [{ Company: "Bearbeitet" }] && edited.Revision != created.Revision);
            var restore = ContactRestore.Merge(edited, original, id => id == "privat" ? "lokal" : "");
            Check("Wiederherstellung erhält vorhandenen Kontakt, bindet das Konto und ordnet Gruppen richtig zu", restore is { Added: 1, GroupsAdded: 1, Conflicts: 1 } &&
                restore.Book.Contacts is [{ Company: "Bearbeitet" }, { AccountId: "lokal" } added] &&
                added.GroupIds.Single() == restore.Book.Groups.Single(item => item.AccountId == "lokal").Id);
            var savedScope = original with { Preferences = original.Preferences with { LastScope = "privat" } };
            Check("Profilsicherung ordnet die gespeicherte Adressbuchauswahl zu oder fällt auf das gemeinsame Buch zurück",
                ContactRestore.Merge(new(), savedScope, _ => "anderes-konto").Book.Preferences.LastScope == "anderes-konto" &&
                ContactRestore.Merge(new(), savedScope, _ => "").Book.Preferences.LastScope == "" &&
                ContactRestore.Merge(edited, savedScope, _ => "lokal").Book.Preferences == edited.Preferences);
            Check("Wiederherstellung legt unzugeordnete private Kontakte nicht gemeinsam ab", ContactRestore.Merge(new(), original, _ => "") is { Added: 1, Unassigned: 2 });
            var profile = Path.Combine(root, "kontakte.saarbak");
            ProfileBackupFile.SaveNew(profile, new ProfileBackup(DateTimeOffset.UtcNow) { Contacts = original }, "pruefkennwort-synthetisch"u8.ToArray());
            Check("Verschlüsselte Profilsicherung erhält Gruppen, Favoriten und Kontobindungen",
                ProfileBackupFile.Read(profile, "pruefkennwort-synthetisch"u8.ToArray()).Contacts is
                { Contacts: [{ Favorite: true }, { AccountId: "privat" }], Groups: [{ Distribution: true }] });
            var ambiguousLinks = LocalLinkWatcher.Inspect(new[] { new PreservedMessageLink("Erstes Ziel", "https://ziel-a.example.invalid"),
                new PreservedMessageLink("Weiterleitung", "https://quelle.example.invalid/?url=https%3A%2F%2Fziel-a.example.invalid&target=https%3A%2F%2Fziel-b.example.invalid") });
            Check("Ein doppeltes eingebettetes Linkziel verdeckt das folgende Linkziel nicht", ambiguousLinks.Any(link => link.IsEmbeddedDestination && link.Domain == "ziel-b.example.invalid"));
            Check("10.000 synthetische Kontakte bleiben durchsuchbar", Performance(root, protector));
        }
        finally { Directory.Delete(root, recursive: true); }
        Console.WriteLine($"{count - failed}/{count} Adressbuch-Core-Prüfungen bestanden.");
        return failed;

        void Check(string title, bool result)
        {
            count++;
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static bool Performance(string root, TestProtector protector)
    {
        var items = Enumerable.Range(0, 10_000).Select(number => new MailContact { DisplayName = $"Synthetisch {number:D5}",
            Company = $"Werk {number % 10}", Emails = [$"kontakt{number:D5}@test.example.invalid"] }).ToArray();
        var store = new ProtectedContactStore(Path.Combine(root, "last"), protector);
        store.Save(new AddressBookDocument { Contacts = items });
        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        var watch = Stopwatch.StartNew();
        var document = store.Load();
        var index = new ContactIndex(document.Contacts);
        watch.Stop();
        var load = watch.Elapsed.TotalMilliseconds;
        var memory = (GC.GetTotalMemory(forceFullCollection: true) - baseline) / (1024d * 1024d);
        watch.Restart();
        var length = 0;
        for (var indexNumber = 0; indexNumber < 50; indexNumber++) length += index.Search($"{indexNumber:D5}", null).Length;
        watch.Stop();
        Console.WriteLine($"LEISTUNG 10000 Kontakte: Laden und Index {load:F1} ms, 50 Suchen {watch.Elapsed.TotalMilliseconds:F1} ms, zusätzlicher verwalteter Speicher {memory:F2} MiB.");
        GC.KeepAlive(document);
        return length == 50 && index.Search("", null).Length == 10_000;
    }

    private static bool Throws<T>(Action run) where T : Exception
    {
        try { run(); return false; }
        catch (T) { return true; }
    }
}

