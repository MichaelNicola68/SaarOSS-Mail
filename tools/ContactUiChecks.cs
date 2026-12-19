// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SaarOSS.Mail;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

internal static partial class Program
{
    private static async Task CheckContactInput(MainWindow main, string output)
    {
        var log = Path.Combine(output, "adressbuch-eingaben.log");
        var openEmpty = NativeWindowInput.ClickAsync(main, Find<Button>(main, "AddressBookButton"));
        var empty = await WindowWithTitle("SaarOSS Adressbuch");
        await openEmpty;
        await WaitUntil(() => ButtonByText(empty, "Neu …").IsEnabled, "Gemeinsames Adressbuch ohne E-Mail-Konto wurde nicht geladen.");
        Check("Leeres gemeinsames Adressbuch ist ohne E-Mail-Konto bedienbar", Descendants<TextBlock>(empty)
            .Any(text => text.Text.Contains("Dafür brauchst du kein E-Mail-Konto")) && ButtonByText(empty, "Gruppe anlegen …").IsEnabled);
        var compose = ButtonByText(empty, "Nachricht verfassen …");
        Check("Die deaktivierte Versandaktion erklärt das fehlende Absenderkonto", !compose.IsEnabled && ToolTipService.GetShowOnDisabled(compose) &&
            (compose.ToolTip as string)?.Contains("aktives E-Mail-Konto") == true);
        var books = Descendants<ComboBox>(empty).Single(box => AutomationProperties.GetName(box) == "Adressbuchbereich");
        books.Focus();
        await NativeWindowInput.KeyAsync(empty, 0x24);
        await WaitUntil(() => books.SelectedItem?.ToString() == "Alle Adressbücher", "Gesamtansicht wurde nicht ausgewählt.");
        var startImport = NativeWindowInput.ClickAsync(empty, ButtonByText(empty, "Importieren …"));
        var target = await WindowWithTitle("Zieladressbuch wählen");
        await startImport;
        Check("Import aus allen Adressbüchern fragt das konkrete Ziel ab", Descendants<ComboBox>(target).Single().SelectedItem?.ToString() == "Gemeinsames Adressbuch");
        await NativeWindowInput.ClickAsync(target, ButtonByText(target, "Abbrechen"));
        await NativeWindowInput.ClickAsync(empty, ButtonByText(empty, "Schließen"));
        await WaitUntil(() => !empty.IsVisible, "Leeres Adressbuch wurde nicht geschlossen.");

        var first = new MailContact { DisplayName = "Alpha Prüfkontakt", Company = "Labor", Emails = ["alpha@kontakt.example.invalid", "alternativ@kontakt.example.invalid"],
            PreferredEmail = "alternativ@kontakt.example.invalid", Favorite = true };
        var second = new MailContact { DisplayName = "Beta Prüfkontakt", Emails = ["beta@kontakt.example.invalid"] };
        var privateContact = new MailContact { DisplayName = "Privat sichtbar", AccountId = "nur-dieses-konto", Emails = ["privat@kontakt.example.invalid"] };
        var group = new ContactGroup(Guid.NewGuid(), null, "Prüfverteiler", "#1769AA", true);
        second = second with { GroupIds = [group.Id] };
        var seed = new ProfileBackup(DateTimeOffset.UtcNow)
        {
            Contacts = new AddressBookDocument { Contacts = [first, second], Groups = [group] }
        };
        var service = new ProfileBackupService(PrivacyInventory.ProfileDirectory);
        var plan = service.Plan(seed, BackupAreas.Contacts);
        service.Queue(plan, Path.Combine(output, "kontakte-vorher.saarbak"), "testprofil-kontakte-sicherung"u8.ToArray());
        service.ApplyPendingRestore();

        var click = NativeWindowInput.ClickAsync(main, Find<Button>(main, "AddressBookButton"));
        var book = await WindowWithTitle("SaarOSS Adressbuch");
        await click;
        var list = Descendants<DataGrid>(book).Single();
        await WaitUntil(() => list.Items.Count == 2, "Synthetische Kontakte wurden nicht geladen.");
        Check("Werkzeugleiste öffnet Adressbuch mit zwei lokalen Testkontakten", list.Items.Count == 2);
        Check("Adressbuch-Schaltflächen haben deutsche Maus-Erklärungen", Descendants<Button>(book)
            .Where(item => item.Content is string && item.IsVisible).All(item => item.ToolTip is string { Length: > 0 }));
        Check("Bearbeiten und Entfernen sind ohne Auswahl deaktiviert", !ButtonByText(book, "Bearbeiten …").IsEnabled && !ButtonByText(book, "Entfernen …").IsEnabled);
        var search = Field(book, "Kontakte suchen");
        await NativeWindowInput.ClickAsync(book, search);
        await NativeWindowInput.KeyAsync(book, 0x4C);
        await NativeWindowInput.KeyAsync(book, 0x41);
        await WaitUntil(() => list.Items.Count == 1, "Tastatursuche nach Firma findet keinen Kontakt.");
        Check("Echte Tastatursuche nach Firma schränkt die Liste ein", list.Items.Cast<MailContact>().Single().Id == first.Id);
        await NativeWindowInput.KeyAsync(book, 0x41, 0x11);
        await NativeWindowInput.KeyAsync(book, 0x08);
        await WaitUntil(() => list.Items.Count == 2, "Suchfilter wurde nicht entfernt.");
        await Layout(book);
        var row = Descendants<DataGridRow>(list).First();
        await NativeWindowInput.ClickAsync(book, Descendants<DataGridCell>(row).First());
        Check("Mausklick aktiviert Einzelaktionen", list.SelectedItems.Count == 1 && ButtonByText(book, "Bearbeiten …").IsEnabled);
        await NativeWindowInput.KeyAsync(book, 0x41, 0x11);
        Check("Strg+A markiert beide sichtbaren Kontakte", list.SelectedItems.Count == 2 && !ButtonByText(book, "Bearbeiten …").IsEnabled);
        await NativeWindowInput.ClickAsync(book, Descendants<DataGridCell>(row).First(), right: true);
        await WaitUntil(() => list.ContextMenu.IsOpen, "Das Kontakt-Kontextmenü öffnet sich nicht.");
        Check("Rechtsklick erhält Mehrfachauswahl und zeigt Maus-Erklärungen", list.SelectedItems.Count == 2 &&
            list.ContextMenu.Items.OfType<MenuItem>().All(item => item.ToolTip is string { Length: > 0 }));
        await NativeWindowInput.KeyAsync(book, 0x1B);
        var adding = NativeWindowInput.ClickAsync(book, ButtonByText(book, "Neu …"));
        var editor = await WindowWithTitle("SaarOSS Adressbuch – Neuer Kontakt");
        await adding;
        await NativeWindowInput.ClickAsync(editor, Field(editor, "Vorname"));
        await NativeWindowInput.KeyAsync(editor, 0x47);
        await NativeWindowInput.KeyAsync(editor, 0x55);
        await NativeWindowInput.ClickAsync(editor, ButtonByText(editor, "Kontakt übernehmen"));
        await WaitUntil(() => list.Items.Count == 3, "Der per Maus und Tastatur erstellte Kontakt fehlt.");
        Check("Neuer Kontakt wird über das tatsächliche Formular gespeichert", list.Items.Cast<MailContact>().Any(item => item.GivenName.Equals("gu", StringComparison.OrdinalIgnoreCase)));
        await NativeWindowInput.ClickAsync(book, ButtonByText(book, "Schließen"));
        await WaitUntil(() => !book.IsVisible, "Adressbuch wurde nicht geschlossen.");
        var navigation = NativeWindowInput.ClickAsync(main, Find<Button>(main, "AddressBookButton"));
        book = await WindowWithTitle("SaarOSS Adressbuch");
        await navigation;
        await WaitUntil(() => Descendants<DataGrid>(book).Single().Items.Count == 3, "Gespeicherte Änderung fehlt beim erneuten Öffnen.");
        Check("Einziger direkter Adressbuchzugang öffnet denselben geschützten Bestand", service.Capture(BackupAreas.Contacts).Contacts?.Contacts.Length == 3 &&
            Descendants<Button>(main).Count(button => Equals(button.Content, "Adressbuch")) == 1);
        var groups = Descendants<ListBox>(book).Single(box => box.Items.Cast<object>().Any(item => item.ToString()?.Contains("Prüfverteiler") == true));
        var distributor = Descendants<ListBoxItem>(groups).Single(item => item.Content.ToString()?.Contains("Prüfverteiler") == true);
        await NativeWindowInput.ClickAsync(book, distributor);
        var shown = Descendants<DataGrid>(book).Single();
        Check("Der Verteilerfilter zeigt per Mausklick ausschließlich Gruppenmitglieder", shown.Items.Cast<MailContact>().Single().Id == second.Id &&
            !ButtonByText(book, "Verteiler verwenden …").IsEnabled);
        var scope = Descendants<ComboBox>(book).Single(box => AutomationProperties.GetName(box) == "Adressbuchbereich");
        scope.Focus();
        await NativeWindowInput.KeyAsync(book, 0x24);
        await WaitUntil(() => scope.SelectedItem?.ToString() == "Alle Adressbücher", "Adressbuchauswahl für Speicherung fehlt.");
        SaveImage(book, Path.Combine(output, "saaross-adressbuch.png"));
        await NativeWindowInput.ClickAsync(book, ButtonByText(book, "Schließen"));
        await WaitUntil(() => !book.IsVisible, "Adressbuch wurde nicht geschlossen.");

        var saved = service.Capture(BackupAreas.Contacts).Contacts!;
        Check("Die gewählte Gesamtansicht wird verschlüsselt als letzte Adressbuchansicht gespeichert", saved.Preferences.LastScope == AddressBookPreferences.AllBooks);
        var lastBookClick = NativeWindowInput.ClickAsync(main, Find<Button>(main, "AddressBookButton"));
        var reopened = await WindowWithTitle("SaarOSS Adressbuch");
        await lastBookClick;
        await WaitUntil(() => Descendants<ComboBox>(reopened).Single(box => AutomationProperties.GetName(box) == "Adressbuchbereich")
            .SelectedItem?.ToString() == "Alle Adressbücher", "Gespeicherte Gesamtansicht wurde nicht erneut geöffnet.");
        Check("Beim erneuten Öffnen wird die zuletzt gewählte Adressbuchansicht wiederhergestellt", true);
        await NativeWindowInput.ClickAsync(reopened, ButtonByText(reopened, "Schließen"));
        await WaitUntil(() => !reopened.IsVisible, "Erneut geöffnetes Adressbuch wurde nicht geschlossen.");
        var account = new AccountConfig { Id = "wpf-konto-senden", Email = "test@absender.example.invalid", DisplayName = "Testkonto" };
        var unrelated = new AccountConfig { Id = "nur-dieses-konto", Email = "anderes@absender.example.invalid", DisplayName = "Anderes Testkonto" };
        var profile = Path.Combine(output, "isoliertes-Profil", "SaarOSS Mail");
        var protectionType = typeof(ProfileBackupService).Assembly.GetType("SaarOSS.Mail.Services.WindowsDraftProtection", throwOnError: true)!;
        var protector = (SaarOSS.Mail.Platform.ILocalDataProtector)Activator.CreateInstance(protectionType, nonPublic: true)!;
        var store = new ProtectedContactStore(profile, protector);
        store.Save(saved with { Contacts = [.. saved.Contacts, privateContact] });
        var composer = new ComposeWindow([account, unrelated], new OutgoingDraft { AccountId = account.Id, ExpectedAccountId = account.Id },
            new OutgoingDraftStore(), new MailService()) { Owner = main };
        composer.Show();
        await Layout(composer);

        var opening = NativeWindowInput.ClickAsync(composer, ButtonByText(composer, "Adressbuch"));
        book = await WindowWithTitle("SaarOSS Adressbuch");
        await opening;
        list = Descendants<DataGrid>(book).Single();
        await WaitUntil(() => list.Items.Count == 3, "Gefilterte Kontaktliste des Absenderkontos ist falsch.");
        Check("Editor blendet das private Adressbuch des anderen Kontos aus", list.Items.Cast<MailContact>().All(item => item.Id != privateContact.Id));
        row = Descendants<DataGridRow>(list).First();
        await NativeWindowInput.ClickAsync(book, Descendants<DataGridCell>(row).First());
        var other = Descendants<DataGridRow>(list).Single(item => item.Item is MailContact contact && contact.Id == second.Id);
        await NativeWindowInput.ClickAsync(book, Descendants<DataGridCell>(other).First(), modifier: 0x11);
        var choosing = NativeWindowInput.ClickAsync(book, ButtonByText(book, "Empfänger auswählen …"));
        var recipient = await WindowWithTitle("SaarOSS Adressbuch – Empfänger kontrollieren");
        await choosing;
        Check("Mehrfachauswahl beginnt in BCC und zeigt die bevorzugte Adresse", Descendants<ComboBox>(recipient)
            .Any(box => box.SelectedItem as string == "BCC (verdeckte Kopie)") && Descendants<ComboBox>(recipient).Any(box => box.SelectedItem as string == first.MainEmail));
        await NativeWindowInput.ClickAsync(recipient, ButtonByText(recipient, "Adressen übernehmen"));
        await WaitUntil(() => !book.IsVisible && Field(composer, "BCC").Text.Contains(second.MainEmail), "BCC wurde nicht übernommen.");
        Check("Bestätigung übernimmt nur BCC und lässt An sowie CC unverändert", Field(composer, "An").Text == "" && Field(composer, "CC").Text == "" &&
            Field(composer, "BCC").Text.Contains(first.MainEmail));
        await NativeWindowInput.ClickAsync(composer, ButtonByText(composer, "Entwurf speichern"));
        await WaitUntil(() => new OutgoingDraftStore().List().Any(draft => draft.Bcc.Contains(first.MainEmail)), "Synthetischer Entwurf fehlt.");
        Check("Geschützter Entwurf enthält die kontrolliert übernommenen Adressen", new OutgoingDraftStore().List().Any(draft => draft.Bcc.Contains(second.MainEmail)));

        var reviewClick = NativeWindowInput.ClickAsync(composer, ButtonByText(composer, "Prüfen & senden"));
        var review = await WaitForDialog<OutgoingReviewWindow>();
        await reviewClick;
        var watcherClick = NativeWindowInput.ClickAsync(review, ButtonByText(review, "Kontakt-Wächter"));
        var watcher = await WindowWithTitle("SaarOSS Kontakt-Wächter");
        await watcherClick;
        Check("Versand-Wächter öffnet lokale Adressvergleiche", Descendants<TextBlock>(watcher).Any(block => block.Text.Contains("Gespeicherte Adresse stimmt überein")));
        SaveImage(watcher, Path.Combine(output, "saaross-kontakt-waechter.png"));
        await NativeWindowInput.ClickAsync(watcher, ButtonByText(watcher, "Schließen"));
        await NativeWindowInput.ClickAsync(review, ButtonByText(review, "Versand abbrechen"));
        await NativeWindowInput.ClickAsync(composer, ButtonByText(composer, "Schließen"));

        void Check(string title, bool result)
        {
            File.AppendAllText(log, $"{(result ? "BESTANDEN" : "FEHLER")}: {title}\n");
            if (!result) throw new InvalidOperationException(title);
        }

        static async Task<Window> WindowWithTitle(string title)
        {
            await WaitUntil(() => Application.Current.Windows.Cast<Window>().Any(window => window.IsVisible && window.Title == title),
                "Fenster nicht geöffnet: " + title);
            var window = Application.Current.Windows.Cast<Window>().Single(item => item.IsVisible && item.Title == title);
            await Layout(window);
            return window;
        }

        static TextBox Field(Window window, string name) =>
            Descendants<TextBox>(window).Single(field => AutomationProperties.GetName(field) == name);
    }
}

