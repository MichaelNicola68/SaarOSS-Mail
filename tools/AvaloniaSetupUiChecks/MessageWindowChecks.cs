// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static partial class MessageWindowChecks
{
    internal static int Run(AppearanceMode mode, bool extended = false, bool full = false, bool replyEditor = false, bool protectionCenter = false, bool preferences = false, string? shellOutput = null, int durationSeconds = 0,
        Guid? cacheProfile = null, bool reopenCache = false)
    {
        var id = cacheProfile ?? Guid.NewGuid();
        var testRoot = Environment.GetEnvironmentVariable("SAAROSS_UI_TEST_ROOT");
        var first = NewAccount("eins");
        var second = NewAccount("zwei");
        var transport = cacheProfile is null
            ? new SimulatedMailbox { ReplyEditor = replyEditor || protectionCenter || shellOutput is not null }
            : new CacheMailbox { NoNetwork = reopenCache };
        using (var profile = DesktopProfile.Open(id, testRoot))
        {
            var store = new DesktopAccountStore(profile);
            if (reopenCache)
            {
                var existing = store.LoadAccounts();
                (first, second) = (existing[0], existing[1]);
            }
            else
            {
                store.SaveAccounts([first, second]).GetAwaiter().GetResult();
                var startup = shellOutput is not null && OperatingSystem.IsWindows();
                var options = new DesktopMailPreferences(Offline: false, ExpandedAccounts: [first.Id, second.Id])
                    { FetchAtStartup = startup, RefreshMinutes = startup ? 60 : 0, MarkReadOnSwitch = cacheProfile is not null };
                Require(!ArchiveWindow.StartupEligible(new(Offline: false), first, 5) &&
                    !ArchiveWindow.StartupEligible(new() { FetchAtStartup = true }, first, 5) &&
                    !ArchiveWindow.StartupEligible(options with { FetchAtStartup = true }, new() { Paused = true, RefreshMinutes = 5 }, 5) &&
                    !ArchiveWindow.StartupEligible(options with { FetchAtStartup = true }, new() { RefreshMinutes = 0 }, 5) &&
                    !ArchiveWindow.StartupEligible(options with { FetchAtStartup = true }, first, 0) &&
                    ArchiveWindow.StartupEligible(options with { FetchAtStartup = true }, new() { RefreshMinutes = 5 }, 0),
                    "Startabruf berücksichtigt Abrufintervall, Pause oder Offline-Modus nicht.");
                Require(store.LoadPreferences().MarkReadOnSwitch, "Bei neuem Profil fehlt das Lesen beim Wechsel.");
                store.SavePreferences(options);
            }
            if (OperatingSystem.IsWindows())
            {
                profile.SaveLayout(new() { WindowWidth = 940, WindowHeight = 680, WindowLeft = -970, WindowTop = 42 });
                Require(profile.LoadLayout() is { WindowWidth: 940, WindowHeight: 680, WindowLeft: -970, WindowTop: 42 },
                    "Kleines Fenster oder Bildschirmposition nach Speichern verändert.");
            }
            profile.SaveLayout(new() { Appearance = new() { Mode = mode } });
            if (replyEditor)
            {
                var drafts = new OutgoingDraftStore(profile);
                var reply = new MailSignature(Guid.NewGuid(), "Antwortsignatur", first.Id, "Synthetische Antwortsignatur");
                var forward = new MailSignature(Guid.NewGuid(), "Weiterleitungssignatur", first.Id, "Synthetische Weiterleitungssignatur");
                drafts.SaveManagedSignature(reply, false);
                drafts.SaveManagedSignature(forward, false);
                drafts.SaveSignatureDefaults(first.Id, new(null, reply.Id, forward.Id));
            }
            try { throw new IOException("geheime-synthetische-Adresse@example.invalid"); }
            catch (IOException error) { profile.RecordCrash("Prüfkennung", error); }
            var crash = File.ReadAllText(Path.Combine(profile.Diagnostics, "letzter-absturz.json"));
            Require(crash.Contains("IOException") && !crash.Contains("geheime") && !crash.Contains(profile.Data),
                "Absturzbericht enthält private Felder oder lässt die Fehlerklasse aus.");
            Console.WriteLine($"BESTANDEN · {mode} · Lokalen Absturzbericht auf private Daten geprüft");
        }
        var result = AppBuilder.Configure(() => new DesktopApp(id, (_, _) => transport, testRoot)).UseSkia().WithInterFont().With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = OperatingSystem.IsWindows() ? null : "avares://Avalonia.Fonts.Inter/Assets#Inter" })
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Die Avalonia-Desktop-Sitzung fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        if (durationSeconds > 0) await ExerciseDurationAsync(lifetime.MainWindow!, transport, durationSeconds);
                        else if (shellOutput is not null)
                        {
                            if (OperatingSystem.IsWindows())
                            {
                                await ExpectAsync(() => transport.AutomaticStarts.Count >= 2 &&
                                    MainMenuInput.Command(lifetime.MainWindow!, "Alle Konten abrufen").IsEnabled, "Startabruf fehlt.");
                                Require(transport.AutomaticStarts.SequenceEqual([first.Id, second.Id]) && transport.Executed.Count == 0,
                                    "Automatischer Startabruf unvollständig, doppelt oder schreibend.");
                            }
                            await ExerciseShellAsync(lifetime.MainWindow!, mode, shellOutput);
                        }
                        else if (cacheProfile is not null) await CheckCachedInboxAsync(lifetime.MainWindow!, (CacheMailbox)transport, first, reopenCache);
                        else if (preferences) await CheckOptionsAsync(lifetime.MainWindow!, transport, first);
                        else if (protectionCenter) await ExerciseProtectionAsync(lifetime.MainWindow!, mode, first, second);
                        else if (replyEditor) await ExerciseRepliesAsync(lifetime.MainWindow!, mode, first);
                        else await ExerciseAsync(lifetime.MainWindow!, mode, transport, first, extended, full);
                        lifetime.MainWindow!.Close();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FEHLER · " + error);
                        lifetime.Shutdown(1);
                    }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
        if (result != 0) return result;
        using (var reopened = DesktopProfile.Open(id, testRoot))
        {
            Require(new DesktopAccountStore(reopened).LoadAccounts().Select(account => account.Id).SequenceEqual([first.Id, second.Id]),
                "Testkonten wurden beim erneuten Öffnen verändert.");
            if (preferences) Require(new DesktopAccountStore(reopened).LoadPreferences() is { MarkReadOnSwitch: true, RefreshMinutes: 10 },
                "Nachrichtenoptionen nach Neustart nicht erhalten.");
            if (preferences && OperatingSystem.IsWindows())
                Require(new DesktopAccountStore(reopened).LoadPreferences().FetchAtStartup, "Startabruf nach Neustart verloren.");
            var saved = reopened.LoadLayout();
            Require(saved.Appearance.Mode == mode, "Gespeichertes Design ging verloren.");
            if (shellOutput is not null) Require(saved.ReaderPosition == "Right", "Lesebereich wurde nicht gespeichert.");
        }
        if (durationSeconds > 0) Console.WriteLine($"PROFIL_OK {durationSeconds}");
        Console.WriteLine($"BESTANDEN · {mode} · Regulär beendet; Profil wieder geöffnet, Konten und Design erhalten");
        return 0;
    }

    private static async Task CheckOptionsAsync(Window root, SimulatedMailbox server, AccountConfig first)
    {
        static T Named<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == name);
        async Task Hit(Control button)
        {
            button.BringIntoView();
            await Task.Delay(130);
            Click(root, button);
        }
        var fetch = MainMenuInput.Command(root, "Alle Konten abrufen");
        await ExpectAsync(() => fetch.IsEnabled, "Synthetischer Abruf fehlt.");
        await Hit(fetch);
        var list = Named<ListBox>(root, "Nachrichtenliste");
        await ExpectAsync(() => fetch.IsEnabled && list.Items.Count >= 6, "Testnachrichten fehlen.");
        await Hit(root.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == "INBOX · eins"));
        TextBlock Subject(int uid) => list.GetVisualDescendants().OfType<TextBlock>().First(b => b.Text == $"Synthetische Nachricht {uid:D3}");
        Task ExpectBody(int uid) => ExpectAsync(() => Named<TextBox>(root, "Nachrichtentext").Text?.Contains($"Synthetischer Nurtext · UID {uid}") == true,
            $"Inhalt von UID {uid} fehlt.");
        await Hit(Subject(1));
        await ExpectBody(1);
        await Hit(Subject(2));
        await ExpectBody(2);
        Require(server.Executed.Count == 0, "Ohne Zustimmung wurde eine Nachricht verändert.");
        await Hit(MainMenuInput.Command(root, "Nachrichtenoptionen …"));
        await ExpectAsync(() => root.OwnedWindows.Any(w => w.IsVisible), "Optionen fehlen.");
        var dialog = root.OwnedWindows.Single(w => w.IsVisible);
        var check = Named<CheckBox>(dialog, "Beim Wechsel als gelesen markieren");
        var interval = Named<ComboBox>(dialog, "Standardintervall");
        Require(check.IsChecked == false && interval.SelectedIndex == 0, "Voreinstellung ist nicht aus.");
        if (OperatingSystem.IsWindows())
        {
            var startup = Named<CheckBox>(dialog, "Startabruf");
            Require(startup.IsChecked == false, "Startabruf muss standardmäßig aus sein.");
            Click(dialog, startup);
        }
        interval.SelectedIndex = 3;
        Click(dialog, check);
        Click(dialog, Named<Button>(dialog, "Übernehmen"));
        await Task.Delay(220);
        await Hit(Subject(3));
        await ExpectBody(3);
        await ExpectAsync(() => server.Executed.Count == 1 && fetch.IsEnabled, "Beim Wechsel wurde die vorige Nachricht nicht markiert.");
        Require(server.Executed[0].Mailbox.AccountId == first.Id && server.Executed[0].Uids.SequenceEqual([2u]), "Falsches Ziel beim Lesestatus.");
        await Hit(Subject(4));
        await ExpectBody(4);
        await ExpectAsync(() => server.Executed.Count == 2 && fetch.IsEnabled, "Beim zweiten Wechsel fehlte die Markierung.");
        Require(server.Executed[1].Uids.SequenceEqual([3u]), "Die neu angeklickte Nachricht wurde zu früh markiert.");
        var filter = Named<ComboBox>(root, "Nachrichtenfilter");
        filter.SelectedIndex = 4;
        await ExpectAsync(() => list.Items.Count == 2, "Gelesen-Filter stimmt nicht.");
        filter.SelectedIndex = 1;
        await ExpectAsync(() => list.Items.Count == 4, "Ungelesen-Filter stimmt nicht.");
        filter.SelectedIndex = 0;
        await Task.Delay(150);
        Click(root, Named<CheckBox>(root, "Alle geladenen Nachrichten markieren"));
        await Hit(Subject(3));
        await Task.Delay(400);
        Require(server.Executed.Count == 2, "Eine Sammelauswahl löste eine automatische Änderung aus.");
        Console.WriteLine("BESTANDEN · Gelesen erst beim Wechsel, jeweils die vorige UID, Filter und Sammelauswahl.");
    }

    private static async Task ExerciseProtectionAsync(Window main, AppearanceMode mode, params AccountConfig[] accounts)
    {
        static T Named<T>(Window root, string title) where T : Control => root.GetVisualDescendants().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == title);
        static async Task<Window> Dialog(Window owner)
        {
            await ExpectAsync(() => owner.OwnedWindows.Any(item => item.IsVisible), "Erwartetes Fenster fehlt.");
            return owner.OwnedWindows.Single(item => item.IsVisible);
        }
        var fetch = MainMenuInput.Command(main, "Alle Konten abrufen");
        await ExpectAsync(() => fetch.IsEnabled, "Synthetischer Abruf fehlt.");
        Click(main, fetch);
        await ExpectAsync(() => main.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text == "Synthetische Nachricht 002" && text.IsEffectivelyVisible), "Keine synthetische Nachricht gefunden.");
        Click(main, main.GetVisualDescendants().OfType<TextBlock>().First(text =>
            text.Text == "Synthetische Nachricht 002" && text.IsEffectivelyVisible));
        var protection = Named<Expander>(main, "SaarOSS Mail-Schutzakte");
        await ExpectAsync(() => protection.Header is TextBlock { Text: { } note } && note.Contains("Abweichende Antwortadresse"),
            "Antwortadresswarnung fehlt in der Schutzakte.");
        Require(!protection.IsExpanded, "Die Warnung wurde nicht bei geschlossener Schutzakte getestet.");
        var bar = Named<Button>(main, "Verbindungsstatus");
        bool Shows(string status) => bar.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == status && x.IsEffectivelyVisible);
        Require(Shows("Empfang · Ungeprüft") && Shows("Versand · Ungeprüft"), "Titelzeile zeigt ungeprüfte Verbindung falsch.");
        Click(main, bar);
        var center = await Dialog(main);
        Require(Named<Expander>(center, "Zertifikatsprüfung").Header is StackPanel certificate &&
            certificate.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text == "Ungeprüft"),
            "Ohne Zertifikatsprüfung muss der Status ungeprüft bleiben.");
        const string privateMarker = "PRIVAT-TEST-ALPHA10";
        foreach (var account in accounts)
        {
            var state = new TlsEndpointSecurityState(account.Id, "IMAP", account.ImapHost, account.ImapPort, DateTimeOffset.Now,
                true, false, false, null, privateMarker, "CN=AVG Web/Mail Shield Root", "01.12.2026", "01.12.2027",
                new string('A',64), "Widerrufsstatus unbekannt", "Blockiert", [privateMarker], "")
            {
                Encryption = account.ImapSecurity,
                PolicyErrors = System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors,
                StatusFlags = [System.Security.Cryptography.X509Certificates.X509ChainStatusFlags.RevocationStatusUnknown],
                SuspensionExceptionEligible = true, LeafCrlDistributionPoints = false, LeafOcspResponder = false,
                ObservedChainLength = 2, ChainEndSha256 = new string('B',64)
            };
            TlsSecurityStatusStore.Record(state with { Port = account.ImapPort + 1 });
            Require(ArchiveWindow.LastCertificate(account, false) == ("Ungeprüft", "Info"), "Falscher Port in der Titelzeile.");
            TlsSecurityStatusStore.Record(state with { Host = "fremd.example.invalid" });
            Require(ArchiveWindow.LastCertificate(account, false) == ("Ungeprüft", "Info"), "Falscher Server in der Titelzeile.");
            TlsSecurityStatusStore.Record(state);
            TlsSecurityStatusStore.Record(state with { Protocol = "SMTP", Port = account.SmtpPort, Host = account.SmtpHost,
                Encryption = account.SmtpSecurity, Accepted = true, TemporaryException = true });
        }
        Click(center, Named<Button>(center, "Anzeige aktualisieren"));
        await ExpectAsync(() => center.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Empfang (IMAP) · Blockiert") &&
            center.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Versand (SMTP) · Nur diese Sitzung"), "Endpunkte nicht getrennt.");
        await ExpectAsync(() => Shows("Empfang · Blockiert") && Shows("Versand · Nur diese Sitzung"), "Titelzeile verwechselt die Protokolle.");
        if (Environment.GetEnvironmentVariable("SAAROSS_QA_TLS_BILDER") is { Length: > 0 } outputMain)
        {
            await Task.Delay(120);
            using var image = main.CaptureRenderedFrame() ?? throw new InvalidOperationException("Hauptfenster fehlt.");
            image.Save(Path.Combine(outputMain, $"Hauptfenster-{mode}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        Click(center, Named<Button>(center, "Anonymisierter Bericht …"));
        var preview = await Dialog(center);
        await ExpectAsync(() => preview.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text?.Contains("RevocationStatusUnknown") == true),
            "Anonymisierte Befunde fehlen.");
        var previewText = string.Join(" ", preview.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        Require(!new[] { privateMarker, "example.invalid", "Web/Mail Shield", new string('A', 64), new string('B', 64) }
            .Any(s => previewText.Contains(s)) && previewText.Contains("Sitzungsausnahme"), "Bericht enthält private Angaben oder verliert die Ausnahme.");
        if (Environment.GetEnvironmentVariable("SAAROSS_QA_TLS_BILDER") is { Length: > 0 } outputpreview)
        {
            await Task.Delay(150);
            using var image = preview.CaptureRenderedFrame() ?? throw new InvalidOperationException("Vorschau fehlt.");
            image.Save(Path.Combine(outputpreview, $"TLS-preview-{mode}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        var reportBody = preview.GetVisualDescendants().OfType<TextBlock>().Single(block =>
            block.Text?.Contains("RevocationStatusUnknown") == true).Text;
        Click(preview, Named<Button>(preview, "Bericht kopieren"));
        await ExpectAsync(() => preview.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Anonymisierter Bericht kopiert."),
            "Kopierbestätigung fehlt.");
        Require(await preview.Clipboard!.TryGetTextAsync() == reportBody, "Vorschau und kopierter Bericht weichen ab.");
        Click(preview, Named<Button>(preview, "Schließen"));
        await ExpectAsync(() => !preview.IsVisible, "Bericht blieb geöffnet.");
        Click(center, Named<Button>(center, "Diagnoseassistent"));
        await ExpectAsync(() => center.GetVisualDescendants().OfType<Button>().Any(b =>
            AutomationProperties.GetName(b) == "Empfangsverbindung prüfen"), "Empfangsdiagnose fehlt.");
        if (Environment.GetEnvironmentVariable("SAAROSS_QA_TLS_BILDER") is { Length: > 0 } outputcenter)
        {
            await Task.Delay(150);
            using var image = center.CaptureRenderedFrame() ?? throw new InvalidOperationException("Vorschau fehlt.");
            image.Save(Path.Combine(outputcenter, $"TLS-center-{mode}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        Click(center, Named<Button>(center, "Versand · SMTP"));
        await ExpectAsync(() => center.GetVisualDescendants().OfType<Button>().Any(b =>
            AutomationProperties.GetName(b) == "Versandverbindung prüfen"), "Versanddiagnose fehlt.");
        Require(!center.GetVisualDescendants().OfType<Expander>().Any(e =>
            AutomationProperties.GetName(e) == "Technische Einzelheiten" && e.IsExpanded), "Technische Details unerwartet geöffnet.");
        // Gegenprobe mit Sitzungsausnahme nur für IMAP und abgewiesenem SMTP.
        foreach (var account in accounts)
        {
            var receiving = TlsSecurityStatusStore.Get(account.Id, "IMAP")!;
            var sending = TlsSecurityStatusStore.Get(account.Id, "SMTP")!;
            TlsSecurityStatusStore.Record(receiving with { Accepted = true, TemporaryException = true });
            TlsSecurityStatusStore.Record(sending with { Accepted = false, TemporaryException = false });
        }
        Click(center, Named<Button>(center, "Anzeige aktualisieren"));
        await ExpectAsync(() => Shows("Empfang · Nur diese Sitzung") && Shows("Versand · Blockiert"), "IMAP-Ausnahme hat den Versand beeinflusst.");
        if (Environment.GetEnvironmentVariable("SAAROSS_QA_TLS_BILDER") is { Length: > 0 } outputStatus)
        {
            await Task.Delay(150);
            using var frame = main.CaptureRenderedFrame() ?? throw new InvalidOperationException("Statusbild fehlt.");
            frame.Save(Path.Combine(outputStatus, $"Status-{mode}.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        }
        foreach (var account in accounts) TlsSecurityStatusStore.Forget(account.Id);
        Click(center, Named<Button>(center, "Assistent schließen"));
        await ExpectAsync(() => Shows("Empfang · Ungeprüft") && Shows("Versand · Ungeprüft"), "Veralteter Zertifikatsstatus blieb stehen.");
        await Task.Delay(150);
        var section = Named<Expander>(center, "Link-Wächter");
        section.BringIntoView();
        await Task.Delay(150);
        Click(center, section.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First());
        var link = Named<Button>(center, "Link-Wächter öffnen");
        await ExpectAsync(() => link.IsEffectivelyVisible, "Einklappbarer Link-Wächter wurde nicht geöffnet.");
        link.BringIntoView();
        await Task.Delay(100);
        Click(center, link);
        var links = await Dialog(center);
        Require(Named<TextBox>(links, "Vollständige Zieladresse").Text == SimulatedMailbox.ReplyUrl,
            "Der Link-Wächter zeigt das ursprüngliche HTML-Ziel nicht vollständig.");
        links.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        if (links.IsVisible) links.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await ExpectAsync(() => !links.IsVisible, "Link-Wächter ließ sich mit Escape nicht schließen.");
        center.Close();
        Click(main, MainMenuInput.Command(main, "Datenschutz-Zentrum"));
        var privacy = await Dialog(main);
        await ExpectAsync(() => privacy.GetVisualDescendants().OfType<TextBlock>()
            .Any(item => item.Text?.StartsWith("Kennwörter und OAuth-Zugänge") == true), "Die Speicherübersicht wurde nicht dargestellt.");
        Require(Named<ComboBox>(privacy, "Automatische Programmsperre").IsEnabled == false,
            "Im Testprozess ohne Systemauthentifizierungsmodul muss die Leerlaufsperre gesperrt bleiben.");
        Click(privacy, Named<Button>(privacy, "Diagnosebericht …"));
        var diagnostics = await Dialog(privacy);
        Require(diagnostics.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text?.Contains("IOException") == true) &&
            diagnostics.GetVisualDescendants().OfType<TextBlock>().All(item => item.Text?.Contains("geheime") != true),
            "Der bereinigte lokale Bericht zeigt falsche Angaben.");
        diagnostics.Close();
        privacy.Close();
        Console.WriteLine($"BESTANDEN · {mode} · Geschlossene Schutzakte, Sicherheitszentrum, vollständiges Linkziel, Datenschutz und anonymisierte Diagnose per Maus und Escape.");
    }

    private static async Task ExerciseRepliesAsync(Window main, AppearanceMode mode, AccountConfig first)
    {
        static T Named<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == name);
        var fetch = MainMenuInput.Command(main, "Alle Konten abrufen");
        await ExpectAsync(() => fetch.IsEnabled, "Synthetischer Abruf ist nicht verfügbar.");
        Click(main, fetch);
        await ExpectAsync(() => main.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text == "Synthetische Nachricht 002" && text.IsEffectivelyVisible), "Keine synthetische Nachricht gefunden.");
        var inbox = main.GetVisualDescendants().OfType<Button>().First(button => ToolTip.GetTip(button) as string == "INBOX · eins");
        inbox.BringIntoView();
        await Task.Delay(120);
        Click(main, inbox);
        await Task.Delay(180);
        Click(main, main.GetVisualDescendants().OfType<TextBlock>().First(text =>
            text.Text == "Synthetische Nachricht 002" && text.IsEffectivelyVisible));
        var replyButton = Named<Button>(main, "Antworten");
        await ExpectAsync(() => replyButton.IsEnabled, "Antwort kann nicht geöffnet werden.");
        foreach (var (action, all, forward) in new[] { ("Antworten", false, false), ("Allen antworten", true, false), ("Weiterleiten", false, true) })
        {
            Click(main, Named<Button>(main, action));
            await ExpectAsync(() => main.OwnedWindows.Any(window => window.IsVisible), "Editor fehlt.");
            var editor = main.OwnedWindows.Single(window => window.IsVisible);
            var to = Named<TextBox>(editor, "Empfänger");
            var subject = Named<TextBox>(editor, "Betreff");
            var body = Named<TextBox>(editor, "Nachrichtentext");
            var quote = Named<Expander>(editor, "Ursprüngliche Nachricht");
            var hint = forward ? "Weiterleitungssignatur" : "Antwortsignatur";
            await ExpectAsync(() => body.IsFocused && body.CaretIndex == 0 && body.Text is null or "",
                "Der Schreibcursor steht nicht am Anfang des neuen Texts.");
            await ExpectAsync(() => editor.GetVisualDescendants().OfType<TextBlock>().Any(item =>
                item.Text == "Signatur unter dem neuen Text · " + hint), "Automatische Signaturzuordnung fehlt.");
            Require(!quote.IsExpanded && Named<ComboBox>(editor, "Absenderkonto").SelectedItem?.ToString()?.Contains(first.Email) == true &&
                subject.Text?.StartsWith(forward ? "Fwd:" : "Re:", StringComparison.Ordinal) == true &&
                to.Text == (forward ? "" : all ? "antwort@example.invalid; sichtbar@example.invalid" : "antwort@example.invalid") &&
                Named<TextBox>(editor, "CC").Text == (all ? "kopie@example.invalid" : "") &&
                string.IsNullOrEmpty(Named<TextBox>(editor, "BCC").Text), "Konto, Betreff, sichtbare Adressen oder BCC stimmen nicht.");
            var sizeHint = editor.GetVisualDescendants().OfType<Expander>().Single(item => item.Header?.ToString()?.StartsWith(
                forward ? "Anhänge zur Weiterleitung" : "Anhänge (", StringComparison.Ordinal) == true);
            Require(sizeHint.Header?.ToString()?.EndsWith("(0)", StringComparison.Ordinal) == true, "Ein Originalanhang wurde unerwartet übernommen.");
            editor.KeyTextInput("Neuer Text");
            Require(body.Text == "Neuer Text", "Tastatureingabe ging nicht in den neuen Text.");
            Click(editor, quote);
            var original = Named<TextBox>(editor, "Ursprünglicher Nachrichteninhalt");
            await ExpectAsync(() => original.IsEffectivelyVisible && original.IsReadOnly &&
                original.Text?.Contains("Letzte Zeile im Original", StringComparison.Ordinal) == true, "Langes Zitat ist nicht vollständig erreichbar.");
            Click(editor, Named<Button>(editor, "Linkziele prüfen …"));
            await ExpectAsync(() => editor.OwnedWindows.Any(window => window.IsVisible), "Lokale Linkprüfung fehlt.");
            var links = editor.OwnedWindows.Single(window => window.IsVisible);
            Require(Named<TextBox>(links, "Vollständige Zieladresse").Text == SimulatedMailbox.ReplyUrl,
                "Ursprüngliches HTML-Linkziel wird nicht vollständig angezeigt.");
            links.Close();
            editor.Width = 490;
            editor.Height = 590;
            await ExpectAsync(() => editor.Bounds.Width <= 491 && editor.Bounds.Height <= 591 && body.Bounds.Height > 12 &&
                new Control[] { to, subject }.All(input => input.TranslatePoint(default, editor) is { } origin &&
                    origin.Y >= 0 && origin.Y + input.Bounds.Height <= editor.Bounds.Height), "Schreibfeld oder Kopfzeile ist bei kleinem Fenster abgeschnitten.");
            var quoteHeader = quote.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First();
            Click(editor, quoteHeader);
            Require(!quote.IsExpanded && original.Text?.Contains("Letzte Zeile im Original", StringComparison.Ordinal) == true && body.Text == "Neuer Text",
                "Einklappen verändert den Nachrichtentext oder das Zitat.");
            editor.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            editor.KeyReleaseQwerty(PhysicalKey.S, RawInputModifiers.Control);
            await ExpectAsync(() => editor.GetVisualDescendants().OfType<TextBlock>().Any(text =>
                text.Text == "Entwurf verschlüsselt gespeichert."), "Entwurf konnte nicht mit Zitat gesichert werden.");
            editor.Close();
            Console.WriteLine($"BESTANDEN · {mode} · {action}, Cursor, Adressen, Signatur, Anlagen, langes HTML-Zitat, Linkziel, Fenstergröße, Strg+S");
        }
    }

    private static AccountConfig NewAccount(string name) => new()
    {
        Id = Guid.NewGuid().ToString("N"), CredentialRevision = Guid.NewGuid().ToString("N"),
        DisplayName = name, Email = name + "@example.invalid", ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid",
        ImapSecurity = MailEncryption.Tls, SmtpSecurity = MailEncryption.StartTls, ImapPort = 993, SmtpPort = 587
    };

    private static async Task ExerciseAsync(Window window, AppearanceMode mode, SimulatedMailbox transport, AccountConfig first, bool extended, bool full)
    {
        await ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Abruf nicht verfügbar.");
        Require(!Button("Als gelesen markieren").IsEnabled, "Aktion ohne Auswahl war aktiv.");
        Click(window, MainMenuInput.Command(window, "Alle Konten abrufen"));
        await ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled && CountRows() >= 4, "Nachrichtenliste blieb leer.");
        for (var index = 0; index < 24; index++)
        {
            var subjects = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.Text?.StartsWith("Synthetische Nachricht") == true && text.IsEffectivelyVisible && text.Bounds.Width > 0).Take(4).ToArray();
            Click(window, subjects[index % subjects.Length]);
            var search = window.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == "Nachrichten durchsuchen");
            search.Text = index % 2 == 0 ? "kein Treffer" : "";
            Click(window, Button("Suchen"));
            if (index % 2 == 0)
            {
                Require(!Button("Als gelesen markieren").IsEnabled, "Ausgeblendete Nachricht blieb auswählbar.");
                search.Text = "";
                Click(window, Button("Suchen"));
            }
            await ExpectAsync(() => CountRows() >= 4, "Nachrichtenliste ist nach Listenwechsel leer.");
        }
        Console.WriteLine($"BESTANDEN · {mode} · 24 schnelle Lese- und Listenwechsel mit überholten Abfragen");
        var folder = window.GetVisualDescendants().OfType<Button>().First(button =>
            ToolTip.GetTip(button) as string == "INBOX · eins");
        folder.BringIntoView();
        await Task.Delay(150);
        Click(window, folder);
        await ExpectAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text == "0 ausgewählt · 6 auf dieser Seite"), "Ordnerwechsel zeigte nicht genau sechs Nachrichten.");
        await Task.Delay(150);
        var summary = window.GetVisualDescendants().OfType<TextBlock>()
            .First(text => text.Text == "Synthetische Nachricht 001" && text.IsEffectivelyVisible && text.Bounds.Width > 0);
        Click(window, summary);
        Click(window, Button("Als gelesen markieren"));
        await ExpectAsync(() => transport.Executed.Count == 1 && MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Einzelaktion wurde nicht beendet.");
        Require(transport.Executed[0].Mailbox.AccountId == first.Id && transport.Executed[0].Uids.SequenceEqual([1u]),
            "Einzelaktion erhielt eine falsche Nachricht.");
        Require(window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "★"), "Bestätigter Gelesenstatus fehlt.");
        Console.WriteLine($"BESTANDEN · {mode} · Normaler Mausklick erlaubt Einzelaktion und erneute Statusanzeige");

        await Task.Delay(150);
        var current = window.GetVisualDescendants().OfType<TextBlock>()
            .First(text => text.Text == "Synthetische Nachricht 002" && text.IsEffectivelyVisible && text.Bounds.Width > 0);
        Click(window, current);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
        await ExpectAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text == "6 ausgewählt · 6 auf dieser Seite"), "Strg+A markierte die sechs geladenen Nachrichten nicht.");
        Click(window, Button("Kennzeichnen"));
        await ExpectAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible), "Sammelbestätigung fehlt.");
        var confirmation = window.OwnedWindows.Single(dialog => dialog.IsVisible);
        Require(confirmation.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "6 Nachrichten sind betroffen."),
            "Sammelbestätigung nennt die falsche Anzahl.");
        Click(confirmation, confirmation.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Aktion bestätigen"));
        await ExpectAsync(() => transport.Executed.Count == 2 && MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Sammeländerung wurde nicht beendet.");
        Require(transport.Executed[1].Uids.SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u]), "Sammelaktion erhielt eine falsche Auswahl.");
        Console.WriteLine($"BESTANDEN · {mode} · Strg+A und Sammelbestätigung liefern genau sechs UIDs");

        if (!extended) return;
        var blockedRead = transport.BlockNextRead();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single();
        var selected = (list.SelectedItem as OfflineMailHeader)?.Summary.Subject;
        var other = window.GetVisualDescendants().OfType<TextBlock>().First(text => text.IsEffectivelyVisible &&
            text.Text?.StartsWith("Synthetische Nachricht") == true && text.Text != selected && text.Bounds.Width > 0);
        Click(window, other);
        await blockedRead.WaitAsync(TimeSpan.FromSeconds(5));
        var cancelledBefore = transport.CancelledReads;
        for (var index = 0; index < 8; index++)
        {
            var path = index % 2 == 0 ? "Trash · zwei" : "INBOX · eins";
            var navigation = window.GetVisualDescendants().OfType<Button>().First(button =>
                ToolTip.GetTip(button) as string == path);
            navigation.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            Click(window, navigation);
        }
        await ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled && CountRows() >= 4, "Die letzte Ordneransicht wurde nicht wiederhergestellt.");
        await ExpectAsync(() => transport.CancelledReads > cancelledBefore, "Beim Wechsel lief der gezielt blockierte Lesevorgang weiter.");
        Console.WriteLine($"BESTANDEN · {mode} · Schnelle Wechsel zwischen Konten und Ordnern brechen überholte Lesevorgänge ab");

        var trash = window.GetVisualDescendants().OfType<Button>().First(button => ToolTip.GetTip(button) as string == "Trash · zwei");
        trash.BringIntoView();
        await Task.Delay(150);
        Click(window, trash);
        await ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled && CountRows() == 0, "Papierkorb wurde nicht geöffnet.");
        Click(window, MainMenuInput.Command(window, "Papierkorb leeren …"));
        await ExpectAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible), "Papierkorb-Bestätigung fehlt.");
        var permanent = window.OwnedWindows.Single(dialog => dialog.IsVisible);
        var approve = permanent.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "Endgültig löschen");
        Require(!approve.IsEnabled && permanent.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "2 Nachrichten sind betroffen."),
            "Die Sicherheitsabfrage muss die vollständige Ordneranzahl zeigen und anfangs gesperrt sein.");
        Click(permanent, permanent.GetVisualDescendants().OfType<CheckBox>().Single());
        Require(approve.IsEnabled, "Zusätzliche Bestätigung aktiviert die gezielte Löschung nicht.");
        Click(permanent, permanent.GetVisualDescendants().OfType<Button>().Single(button => button.IsCancel));
        await ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Papierkorb-Aktion wurde nicht abgebrochen.");
        Require(transport.PurgeCalls == 0, "Abbrechen löste trotzdem eine permanente Löschung aus.");
        Console.WriteLine($"BESTANDEN · {mode} · Papierkorb zeigt auch ungeladene Nachrichten, verlangt Zusatzbestätigung und erlaubt sicheren Abbruch");
        if (full) await ExerciseRemainingAsync(window, mode, transport, first);

        Button Button(string name) => window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == name);
        int CountRows() => window.GetVisualDescendants().OfType<TextBlock>().Count(text =>
            text.Text?.StartsWith("Synthetische Nachricht") == true && text.IsEffectivelyVisible);
    }

    private partial class SimulatedMailbox : IReadOnlyMailTransport, ILiveMailboxActions
    {
        internal bool ReplyEditor { get; init; }
        internal bool FailNextNavigation { get; set; }
        internal int Failures { get; private set; }
        internal HashSet<string> CompletedAccounts { get; } = [];
        internal static readonly string ReplyUrl = "https://links.example.invalid/" + new string('a', 1000);
        private readonly HashSet<MessageIdentity> _read = [];
        public void SetSeen(string account, string path, IEnumerable<uint> uids)
        {
            foreach (var uid in uids) _read.Add(new(new(account, path, 13), uid));
        }
        public int? JunkStatus { get; set; }
        public List<MailboxSnapshot> Executed { get; } = [];
        public int CancelledReads { get; private set; }
        public int PurgeCalls { get; private set; }
        private static readonly LiveMailboxSupport Support = new(true, true, true, TrashPurgeSupport.Available);

        public Task<ConnectionCheck> CheckAsync(AccountConfig account, bool smtp, string? password, CancellationToken token,
            bool useStoredLogin = false, CertificateConsentPrompt? prompt = null) =>
            throw new InvalidOperationException("Eine Kontoprüfung war für dieses Prüfszenario nicht vorgesehen.");

        public List<string> AutomaticStarts { get; } = [];
        public int NetworkCalls { get; private set; }
        protected virtual void CheckNetwork() => NetworkCalls++;
        public Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> NavigationAsync(AccountConfig account, CancellationToken token,
            CertificateConsentPrompt? prompt = null)
        {
            CheckNetwork();
            if (FailNextNavigation)
            {
                FailNextNavigation = false;
                Failures++;
                throw new MailboxRequestException("Simulierter Verbindungsabbruch.");
            }
            if (prompt is null) AutomaticStarts.Add(account.Id);
            return Task.FromResult<(MailboxFolder[], IReadOnlyDictionary<string, int?>)>(
                (Folders, Folders.ToDictionary(folder => folder.Path, folder => folder.Path == "Junk" && JunkStatus.HasValue ? JunkStatus : (int?)DisplayUnread(account.Id, folder.Path))));
        }

        public async Task<ReadOnlyPage> PageAsync(AccountConfig account, string path, MailboxIdentity? expected, uint? olderThan, CancellationToken token,
            CertificateConsentPrompt? prompt = null)
        {
            CheckNetwork();
            await Task.Delay(FetchDelay, token);
            var identity = new MailboxIdentity(account.Id, path, 13);
            var ids = State(account.Id, path).OrderDescending().Where(uid => !olderThan.HasValue || uid < olderThan.Value).ToArray();
            var rows = ids.Take(PageSize).Select(number => new MailSummary
            {
                AccountId = account.Id, AccountName = account.DisplayName, FolderPath = path, UidValidity = identity.Validity, Uid = number,
                Subject = $"Synthetische Nachricht {number:D3}", Sender = "Prüfkontakt", SenderAddress = "pruefung@example.invalid",
                LiveTo = ReplyEditor ? [account.Email, "sichtbar@example.invalid"] : null,
                LiveCc = ReplyEditor ? ["kopie@example.invalid"] : null, AttachmentNames = ReplyEditor ? ["Original.pdf"] : [],
                Date = DateTimeOffset.UnixEpoch.AddDays(20000).AddMinutes(-number), IsRead = _read.Contains(new(identity, number)),
                IsFlagged = _flagged.Contains(new(identity, number)), OverviewConfirmed = true
            }).ToArray();
            CompletedAccounts.Add(account.Id);
            return new(identity, rows, ids.Length > rows.Length ? rows[^1].Uid : null, path == "Junk" ? null : DisplayUnread(account.Id, path)) { Actions = Support };
        }

        public async Task<OfflineMailBody> ReadAsync(AccountConfig account, MessageIdentity identity, CancellationToken token, CertificateConsentPrompt? prompt = null)
        {
            CheckNetwork();
            try
            {
                if (_blockNextRead is { } blocked)
                {
                    _blockNextRead = null;
                    blocked.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                else await Task.Delay(100, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                CancelledReads++;
                throw;
            }
            if (ReplyEditor)
                return new(new(string.Concat(Enumerable.Repeat("Synthetischer HTML-Inhalt\n", 500)) + "Letzte Zeile im Original",
                    true, true, [new("Vollständige Adresse", ReplyUrl)]),
                    new("pruefung@example.invalid", "antwort@example.invalid", true, ""));
            return new(new($"Synthetischer Nurtext · UID {identity.Uid}", true), null);
        }

        public Task<IReadOnlyDictionary<string, int?>> RefreshUnreadAsync(AccountConfig account, string[] paths, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, int?>>(paths.ToDictionary(path => path, path =>
                (int?)DisplayUnread(account.Id, path)));

        public Task<LiveMailboxSupport> InspectMailboxActionsAsync(AccountConfig account, MailboxIdentity expected, CancellationToken token) =>
            Task.FromResult(Support);

        public Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, MailboxIdentity expected,
            MailboxRole? expectedRole, bool unreadOnly, CancellationToken token) =>
            Task.FromResult(new MailboxSnapshot(expected,
                expectedRole == MailboxRole.Trash && !FullTest ? [72u, 82u] :
                State(expected.AccountId, expected.Path).Where(uid => !unreadOnly || !_read.Contains(new(expected, uid)))));

        public Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role, CancellationToken cancellationToken) =>
            Task.FromResult(new MailboxTarget(path!, 13, account.Id, role));

        public Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot, MailboxAction action,
            MailboxTarget? target = null, IProgress<int>? progress = null, ICollection<MoveReceipt>? receipts = null,
            CancellationToken token = default, MailboxRole? expectedSource = null)
        {
            Executed.Add(snapshot);
            return Task.FromResult(Apply(snapshot, action, target, receipts));
        }

        public Task<MailboxBatchResult> PurgeTrashAsync(AccountConfig account, TrashPurgeApproval approval,
            IProgress<int>? progress, CancellationToken token)
        {
            PurgeCalls++;
            var snapshot = approval.TakeSnapshot();
            var selected = State(account.Id, snapshot.Mailbox.Path);
            var count = snapshot.Uids.Count;
            foreach (var uid in snapshot.Uids) selected.Remove(uid);
            return Task.FromResult(new MailboxBatchResult(count, count));
        }
    }
}

