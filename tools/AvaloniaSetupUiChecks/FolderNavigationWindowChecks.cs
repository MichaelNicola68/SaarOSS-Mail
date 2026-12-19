// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class FolderNavigationWindowChecks
{
    private const string First = "11111111111111111111111111111111";
    private const string Second = "22222222222222222222222222222222";

    internal static int Run(AppearanceMode mode, Guid id, bool reopen)
    {
        if (!reopen)
        {
            using var profile = DesktopProfile.Open(id);
            var store = new DesktopAccountStore(profile);
            store.SaveAccounts([Account(First, "Erstes Konto"), Account(Second, "Zweites Konto")]).GetAwaiter().GetResult();
            store.SavePreferences(new(Offline: false));
            profile.SaveLayout(new() { Appearance = new() { Mode = mode } });
        }
        var fixture = new Fixture();
        return AppBuilder.Configure(() => new DesktopApp(id, (_, _) => fixture)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Die Avalonia-Desktop-Sitzung fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await CheckAsync(lifetime.MainWindow!, mode, fixture, reopen);
                        lifetime.MainWindow!.Close();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FEHLER · " + error);
                        lifetime.Shutdown(1);
                    }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static async Task CheckAsync(Window window, AppearanceMode mode, Fixture fixture, bool reopen)
    {
        Expander Section(string name) => window.GetVisualDescendants().OfType<Expander>().Single(item => Equals(item.Header, name));
        Button[] Rows(string name) => Section(name).GetVisualDescendants().OfType<Button>()
            .Where(item => item.Tag is OfflineFolderScope && item.IsEffectivelyVisible).ToArray();
        string[] Paths(string name) => Rows(name).Select(item => ((OfflineFolderScope)item.Tag!).Path).ToArray();
        Button Folder(string path) => Rows("Erstes Konto").Single(item => ((OfflineFolderScope)item.Tag!).Path == path);
        var fetch = MainMenuInput.Command(window, "Alle Konten abrufen");
        await ExpectAsync(() => fetch.IsEnabled, "Abruf nach der Initialisierung nicht verfügbar.");
        Click(window, fetch);
        await ExpectAsync(() => fixture.NavigationCalls >= 2 && fetch.IsEnabled, "Ordner beider Testkonten wurden nicht geladen.");
        await ExpectAsync(() => Paths(reopen ? "Zweites Konto" : "Erstes Konto").Contains("INBOX"), "Posteingang fehlt.");
        var splitter = window.GetVisualDescendants().OfType<GridSplitter>()
            .Single(item => AutomationProperties.GetHelpText(item) == "Breite der Kontennavigation ändern.");
        double Width() => ((Grid)splitter.GetVisualParent()!).ColumnDefinitions[0].ActualWidth;
        if (reopen)
        {
            Require(!Section("Erstes Konto").IsExpanded && Section("Zweites Konto").IsExpanded, "Aufklappzustände gingen verloren.");
            Require(Width() >= 311, "Navigationsbreite wurde nicht wiederhergestellt.");
            await ToggleAsync("Erstes Konto", true);
            await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Projekte/Notizen", "Zeta", "Alpha"]),
                "Gespeicherte persönliche Reihenfolge wurde nicht wiederhergestellt.");
            Passed("Neuer Prozess stellt Reihenfolge, Aufklappzustände und Navigationsbreite wieder her");
            return;
        }
        Require(Section("Erstes Konto").IsExpanded && !Section("Zweites Konto").IsExpanded, "Standard-Aufklappzustand ist falsch.");
        Require(Paths("Erstes Konto").SequenceEqual(["INBOX", "Drafts", "Entwurf", "Sent", "Kopien", "Spam", "Junk", "Alpha", "Projekte/Notizen", "Zeta"]),
            "Systemordner, Duplikate oder persönliche Ordner werden falsch angezeigt.");
        Require(AutomationProperties.GetName(Folder("INBOX"))!.Contains("Posteingang (3)") &&
            Equals(ToolTip.GetTip(Folder("Projekte/Notizen")), "Projekte/Notizen · Erstes Konto") &&
            Section("Erstes Konto").GetVisualParent() is Border { BorderBrush: not null } &&
            Folder("Sent").GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(item => item.Data is not null),
            "Ordnersymbol, Ungelesen-Zähler, Kontenfarbe oder vollständiger Tooltip fehlt.");
        Passed("Zwei Konten, fehlende Systemrollen, Duplikate, Ordnersymbole, Kontenfarbe, Zähler und vollständiger Pfad");

        Folder("Alpha").BringIntoView();
        await Task.Delay(130);
        Click(window, Folder("Alpha"));
        await ExpectAsync(() => fixture.LastPath == "Alpha" && fetch.IsEnabled, "Ordner ließ sich nicht auswählen.");
        await ExpectAsync(() => AutomationProperties.GetName(Folder("Alpha"))!.Contains("ausgewählt"), "Ausgewählter Ordner ist nicht ausgezeichnet.");
        var readsBefore = fixture.NavigationCalls;
        await ChooseAsync("Projekte/Notizen", "In der Anzeige nach oben");
        await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Projekte/Notizen", "Alpha", "Zeta"]),
            "Kontextmenü verschiebt den Ordner nicht.");
        Require(Folder("Zeta").Focus(), "Tastaturfokus auf dem Ordner fehlt.");
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        window.KeyReleaseQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Projekte/Notizen", "Zeta", "Alpha"]),
            "Alt + Pfeil ändert die Reihenfolge nicht.");
        await ChooseAsync("Zeta", "Standardreihenfolge wiederherstellen");
        await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Alpha", "Projekte/Notizen", "Zeta"]),
            "Standardreihenfolge wird nicht wiederhergestellt.");
        await ChooseAsync("Projekte/Notizen", "In der Anzeige nach oben");
        await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Projekte/Notizen", "Alpha", "Zeta"]), "Erneute Sortierung fehlgeschlagen.");
        Require(Folder("Zeta").Focus(), "Tastaturfokus nach Neuaufbau fehlt.");
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        window.KeyReleaseQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        await ExpectAsync(() => Paths("Erstes Konto").TakeLast(3).SequenceEqual(["Projekte/Notizen", "Zeta", "Alpha"]), "Erneute Tastatursortierung fehlgeschlagen.");
        Require(fixture.NavigationCalls == readsBefore && AutomationProperties.GetName(Folder("Alpha"))!.Contains("ausgewählt"),
            "Lokales Umsortieren löste einen Abruf aus oder änderte den aktiven Ordner.");
        Passed("Maus-Kontextmenü, Alt-Tastatursteuerung und Zurücksetzen verändern nur die lokale Anzeige");

        var initialWidth = Width();
        var point = Center(splitter);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(point + new Vector(69, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(point + new Vector(69, 0), MouseButton.Left, RawInputModifiers.None);
        await ExpectAsync(() => Width() >= Math.Max(311, initialWidth + 40), "Splitter reagiert nicht auf Ziehen.");
        await ToggleAsync("Zweites Konto", true);
        await ExpectAsync(() => Paths("Zweites Konto").SequenceEqual(["INBOX", "Trash", "Beta"]), "Ordner des zweiten Kontos fehlen.");
        await ToggleAsync("Erstes Konto", false);
        Passed("Breite mit der Maus geändert und Kontoaufklappzustände unabhängig bedient");

        Point Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        async Task ToggleAsync(string name, bool expand)
        {
            var account = Section(name);
            var toggle = account.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .First(item => item.IsEffectivelyVisible);
            toggle.BringIntoView();
            await Task.Delay(50);
            Click(window, toggle);
            await ExpectAsync(() => Section(name).IsExpanded == expand, "Kontobereich reagiert nicht auf Mausklick.");
        }

        async Task ChooseAsync(string folderName, string action)
        {
            var button = Folder(folderName);
            button.BringIntoView();
            await Task.Delay(50);
            var position = Center(button);
            window.MouseMove(position, RawInputModifiers.None);
            window.MouseDown(position, MouseButton.Right, RawInputModifiers.RightMouseButton);
            window.MouseUp(position, MouseButton.Right, RawInputModifiers.None);
            await ExpectAsync(() => button.ContextMenu!.IsOpen, "Ordner-Kontextmenü öffnet sich nicht.");
            var menu = button.ContextMenu!;
            var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, action));
            Require(item.IsEnabled, "Kontextaktion wurde fälschlich deaktiviert.");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
        }

        void Passed(string label) => Console.WriteLine($"BESTANDEN · {mode} · {label}");
    }

    private static AccountConfig Account(string id, string name) => new()
    {
        Id = id, CredentialRevision = Guid.NewGuid().ToString("N"), DisplayName = name,
        Email = id + "@example.invalid", ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid",
        ImapSecurity = MailEncryption.Tls, SmtpSecurity = MailEncryption.StartTls, ImapPort = 993, SmtpPort = 587,
        Color = "#1769AA"
    };

    private sealed class Fixture : IReadOnlyMailTransport
    {
        internal int NavigationCalls { get; private set; }
        internal string? LastPath { get; private set; }

        public Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> NavigationAsync(
            AccountConfig account, CancellationToken token, CertificateConsentPrompt? prompt = null)
        {
            NavigationCalls++;
            MailboxFolder[] folders = account.Id == First
                ? [F("Spam", MailboxRole.Spam, true), F("Zeta"), F("Kopien", MailboxRole.Sent),
                    F("INBOX", MailboxRole.Inbox), F("Projekte/Notizen"), F("Alpha"), F("Entwurf", MailboxRole.Drafts),
                    F("Sent", MailboxRole.Sent, true), F("Drafts", MailboxRole.Drafts, true), F("Junk", MailboxRole.Spam)]
                : [F("Trash", MailboxRole.Trash), F("Beta"), F("INBOX", MailboxRole.Inbox)];
            IReadOnlyDictionary<string, int?> unread = new Dictionary<string, int?> { ["INBOX"] = 3 };
            return Task.FromResult((folders, unread));
        }

        public Task<ReadOnlyPage> PageAsync(AccountConfig account, string path, MailboxIdentity? expected, uint? olderThan,
            CancellationToken token, CertificateConsentPrompt? prompt = null)
        {
            LastPath = path;
            return Task.FromResult(new ReadOnlyPage(new(account.Id, path, 1), [], null, path == "INBOX" ? 3 : 0));
        }

        public Task<ConnectionCheck> CheckAsync(AccountConfig account, bool smtp, string? password, CancellationToken token,
            bool useStoredLogin = false, CertificateConsentPrompt? prompt = null) => throw new NotSupportedException();

        public Task<OfflineMailBody> ReadAsync(AccountConfig account, MessageIdentity identity, CancellationToken token,
            CertificateConsentPrompt? prompt = null) => throw new NotSupportedException();

        private static MailboxFolder F(string name, MailboxRole role = MailboxRole.Custom, bool primary = false) =>
            new(name, role, true, true) { PreferredForNavigation = primary };
    }
}
