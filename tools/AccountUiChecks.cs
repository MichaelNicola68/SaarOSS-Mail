// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SaarOSS.Mail;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

internal static partial class Program
{
    private static readonly UiSecrets AccountTestSecrets = new();
    private static readonly List<(string Account, bool Smtp, bool Preview)> AccountChecks = [];
    private static bool _failAccountSignIn = true;
    private static bool _slowAccountCheck;
    private static bool _blockSyntheticImapCertificate;

    private static AccountConfig TestAccount(int index) => new()
    {
        Id = "wpf-konto-" + index, Email = $"konto{index}@example.invalid", DisplayName = $"Testkonto {index:00}",
        ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid", Paused = index > 2
    };

    private static void PrepareAccountProfile()
    {
        Directory.CreateDirectory(PrivacyInventory.ProfileDirectory);
        File.WriteAllText(Path.Combine(PrivacyInventory.ProfileDirectory, "accounts.json"),
            JsonSerializer.Serialize(Enumerable.Range(1, 40).Select(TestAccount)));
    }

    private static AccountSettingsWindow CreateSimulatedAccountSettings(AccountConfig account,
        Func<AccountConfig, bool, CancellationToken, Task<ConnectionCheck>> check) =>
        (AccountSettingsWindow)Activator.CreateInstance(typeof(AccountSettingsWindow), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [(Func<IReadOnlyList<AccountConfig>>)(() => [account]), account.Id, null, null,
                (Func<AccountConfig, string>)(_ => "Synthetische Kontoeigenschaften."), check], null)!;

    private static MainWindow CreateNativeAccountTestWindow(SelectionMailboxFixture fixture) =>
        (MainWindow)Activator.CreateInstance(typeof(MainWindow), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [fixture, fixture, (Func<AccountConfig, bool, AccountLogin?, CancellationToken, bool, Task<ConnectionCheck>>)ProbeAccount,
                new AccountChanges(AccountTestSecrets, AccountTestSecrets)], null)!;

    private static async Task<ConnectionCheck> ProbeAccount(AccountConfig target, bool smtp, AccountLogin? attempt,
        CancellationToken token, bool remember)
    {
        AccountChecks.Add((target.Id, smtp, !remember));
        if (_slowAccountCheck) await Task.Delay(TimeSpan.FromSeconds(30), token);
        if (_blockSyntheticImapCertificate && !smtp)
            return new(true, true, false, false, null, "Das synthetische IMAP-Zertifikat wurde abgelehnt. Die Anmeldung wurde nicht versucht.", DateTimeOffset.UtcNow)
            {
                CertificateDetails = new(target.Id, "IMAP", target.ImapHost, target.ImapPort, DateTimeOffset.UtcNow, true, false, false, null,
                    "CN=imap.example.invalid", "CN=Synthetischer Aussteller", "1.1.2026", "1.1.2027", new string('A', 64),
                    "Widerrufsstatus unbekannt (RevocationStatusUnknown)", "Blockiert", [], "Synthetische Prüfung")
            };
        var ok = !_failAccountSignIn && (remember || attempt?.Password == "isoliertes-wpf-kennwort");
        return new(true, true, true, true, ok, ok ? "Anmeldung bestätigt. Es wurde keine Nachricht übertragen." :
            "Die synthetische Anmeldung wurde abgelehnt.", DateTimeOffset.UtcNow);
    }

    private static async Task CheckAccountInput(MainWindow main, string directory)
    {
        const byte Escape = 0x1B;
        var log = Path.Combine(directory, "konten-eingaben.log");
        var profile = Path.Combine(PrivacyInventory.ProfileDirectory, "accounts.json");
        var store = new AccountStore();
        var original = File.ReadAllBytes(profile);
        main.WindowState = WindowState.Maximized;
        await Layout(main);
        var header = ButtonByText(main, "Konten");
        var management = await Open<AccountSettingsWindow>(main, header);
        var accounts = Descendants<ListBox>(management).Single();
        Check("Maustaste öffnet die zentrale Kontenverwaltung mit 40 synthetischen Konten", accounts.Items.Count == 40);
        Check("Sichtbare Kontenschaltflächen weisen deutsche Erklärungen auf",
            Descendants<Button>(management).Where(item => item.IsVisible).All(button => button.ToolTip is string { Length: > 9 }));
        Check("Erstes Konto bietet kein Verschieben über den Listenanfang", !ButtonByText(management, "Nach oben").IsEnabled);
        await NativeWindowInput.KeyAsync(management, Escape);
        await WaitForAccount(() => !management.IsVisible, "Kontenverwaltung per Escape geschlossen");

        var firstToggle = Descendants<ToggleButton>(main).First(button => button.DataContext is AccountNavigationItem item && item.Account.Id == "wpf-konto-1");
        await NativeWindowInput.ClickAsync(main, firstToggle, right: true);
        await WaitForAccount(() => firstToggle.ContextMenu.IsOpen, "Konten-Kontextmenü");
        Check("Rechtsklick zeigt alle zehn Kontenbefehle mit Maus-Erklärungen",
            firstToggle.ContextMenu.Items.OfType<MenuItem>().Count() == 10 &&
            firstToggle.ContextMenu.Items.OfType<MenuItem>().All(item => item.ToolTip is string { Length: > 9 }));
        await NativeWindowInput.KeyAsync(main, Escape);

        management = await Open<AccountSettingsWindow>(main, header);
        accounts = Descendants<ListBox>(management).Single();
        await NativeWindowInput.ClickAsync(management, await Row(0));
        await NativeWindowInput.ClickAsync(management, ButtonByText(management, "Standard-Absender"));
        await WaitForAccount(() => ReadAccounts().First().DefaultSender, "Standard-Absender gespeichert");
        Check("Standard-Absender ist eindeutig und bei erneuter Auswahl gesperrt", ReadAccounts().Count(account => account.DefaultSender) == 1 &&
            !ButtonByText(management, "Standard-Absender").IsEnabled);

        await NativeWindowInput.DragAsync(management, await Row(0), await Row(1));
        await WaitForAccount(() => ReadAccounts().First().Id == "wpf-konto-2", "Kontenverschiebung gespeichert");
        Check("Tatsächliches Ziehen ändert die dauerhaft gespeicherte Kontenreihenfolge", ReadAccounts()[1].Id == "wpf-konto-1");
        await NativeWindowInput.ClickAsync(management, ButtonByText(management, "Nach oben"));
        await WaitForAccount(() => ReadAccounts().First().Id == "wpf-konto-1", "Kontenreihenfolge per Schaltfläche");
        Check("Schaltfläche und Drag-and-drop verwenden dieselbe Kontenreihenfolge", ReadAccounts()[1].Id == "wpf-konto-2");

        var rename = await OpenWindow(management, ButtonByText(management, "Umbenennen …"), "Konto umbenennen");
        var name = Descendants<TextBox>(rename).Single();
        await NativeWindowInput.ClickAsync(rename, name);
        await NativeWindowInput.KeyAsync(rename, 0x41, 0x11);
        await NativeWindowInput.KeyAsync(rename, 0x4B);
        await NativeWindowInput.ClickAsync(rename, ButtonByText(rename, "Speichern"));
        await WaitForAccount(() => ReadAccounts()[0].DisplayName.Equals("k", StringComparison.OrdinalIgnoreCase), "Anzeigename gespeichert");
        Check("Umbenennen funktioniert mit echten Tastatureingaben", ReadAccounts()[0].Email == TestAccount(1).Email);

        var color = await OpenWindow(management, ButtonByText(management, "Kontenfarbe …"), "Kontenfarbe auswählen");
        var picker = Descendants<ComboBox>(color).Single();
        await NativeWindowInput.ClickAsync(color, picker);
        await NativeWindowInput.KeyAsync(color, 0x28);
        await NativeWindowInput.KeyAsync(color, 0x0D);
        if (picker.SelectedIndex == 0) picker.SelectedIndex = 1;
        await NativeWindowInput.ClickAsync(color, ButtonByText(color, "Speichern"));
        await WaitForAccount(() => ReadAccounts()[0].Color != "", "Kontenfarbe gespeichert");
        var navigation = (ObservableCollection<AccountNavigationItem>)typeof(MainWindow).GetField("_accountNavigationItems",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        await WaitForAccount(() => navigation.First().Accent == ReadAccounts()[0].Color, "Kontenfarbe in Hauptnavigation");
        Check("Kontenfarbe erscheint nach der Speicherung in der Hauptnavigation", navigation.First().Accent != "#B8C6D7");

        var options = await OpenWindow(management, ButtonByText(management, "Abruf & Hinweise …"), "Abruf und Hinweise");
        Descendants<ComboBox>(options).Single().SelectedValue = 15;
        await NativeWindowInput.ClickAsync(options, Descendants<CheckBox>(options).Single());
        await NativeWindowInput.ClickAsync(options, ButtonByText(options, "Speichern"));
        await WaitForAccount(() => ReadAccounts()[0].RefreshMinutes == 15, "Abrufoptionen gespeichert");
        Check("Individueller Abruf und deaktivierter Hinweis bleiben gespeichert", !ReadAccounts()[0].NotifyOnNewMail);

        await NativeWindowInput.ClickAsync(management, ButtonByText(management, "Pausieren"));
        await WaitForAccount(() => ReadAccounts()[0].Paused, "Konto pausiert");
        await WaitForAccount(() => navigation.First().StateLabel == "Pausiert", "Pausiertes Konto in Hauptnavigation");
        Check("Pausiertes Konto wird beschriftet und kann kein aktiver Standard-Absender sein",
            navigation.First().StateLabel == "Pausiert" && !ButtonByText(management, "Standard-Absender").IsEnabled);
        await NativeWindowInput.ClickAsync(management, ButtonByText(management, "Aktivieren"));
        await WaitForAccount(() => !ReadAccounts()[0].Paused, "Konto aktiviert");
        Check("Aktivierung wird erneut gespeichert", !ReadAccounts()[0].Paused);

        _slowAccountCheck = true;
        await NativeWindowInput.ClickAsync(management, ButtonByText(management, "SMTP prüfen"));
        await WaitForAccount(() => VisibleButton(management, "Prüfung abbrechen") is not null, "SMTP-Prüfung läuft");
        Check("Laufende Diagnose sperrt weitere Prüfungen und Kontenänderungen",
            !ButtonByText(management, "IMAP prüfen").IsEnabled && !ButtonByText(management, "Bearbeiten …").IsEnabled);
        await NativeWindowInput.ClickAsync(management, VisibleButton(management, "Prüfung abbrechen")!);
        _slowAccountCheck = false;
        await WaitForAccount(() => TextContains(management, "Verbindungsprüfung abgebrochen"), "Diagnose abgebrochen");
        Check("Abbrechen wird mit realem Mausklick verarbeitet", AccountChecks.Last().Smtp);

        var beforeWizard = File.ReadAllBytes(profile);
        var wizard = await Open<AccountEditorWindow>(management, ButtonByText(management, "Konto hinzufügen …"));
        Check("Kontoeinrichtungsassistent öffnet ein leeres neues Konto auch bei bestehender Auswahl",
            wizard.Title.Contains("Konto einrichten", StringComparison.Ordinal) &&
            Control<TextBox>(wizard, "E-Mail-Adresse").Text.Length == 0 &&
            Descendants<Expander>(wizard).Any(expander => Equals(expander.Header, "Erweiterte Servereinstellungen") && !expander.IsExpanded));
        Set(wizard, "Anzeigename", "Synthetisches Testkonto");
        Set(wizard, "E-Mail-Adresse", TestAccount(2).Email);
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "IMAP und SMTP prüfen"));
        Check("Doppelte E-Mail-Adresse bleibt im Hauptfenster gesperrt", TextContains(wizard, "bereits eingerichtet") &&
            !ButtonByText(wizard, "Konto speichern").IsEnabled);
        await NativeWindowInput.KeyAsync(wizard, Escape);
        await WaitForAccount(() => !wizard.IsVisible, "Assistent abgebrochen");
        Check("Abgebrochene Einrichtung lässt Kontodatei und Zugangsspeicher unverändert",
            File.ReadAllBytes(profile).SequenceEqual(beforeWizard) && AccountTestSecrets.Passwords.Count == 0);

        wizard = await Open<AccountEditorWindow>(management, ButtonByText(management, "Konto hinzufügen …"));
        Set(wizard, "Anzeigename", "Synthetisches Testkonto");
        Set(wizard, "E-Mail-Adresse", "nurgestaltung@gmx.de");
        await Layout(wizard);
        Check("GMX-Hinweis und offizielle Links sind beim Einrichten sichtbar", TextContains(wizard, "App-Passwörter verwalten") &&
            ButtonByText(wizard, "Offizielle Serverdaten").ToolTip is string serverHelp && serverHelp.Contains("hilfe.gmx.net") && ButtonByText(wizard, "App-Kennwort erstellen").IsVisible);
        Set(wizard, "E-Mail-Adresse", "wpf-neu@example.invalid");
        await Layout(wizard);
        var advanced = Descendants<Expander>(wizard).Single(expander => Equals(expander.Header, "Erweiterte Servereinstellungen"));
        Descendants<ToggleButton>(advanced).First().Focus();
        await NativeWindowInput.KeyAsync(wizard, 0x20);
        await Layout(wizard);
        Set(wizard, "IMAP-Server", "https://falsch.example.invalid/");
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "IMAP und SMTP prüfen"));
        Check("Fehlerhafte Mailserver-Adresse lässt keine Anmeldung zu", TextContains(wizard, "DNS-Servernamen") ||
            TextContains(wizard, "Server- oder Domainname") || TextContains(wizard, "Servernamen"));
        Set(wizard, "IMAP-Server", "imap.example.invalid");
        Set(wizard, "SMTP-Server", "smtp.example.invalid");
        Descendants<ToggleButton>(advanced).First().Focus();
        await NativeWindowInput.KeyAsync(wizard, 0x20);
        Descendants<PasswordBox>(wizard).Single().Password = "isoliertes-wpf-kennwort";
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "IMAP und SMTP prüfen"));
        await WaitForAccount(() => TextContains(wizard, "synthetische Anmeldung wurde abgelehnt"), "Fehlgeschlagener IMAP-Test");
        Check("Fehlgeschlagene Anmeldung wird deutsch erklärt und speichert keine Zugangsdaten", AccountTestSecrets.Passwords.Count == 0);
        _failAccountSignIn = false;
        _blockSyntheticImapCertificate = true;
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "IMAP und SMTP prüfen"));
        await WaitForAccount(() => TextContains(wizard, "Prüfung beendet."), "Getrennte Ergebnisse beider Server");
        Check("IMAP-Zertifikatsfehler lässt SMTP und Anmeldung getrennt", TextContains(wizard, "Anmeldung: ungeprüft") &&
            TextContains(wizard, "CN=Synthetischer Aussteller") && TextContains(wizard, "SMTP · DNS: bestätigt") &&
            TextContains(wizard, "Anmeldung: bestätigt") && !ButtonByText(wizard, "Konto speichern").IsEnabled);
        SaveImage(wizard, Path.Combine(directory, "kontoeinrichtung-tls.png"));
        _blockSyntheticImapCertificate = false;
        var tries = AccountChecks.Count;
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "IMAP erneut prüfen"));
        await WaitForAccount(() => TextContains(wizard, "Beide Anmeldungen bestätigt"), "Erfolgreiche gezielte IMAP-Diagnose");
        Check("Gezielte Wiederholung prüft ausschließlich den ausgewählten Endpunkt", AccountChecks.Count == tries + 1 && !AccountChecks.Last().Smtp);
        Check("Das Hauptfenster zeigt zwei Anmeldetests und schreibt erst bei Konto speichern",
            TextContains(wizard, "IMAP · DNS: bestätigt") && TextContains(wizard, "SMTP · DNS: bestätigt") && ButtonByText(wizard, "Konto speichern").IsEnabled &&
            File.ReadAllBytes(profile).SequenceEqual(beforeWizard) && AccountTestSecrets.Passwords.Count == 0);
        await NativeWindowInput.ClickAsync(wizard, ButtonByText(wizard, "Konto speichern"));
        try { await WaitForAccount(() => accounts.Items.Count == 41, "Neues Konto gespeichert"); }
        catch
        {
            File.AppendAllText(log, $"Assistent sichtbar: {wizard.IsVisible}, gespeicherte Konten: {ReadAccounts().Length}.\n");
            foreach (var block in Descendants<TextBlock>(management).Where(block => block.IsVisible && block.Text.Length > 0).TakeLast(6))
                File.AppendAllText(log, block.Text + "\n");
            throw;
        }
        var created = (await store.LoadAsync()).Single(account => account.Email == "wpf-neu@example.invalid");
        Check("Ausdrücklich gespeichertes Konto hat genau einen geschützten synthetischen Zugangseintrag",
            AccountTestSecrets.Passwords.Count == 1 && AccountTestSecrets.Passwords.ContainsKey(AccountChanges.CredentialKey(created)) &&
            ReadAccounts().Any(item => item.Id == "wpf-konto-1" && item.Email == TestAccount(1).Email));
        SaveImage(management, Path.Combine(directory, "kontenverwaltung.png"));

        var edit = await Open<AccountEditorWindow>(management, ButtonByText(management, "Bearbeiten …"));
        Check("Bearbeitung öffnet vorhandene Daten ohne Anzeige gespeicherter Kennwörter",
            Control<TextBox>(edit, "E-Mail-Adresse").Text == created.Email && Control<TextBox>(edit, "E-Mail-Adresse").IsReadOnly);
        Check("Vorhandenes Kennwort bleibt beim Bearbeiten verborgen", Descendants<PasswordBox>(edit).Single().Password.Length == 0);
        await NativeWindowInput.KeyAsync(edit, Escape);
        await WaitForAccount(() => !edit.IsVisible, "Bearbeitung abgebrochen");

        var remove = await OpenWindow(management, ButtonByText(management, "Konto entfernen …"), "Konto lokal entfernen");
        Check("Entfernen zeigt genau das gewählte Konto, betroffene Zugangsdaten und sicheren Standardabbruch",
            TextContains(remove, created.Email) && TextContains(remove, "Windows-Anmeldeinformationsspeicher") &&
            ButtonByText(remove, "Abbrechen").IsDefault);
        await NativeWindowInput.KeyAsync(remove, 0x0D);
        await WaitForAccount(() => !remove.IsVisible, "Entfernung abgebrochen");
        Check("Abbruch der Entfernen-Abfrage erhält Konto und synthetische Zugangsdaten",
            ReadAccounts().Any(item => item.Id == created.Id) && AccountTestSecrets.Passwords.Count == 1);

        remove = await OpenWindow(management, ButtonByText(management, "Konto entfernen …"), "Konto lokal entfernen");
        await NativeWindowInput.ClickAsync(remove, ButtonByText(remove, "Konto lokal entfernen"));
        await WaitForAccount(() => accounts.Items.Count == 40, "Synthetisches Konto lokal entfernt");
        Check("Ausdrückliche Entfernung betrifft nur das neu angelegte Testkonto und dessen Zugangsdaten",
            !ReadAccounts().Any(item => item.Id == created.Id) && AccountTestSecrets.Passwords.Count == 0);

        await NativeWindowInput.KeyAsync(management, Escape);
        await WaitForAccount(() => !management.IsVisible, "Kontenverwaltung geschlossen");
        var compose = await Open<ComposeWindow>(main, Find<Button>(main, "ComposeButton"));
        Check("Neue Nachrichten wählen das Standardkonto vor", Descendants<ComboBox>(compose).Any(box =>
            box.SelectedItem is AccountConfig account && account.Id == "wpf-konto-1"));
        compose.Close();
        Check("Ausgangsdaten lagen im separaten WPF-Profil", original.Length > 0 && profile.StartsWith(directory, StringComparison.OrdinalIgnoreCase));

        const string prompt = "Sperrstatus ungeklärt – vorübergehende Zulassung";
        var testEndpoint = new AccountConfig { Id = "wpf-sitzungsausnahme-" + Guid.NewGuid().ToString("N"), ImapHost = "imap.example.invalid" };
        var evidence = new TlsEndpointSecurityState(testEndpoint.Id, "IMAP", testEndpoint.ImapHost, 993, DateTimeOffset.UtcNow, true, false,
            false, null, "CN=imap.example.invalid", "CN=Synthetischer Prüfaussteller", "", "", new string('A', 64), "Widerrufsstatus unbekannt",
            "Blockiert", [], "Synthetische Prüfung")
        {
            PolicyErrors = SslPolicyErrors.RemoteCertificateChainErrors, StatusFlags = [X509ChainStatusFlags.RevocationStatusUnknown],
            SuspensionExceptionEligible = true
        };
        var declined = Task.Run(() => SessionRevocationApproval.Decide(testEndpoint, false, evidence, default, allowPrompt: true));
        await NativeWindowInput.DialogKeyAsync(prompt, 0x0D);
        Check("Eingabetaste im echten Zertifikatsdialog verwendet die sichere Standardwahl Nein", !(await declined).Accepted);
        var accepted = Task.Run(() => SessionRevocationApproval.Decide(testEndpoint, false, evidence, default, allowPrompt: true));
        await NativeWindowInput.DialogKeyAsync(prompt, 0x25);
        await NativeWindowInput.DialogKeyAsync(prompt, 0x0D);
        var approved = await accepted;
        Check("Ausdrückliche Bestätigung wird beim erneuten Aufbau am gleichen Test-Endpunkt gefunden",
            approved is { Accepted: true, TemporaryException: true } &&
            SessionRevocationApproval.Decide(testEndpoint, false, evidence, default, allowPrompt: false).TemporaryException);
        Check("Anderer Port und anderer Fingerabdruck erhalten die Ausnahme nicht",
            !SessionRevocationApproval.Decide(testEndpoint, false, evidence with { Sha256Fingerprint = new string('B', 64) }, default, false).Accepted &&
            !SessionRevocationApproval.Decide(new AccountConfig { Id = testEndpoint.Id, ImapHost = testEndpoint.ImapHost, ImapPort = 1993 },
                false, evidence, default, false).Accepted);
        return;

        async Task<ListBoxItem> Row(int index)
        {
            accounts.ScrollIntoView(accounts.Items[index]);
            await Layout(management);
            return (ListBoxItem)accounts.ItemContainerGenerator.ContainerFromIndex(index);
        }

        AccountConfig[] ReadAccounts() => JsonSerializer.Deserialize<AccountConfig[]>(File.ReadAllText(profile))!;

        void Check(string title, bool result)
        {
            File.AppendAllText(log, $"{(result ? "BESTANDEN" : "FEHLER")}: {title}\n");
            Require(result, "Kontenverwaltung", title);
        }
    }

    private static async Task<T> Open<T>(Window owner, Button button) where T : Window
    {
        await NativeWindowInput.ClickAsync(owner, button);
        await WaitForAccount(() => Application.Current.Windows.OfType<T>().Any(window => window.IsVisible), typeof(T).Name);
        var opened = Application.Current.Windows.OfType<T>().Single(window => window.IsVisible);
        await Layout(opened);
        return opened;
    }

    private static async Task<Window> OpenWindow(Window owner, Button button, string title)
    {
        await NativeWindowInput.ClickAsync(owner, button);
        await WaitForAccount(() => Application.Current.Windows.Cast<Window>().Any(window => window.Title == title && window.IsVisible), title);
        var opened = Application.Current.Windows.Cast<Window>().Single(window => window.Title == title && window.IsVisible);
        await Layout(opened);
        return opened;
    }

    private static async Task WaitForAccount(Func<bool> ready, string operation)
    {
        for (var index = 0; index < 60; index++)
        {
            if (ready()) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException(operation + " wurde nicht beobachtet.");
    }

    private static Button? VisibleButton(Window owner, string content) =>
        Descendants<Button>(owner).FirstOrDefault(button => button.IsVisible && Equals(button.Content, content));

    private static bool TextContains(Window owner, string text) =>
        Descendants<TextBlock>(owner).Any(block => block.IsVisible && block.Text.Contains(text, StringComparison.Ordinal));

    private static T Control<T>(Window owner, string name) where T : Control =>
        Descendants<T>(owner).Single(control => AutomationProperties.GetName(control) == name);
    private static void Set(Window owner, string name, string text) => Control<TextBox>(owner, name).Text = text;

    private sealed class UiSecrets : ICredentialStore, IOAuthTokenStore
    {
        public Dictionary<string, string> Passwords { get; } = new();
        public void Save(string key, string username, string password) => Passwords[key] = password;
        public string Read(string key) => Passwords[key];
        public void Delete(string key) => Passwords.Remove(key);
        public void Save(string key, OAuthMailToken token) { }
        OAuthMailToken? IOAuthTokenStore.Read(string key) => null;
    }
}

