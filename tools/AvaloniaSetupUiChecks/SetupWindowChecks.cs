// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class SetupWindowChecks
{
    internal static int Run(AppearanceMode mode, string output, Func<DesktopProfile, SessionTlsApprovals, IReadOnlyMailTransport> transport,
        Func<Guid, int> verifyProfile, Func<IReadOnlyMailTransport, int> navigationCalls)
    {
        Directory.CreateDirectory(output);
        var id = Guid.NewGuid();
        using (var profile = DesktopProfile.Open(id))
            profile.SaveLayout(new UiLayoutSettings { Appearance = new() { Mode = mode } });
        IReadOnlyMailTransport? activeTransport = null;
        var result = AppBuilder.Configure(() => new DesktopApp(id, (profile, approvals) => activeTransport = transport(profile, approvals))).UseSkia().WithInterFont().With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = OperatingSystem.IsWindows() ? null : "avares://Avalonia.Fonts.Inter/Assets#Inter" })
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime app)
                    throw new InvalidOperationException("Die Avalonia-Desktop-Sitzung fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await ExerciseAsync(app.MainWindow!, mode, output, () => navigationCalls(activeTransport!));
                        app.MainWindow!.Close();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FEHLER · " + error);
                        app.Shutdown(1);
                    }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);

        if (result != 0) return result;
        var stored = verifyProfile(id);
        if (stored != 0)
        {
            Console.Error.WriteLine($"FEHLER · Geschützter Datenerhalt nach Programmende: {stored}");
            return stored;
        }
        File.WriteAllText(Path.Combine(output, $"Profil-{mode}.txt"), id.ToString("N"));
        Passed(mode, "Profil nach Programmende erneut geöffnet. Konto, GMX-Einstellungen und geschütztes Kennwort stimmen. Keine Kennwort-Klartextdatei.");
        return 0;
    }

    private static async Task ExerciseAsync(Window main, AppearanceMode mode, string output, Func<int> navigationCalls)
    {
        var accounts = MainMenuInput.Command(main, "Konten …");
        await ExpectAsync(() => accounts.IsEnabled, "Kontenverwaltung wurde nicht aktiv.");
        Click(main, accounts);
        var accountList = await DialogAsync(main, "SaarOSS Mail · Konten");
        Click(accountList, Button(accountList, "Konto hinzufügen …"));
        var editor = await DialogAsync(accountList, "SaarOSS Mail · Konto einrichten");
        var setup = Button(editor, "Konto einrichten");
        var optionalSmtp = ControlByName<CheckBox>(editor, "SMTP zusätzlich prüfen");
        var settings = ControlByName<Expander>(editor, "Erweiterte Servereinstellungen");
        var displayName = ControlByName<TextBox>(editor, "Name");
        var email = ControlByName<TextBox>(editor, "E-Mail-Adresse");
        var password = ControlByName<TextBox>(editor, "Kennwort oder App-Kennwort");
        Require(setup.IsEnabled && !settings.IsExpanded && optionalSmtp.IsChecked != true,
            "Einrichtungsmodus startet mit eingeklappten Einstellungen und optionalem SMTP aus.");
        Require(!editor.GetVisualDescendants().OfType<Button>().Any(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) is "Nur IMAP prüfen" or "Konto speichern"),
            "Technische Einzelaktionen sind in der Standardansicht ausgeblendet.");
        Capture(editor, output, mode, "Start");

        Type(editor, displayName, "SaarOSS-Pruefkonto");
        Type(editor, email, "avalonia-pruef@web.de");
        await ExpectAsync(() => HasText(editor, "Erkannter Anbieter: WEB.DE"), "Automatische WEB.DE-Erkennung.");
        Type(editor, email, "avalonia-pruef@gmx.de");
        await ExpectAsync(() => HasText(editor, "Erkannter Anbieter: GMX"), "Automatische GMX-Erkennung.");
        Require(Button(editor, "App-Kennwort anlegen …").IsEffectivelyVisible, "Direkter Anbieterhinweis ist sichtbar.");
        Click(editor, Button(editor, "Kennwort anzeigen"));
        Require(password.RevealPassword, "Kennwort kann sichtbar gemacht werden.");
        Press(editor, PhysicalKey.Space);
        Require(!password.RevealPassword, "Kennwort lässt sich per Tastatur verbergen.");
        Type(editor, password, "Nur-Synthetisch-Alpha21");
        Click(editor, setup);
        var approval = await DialogAsync(editor, "SaarOSS Mail · Online-Wechsel bestätigen");
        Click(approval, Button(approval, "Offline bleiben"));
        await ExpectAsync(() => HasText(editor, "Online-Wechsel abgelehnt."), "Ablehnung ist nicht bestätigt.");
        Require(OfflineNetwork.IsOffline && password.Text == "Nur-Synthetisch-Alpha21" && email.Text == "avalonia-pruef@gmx.de",
            "Ablehnung erhält Eingaben und Offline-Modus.");
        Passed(mode, "Einfacher Startdialog, Anbieterwechsel, Kennwort, Tastatureingabe und ausdrücklich verweigerter Online-Wechsel.");

        Click(editor, setup);
        approval = await DialogAsync(editor, "SaarOSS Mail · Online-Wechsel bestätigen");
        Click(approval, Button(approval, "Online gehen und prüfen"));
        var saveDialog = await DialogAsync(editor, "SaarOSS Mail · Konto speichern");
        Require(HasText(saveDialog, "Die IMAP-Anmeldung wurde bestätigt.") &&
            HasText(saveDialog, "SMTP (optional) · Nicht geprüft"), "Einfache Einrichtung prüft ausschließlich IMAP und bietet Speichern an.");
        Require(ControlByName<CheckBox>(saveDialog, "Jetzt erste Nachrichten abrufen").IsChecked != true, "Abruf ist ausdrücklich optional.");
        Click(saveDialog, Button(saveDialog, "Abbrechen"));
        await ExpectAsync(() => setup.IsEnabled, "Speicherabbruch erhält offenen Editor.");
        Passed(mode, "Speichern nach bestätigter IMAP-Anmeldung ohne SMTP-Aufruf erreichbar.");

        Type(editor, password, "Falsch-Synthetisch");
        Click(editor, setup);
        await ExpectAsync(() => setup.IsEnabled && HasText(editor, "App-Kennwort und die IMAP-Freigabe"), "Anmeldeablehnung erklären.");
        Require(!editor.OwnedWindows.Any(window => window.IsVisible), "Falsches Kennwort darf keinen Speicherdialog öffnen.");
        Type(editor, password, "Nur-Synthetisch-Alpha21");
        Type(editor, displayName, "DNS");
        Click(editor, setup);
        await ExpectAsync(() => setup.IsEnabled && HasText(editor, "Servername konnte nicht aufgelöst werden"), "DNS-Fehler verständlich anzeigen.");
        Require(!editor.OwnedWindows.Any(window => window.IsVisible), "DNS-Fehler löst keinen Anschlusswechsel aus.");

        Type(editor, displayName, "Verbindung");
        Click(editor, setup);
        var alternative = await DialogAsync(editor, "SaarOSS Mail · Alternative Verbindung prüfen");
        Require(HasText(alternative, "imap.gmx.net:143") && HasText(alternative, "STARTTLS erforderlich"), "Sichere IMAP-Alternative wird angezeigt.");
        Click(alternative, Button(alternative, "Alternative prüfen"));
        saveDialog = await DialogAsync(editor, "SaarOSS Mail · Konto speichern");
        Require(HasText(saveDialog, "Die IMAP-Anmeldung wurde bestätigt."), "Alternative wurde erfolgreich neu geprüft.");
        Click(saveDialog, Button(saveDialog, "Abbrechen"));
        await ExpectAsync(() => setup.IsEnabled, "Editor nach Alternativprüfung verfügbar.");
        Type(editor, email, "avalonia-pruef@web.de");
        Type(editor, email, "avalonia-pruef@gmx.de");
        Passed(mode, "Falsches Kennwort, DNS-Fehler und ausdrücklich bestätigte verschlüsselte Verbindungsalternative geprüft.");

        Type(editor, displayName, "Zertifikat");
        Click(editor, setup);
        await ExpectAsync(() => setup.IsEnabled && HasText(editor, "Zertifikat abgelehnt, Anmeldung ungeprüft"), "Harten Zertifikatsfehler anzeigen.");
        Require(!editor.OwnedWindows.Any(window => window.IsVisible), "Zertifikatsfehler darf weder Ausnahme noch Alternative anbieten.");
        var details = ControlByName<Expander>(editor, "Technische Verbindungsdetails");
        Require(!details.IsExpanded, "Technische Details bleiben zunächst eingeklappt.");
        Click(editor, details.GetVisualDescendants().OfType<ToggleButton>().First());
        Click(editor, Button(editor, "Vollständige Diagnose öffnen …"));
        var diagnostic = await DialogAsync(editor, "SaarOSS Mail · Verbindungsdiagnose");
        Capture(diagnostic, output, mode, "Zertifikat");
        Click(diagnostic, Button(diagnostic, "Schließen"));
        Click(editor, details.GetVisualDescendants().OfType<ToggleButton>().First());

        Click(editor, settings.GetVisualDescendants().OfType<ToggleButton>().First());
        var manualImap = Button(editor, "IMAP 143 mit STARTTLS prüfen …");
        manualImap.BringIntoView();
        await Task.Delay(100);
        Click(editor, manualImap);
        var manualAlternative = await DialogAsync(editor, "SaarOSS Mail · Alternative Verbindung prüfen");
        Require(HasText(manualAlternative, "imap.gmx.net:143") && HasText(manualAlternative, "STARTTLS erforderlich"),
            "Die bewusst gewählte IMAP-Alternative verwendet verpflichtendes STARTTLS.");
        Click(manualAlternative, Button(manualAlternative, "Alternative prüfen"));
        var imapPort = ControlByName<NumericUpDown>(editor, "IMAP-Port");
        var imapTls = ControlByName<ComboBox>(editor, "IMAP-Verschlüsselung");
        await ExpectAsync(() => setup.IsEnabled && imapPort.Value == 143 && imapTls.SelectedIndex == (int)MailEncryption.StartTls &&
            HasText(editor, "Zertifikat abgelehnt, Anmeldung ungeprüft"), "Auch auf der gewählten Alternative muss der Zertifikatsfehler sperren.");
        Type(editor, email, "avalonia-pruef@web.de");
        Type(editor, email, "avalonia-pruef@gmx.de");
        Require(imapPort.Value == 993 && imapTls.SelectedIndex == (int)MailEncryption.Tls, "Die Standardwerte des Anbieters sind wieder verfügbar.");
        Click(editor, settings.GetVisualDescendants().OfType<ToggleButton>().First());
        Passed(mode, "Manuell gewähltes STARTTLS auf 143 vollständig geprüft. Der simulierte Zertifikatsfehler blieb gesperrt.");

        Type(editor, displayName, "Sperrstatus");
        Click(editor, setup);
        var certificate = await DialogAsync(editor, "SaarOSS Mail · Zertifikatsausnahme bestätigen");
        Capture(certificate, output, mode, "Zertifikatswarnung");
        Require(Button(certificate, "Verbindung ablehnen").IsDefault, "Ablehnen bleibt Standard.");
        Click(certificate, Button(certificate, "Verbindung ablehnen"));
        await ExpectAsync(() => setup.IsEnabled && HasText(editor, "Sperrstatus ungeklärt, Anmeldung ungeprüft"), "Ablehnung erhält Editor und Eingaben.");

        Type(editor, displayName, "Fingerabdruck");
        Click(editor, setup);
        certificate = await DialogAsync(editor, "SaarOSS Mail · Zertifikatsausnahme bestätigen");
        Click(certificate, Button(certificate, "Für diese Sitzung zulassen und prüfen"));
        saveDialog = await DialogAsync(editor, "SaarOSS Mail · Konto speichern");
        Require(HasText(saveDialog, "Die IMAP-Anmeldung wurde mit einer Sitzungsausnahme bestätigt."),
            "Die Zustimmung muss den laufenden Aufbau abschließen, auch wenn der nächste Aufbau einen anderen Fingerabdruck hätte.");
        Click(saveDialog, Button(saveDialog, "Abbrechen"));
        await ExpectAsync(() => setup.IsEnabled, "Einrichtung ist nach Speicherabbruch nicht erneut erreichbar.");
        Click(editor, setup);
        certificate = await DialogAsync(editor, "SaarOSS Mail · Zertifikatsausnahme bestätigen");
        Require(HasText(certificate, new string('E', 64)), "Der geänderte Fingerabdruck muss eine eigene Bestätigung verlangen.");
        Click(certificate, Button(certificate, "Verbindung ablehnen"));
        await ExpectAsync(() => setup.IsEnabled && HasText(editor, "Sperrstatus ungeklärt, Anmeldung ungeprüft"), "Geänderter Fingerabdruck bleibt gesperrt.");
        Require(!editor.OwnedWindows.Any(window => window.IsVisible), "Neues Zertifikat hat keine Zustimmung aus der vorigen Prüfung erhalten.");
        Passed(mode, "Harte Zertifikatsfehler, vollständige Diagnose, sichere Ablehnung und geänderter Fingerabdruck geprüft.");

        Type(editor, displayName, "SMTP fehlgeschlagen");
        optionalSmtp.BringIntoView();
        await Task.Delay(100);
        Click(editor, optionalSmtp);
        Click(editor, setup);
        certificate = await DialogAsync(editor, "SaarOSS Mail · Zertifikatsausnahme bestätigen");
        Click(certificate, Button(certificate, "Für diese Sitzung zulassen und prüfen"));
        saveDialog = await DialogAsync(editor, "SaarOSS Mail · Konto speichern");
        Require(HasText(saveDialog, "Die IMAP-Anmeldung wurde mit einer Sitzungsausnahme bestätigt.") &&
            HasText(saveDialog, "SMTP (optional) · Anmeldung fehlgeschlagen"), "Optionale SMTP-Ablehnung verhindert keine bestätigte IMAP-Einrichtung.");
        Capture(saveDialog, output, mode, "Speicherfreigabe");
        Click(saveDialog, Button(saveDialog, "Abbrechen"));
        await ExpectAsync(() => setup.IsEnabled, "Kontodialog nach verweigertem Speichern.");
        Click(editor, details.GetVisualDescendants().OfType<ToggleButton>().First());
        Click(editor, Button(editor, "Diagnosebericht kopieren"));
        var report = await editor.Clipboard!.TryGetTextAsync();
        Require(report is not null && report.Contains("RevocationStatusUnknown", StringComparison.Ordinal) &&
            !report.Contains("avalonia-pruef", StringComparison.Ordinal) && !report.Contains("gmx", StringComparison.Ordinal) &&
            !report.Contains("private-test-ca", StringComparison.Ordinal), "Kopierter Bericht ist anonymisiert.");

        Click(editor, setup);
        saveDialog = await DialogAsync(editor, "SaarOSS Mail · Konto speichern");
        Click(saveDialog, ControlByName<CheckBox>(saveDialog, "Jetzt erste Nachrichten abrufen"));
        Click(saveDialog, Button(saveDialog, "Konto speichern"));
        await ExpectAsync(() => !accountList.IsVisible && HasText(main, "Synthetische Abrufnachricht"), "Bestätigte Speicherung und erster lesender Abruf.");
        Capture(main, output, mode, "Erster-Abruf");
        Passed(mode, "Sitzungsausnahme bestätigt, optionale SMTP-Ablehnung angezeigt, Diagnose kopiert, Konto gespeichert und erster lesender Testabruf durchgeführt.");

        for (var index = 0; index < 10; index++)
        {
            var fetchAll = MainMenuInput.Command(main, "Alle Konten abrufen");
            await ExpectAsync(() => fetchAll.IsEnabled, "Der vorherige Abruf ist noch nicht abgeschlossen.");
            var before = navigationCalls();
            Click(main, fetchAll);
            await ExpectAsync(() => navigationCalls() > before && fetchAll.IsEnabled && HasText(main, "Synthetische Abrufnachricht"),
                "Wiederholter Abruf fehlgeschlagen.");
            Require(!main.OwnedWindows.Any(window => window.IsVisible) && !HasText(main, "oder Testkennwort fehlen"),
                "Der Abruf hat die bereits bestätigte Verbindung nicht wiederverwendet.");
        }
        foreach (var path in new[] { "Projekt", "INBOX", "Projekt", "INBOX" })
        {
            var folder = main.GetVisualDescendants().OfType<Button>().Single(button =>
                ToolTip.GetTip(button) as string == $"{path} · SMTP fehlgeschlagen");
            folder.BringIntoView();
            await Task.Delay(110);
            Click(main, folder);
            var subject = path == "INBOX" ? "Synthetische Abrufnachricht" : "Synthetische Ordnernachricht";
            await ExpectAsync(() => main.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                text.IsEffectivelyVisible && text.Text == subject), "Ordnerwechsel zeigte die bestätigte Nachricht nicht.");
            var row = main.GetVisualDescendants().OfType<TextBlock>().First(text => text.IsEffectivelyVisible && text.Text == subject);
            Click(main, row);
            await ExpectAsync(() => main.GetVisualDescendants().OfType<TextBox>().Any(box =>
                box.Text == "Synthetischer Nachrichteninhalt aus " + path), "Der Lesebereich konnte den synthetischen Inhalt nicht anzeigen.");
        }
        Passed(mode, "Zehn synthetische IMAP-Abrufe sowie wiederholte Ordner- und Nachrichtenwechsel verwenden dieselbe Sitzungsausnahme.");

        Click(main, accounts);
        accountList = await DialogAsync(main, "SaarOSS Mail · Konten");
        var item = accountList.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "SMTP fehlgeschlagen · avalonia-pruef@gmx.de");
        Click(accountList, item);
        Click(accountList, Button(accountList, "Kontoeigenschaften …"));
        editor = await DialogAsync(accountList, "SaarOSS Mail · Kontoeigenschaften");
        settings = ControlByName<Expander>(editor, "Erweiterte Servereinstellungen");
        Click(editor, settings.GetVisualDescendants().OfType<ToggleButton>().First());
        Click(editor, Button(editor, "Nur IMAP prüfen"));
        await ExpectAsync(() => HasText(editor, "IMAP · Anmeldung bestätigt · Sitzungsausnahme"), "Geschützt gespeicherten Testzugang wieder verwenden.");
        Click(editor, Button(editor, "Abbrechen"));
        Click(accountList, Button(accountList, "Schließen"));
        Passed(mode, "Erneut geöffnetes Konto verwendet seinen geschützten Zugang.");
    }

    private static Button Button(Window window, string name) => ControlByName<Button>(window, name);

    private static T ControlByName<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetName(control) == name);

    private static bool HasText(Window window, string text) => window.GetVisualDescendants().OfType<TextBlock>()
        .Any(block => block.Text?.Contains(text, StringComparison.Ordinal) == true);

    private static async Task<Window> DialogAsync(Window owner, string title)
    {
        await ExpectAsync(() => owner.OwnedWindows.Any(window => window.Title == title && window.IsVisible), $"Dialog fehlt: {title}");
        return owner.OwnedWindows.Single(window => window.Title == title && window.IsVisible);
    }

    internal static async Task ExpectAsync(Func<bool> condition, string message)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition() && !limit.IsCancellationRequested)
            await Task.Delay(35);
        Require(condition(), message);
    }

    internal static void Click(Window window, Control control)
    {
        if (control is MenuItem)
        {
            MainMenuInput.Click(window, control);
            return;
        }

        Dispatcher.UIThread.RunJobs();
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Require(point.HasValue && control.IsEffectivelyVisible && control.IsEffectivelyEnabled,
            $"Zielelement ist nicht sichtbar oder aktiv: {AutomationProperties.GetName(control)}.");
        window.MouseDown(point!.Value, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point.Value, MouseButton.Left, RawInputModifiers.None);
    }

    private static void Type(Window window, TextBox input, string value)
    {
        Click(window, input);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
        window.KeyTextInput(value);
        Require(input.Text == value, $"Eingabe nicht übernommen: {AutomationProperties.GetName(input)}.");
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
    }

    private static void Capture(Window window, string output, AppearanceMode mode, string state)
    {
        using var image = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Avalonia lieferte kein gerendertes Fenster.");
        image.Save(Path.Combine(output, $"Kontoeinrichtung-{mode}-{state}.png"), PngBitmapEncoderOptions.Default);
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Passed(AppearanceMode mode, string result) => Console.WriteLine($"BESTANDEN · {mode} · {result}");
}
