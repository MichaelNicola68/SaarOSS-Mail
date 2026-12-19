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
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class ContactWindowChecks
{
    internal static int Run(AppearanceMode mode, string output, bool messageColumns = false)
    {
        Directory.CreateDirectory(output);
        var id = Guid.NewGuid();
        string configuration;
        using (var profile = DesktopProfile.Open(id))
        {
            profile.SaveLayout(new() { Appearance = new() { Mode = mode } });
            configuration = profile.Configuration;
        }
        return AppBuilder.Configure(() => new DesktopApp(id)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Avalonia-Testoberfläche fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        if (messageColumns) await CheckColumnsAsync(lifetime.MainWindow!, configuration);
                        else await CheckAsync(lifetime.MainWindow!, mode, output);
                        lifetime.Shutdown(0);
                    }
                    catch (Exception error) { Console.Error.WriteLine("FEHLER · " + error); lifetime.Shutdown(1); }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    private static async Task CheckColumnsAsync(Window main, string configuration)
    {
        await ExpectAsync(() => Control<Button>(main, "Neue Nachricht").IsEnabled, "Hauptfenster wurde nicht vollständig geladen.");
        Click(main, MainMenuInput.Command(main, "Nachrichtenspalten …"));
        var dialog = await DialogAsync(main, "Nachrichtenspalten");
        Click(dialog, Control<CheckBox>(dialog, "Absender"));
        Control<NumericUpDown>(dialog, "Position Status").Value = 2;
        var position = Control<NumericUpDown>(dialog, "Position Betreff");
        var width = Control<NumericUpDown>(dialog, "Breite Betreff");
        position.Value = 1;
        width.Value = 200;
        Click(dialog, Control<Button>(dialog, "Spalten übernehmen"));
        Grid Header() => (Grid)Control<Button>(main, "Betreff").Parent!;
        await ExpectAsync(() => !main.GetVisualDescendants().OfType<Button>().Any(item => AutomationProperties.GetName(item) == "Absender") &&
            Grid.GetColumn(Control<Button>(main, "Betreff")) == 1 && Header().ColumnDefinitions[1].Width.Value == 200,
            "Spaltensichtbarkeit, Spaltenposition oder Spaltenbreite wurden nicht übernommen.");
        UiLayoutSettings? Stored() => JsonSerializer.Deserialize<UiLayoutSettings>(File.ReadAllText(Path.Combine(configuration, "ansicht.json")));
        var storedNumeric = Stored();
        Require(storedNumeric?.TableColumns.FirstOrDefault(item => item.Column == MessageColumn.Subject) is { DisplayIndex: 1, Width: 200 } &&
            !storedNumeric.TableColumns.Any(item => item.Column == MessageColumn.Sender), "Spalteneinstellungen fehlen im Testprofil.");
        Console.WriteLine("BESTANDEN · Absender ausblenden, Betreff an Position eins setzen, Breite numerisch ändern und lokal speichern");
        var grip = Control<Thumb>(main, "Breite ändern · Betreff");
        Dispatcher.UIThread.RunJobs();
        var origin = grip.TranslatePoint(new Point(grip.Bounds.Width / 2, grip.Bounds.Height / 2), main)!.Value;
        var route = new List<string>();
        main.AddHandler(InputElement.PointerPressedEvent, (_, e) => route.Add($"Klick auf {e.Source?.GetType().Name}"),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        grip.DragStarted += (_, _) => route.Add("Ziehen begonnen");
        grip.DragDelta += (_, e) => route.Add($"Ziehen um {e.Vector.X} Pixel");
        grip.DragCompleted += (_, _) => route.Add("Ziehen beendet");
        main.MouseMove(origin, RawInputModifiers.None);
        main.MouseDown(origin, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        main.MouseMove(origin + new Vector(30, 0), RawInputModifiers.LeftMouseButton);
        main.MouseUp(origin + new Vector(30, 0), MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"DIAGNOSE · Griff {grip.Bounds.Width} × {grip.Bounds.Height} · tatsächliche Breite {Header().ColumnDefinitions[1].Width.Value} · {string.Join(" | ", route)}");
        await ExpectAsync(() => Header().ColumnDefinitions[1].Width.Value == 230,
            "Ziehen mit der Maus hat die Betreffspalte nicht auf 230 Pixel eingestellt.");
        var settings = Stored();
        Require(settings?.TableColumns.FirstOrDefault(item => item.Column == MessageColumn.Subject) is { DisplayIndex: 1, Width: 230 } &&
            !settings.TableColumns.Any(item => item.Column == MessageColumn.Sender), "Spalteneinstellungen fehlen im Testprofil.");
        Drag(main, Control<Thumb>(main, "Breite ändern · Betreff"), -55);
        await ExpectAsync(() => Header().ColumnDefinitions[1].Width.Value == 175 &&
            Stored()?.TableColumns.First(item => item.Column == MessageColumn.Subject).Width == 175,
            "Die Betreffspalte wurde nicht verkleinert oder die Breite fehlt im Profil.");
        Console.WriteLine("BESTANDEN · Spalten mit der Maus vergrößern und verkleinern, Breiten und Reihenfolge im Profil prüfen");
        var source = (ObservableCollection<OfflineMailHeader>)typeof(ArchiveWindow).GetField("_rows", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(main)!;
        source.Add(new(new MailSummary { Uid = 1, Subject = "Zebra-Test" }, DateTimeOffset.UtcNow, OfflineAvailability.HeadersOnly, []));
        source.Add(new(new MailSummary { Uid = 2, Subject = "Affe-Test" }, DateTimeOffset.UtcNow, OfflineAvailability.HeadersOnly, []));
        Click(main, Control<Button>(main, "Betreff"));
        await ExpectAsync(() => source[0].Summary.Uid == 2, "Klick auf Betreff sortiert die geladenen Zeilen nicht aufsteigend.");
        Click(main, Control<Button>(main, "Betreff ↑"));
        await ExpectAsync(() => source[0].Summary.Uid == 1, "Der zweite Klick sortiert die geladenen Zeilen nicht absteigend.");
        Require(Stored()?.TableColumns.First(item => item.Column == MessageColumn.Subject) is { DisplayIndex: 1, Width: 175 },
            "Die gespeicherte Spaltenposition oder -breite ging beim Sortieren verloren.");
        Console.WriteLine("BESTANDEN · Spaltenkopf sortiert synthetische Nachrichten in beide Richtungen und erhält das Spaltenlayout");
    }

    private static async Task CheckAsync(Window main, AppearanceMode mode, string output)
    {
        await ExpectAsync(() => Control<Button>(main, "Neue Nachricht").IsEnabled, "Hauptfenster wurde nicht vollständig geladen.");
        Click(main, MainMenuInput.Command(main, "Adressbuch …"));
        var book = await DialogAsync(main, "Adressbuch");
        Require(new[] { "Neuer Kontakt …", "Importieren …", "Gruppe anlegen …" }.All(name => Control<Button>(book, name).IsEnabled),
            "Wichtige Funktionen sind im leeren gemeinsamen Adressbuch gesperrt.");
        Console.WriteLine($"BESTANDEN · {mode} · Leeres gemeinsames Adressbuch ohne E-Mail-Konto");

        Click(book, Control<Button>(book, "Gruppe anlegen …"));
        var group = await DialogAsync(book, "Kontaktgruppe");
        Type(group, Control<TextBox>(group, "Gruppenname"), "Synthetischer Verteiler");
        Click(group, Control<CheckBox>(group, "Als Verteiler verwenden"));
        Click(group, Control<Button>(group, "Gruppe speichern"));
        await ExpectAsync(() => Control<Button>(book, "Neuer Kontakt …").IsEnabled, "Gruppe wurde nicht gespeichert.");
        await AddAsync("Prüfkontakt Eins", "kontakt-eins@example.invalid");
        await AddAsync("Prüfkontakt Zwei", "zwei@example.invalid");
        await AddAsync("Prüfkontakt Mitte", "mitte@example.invalid");
        var list = Control<ListBox>(book, "Kontaktliste");
        await ExpectAsync(() => book.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text == "Synthetischer Verteiler · Verteiler"), "Testgruppe fehlt in der Navigation.");
        var groupRow = book.GetVisualDescendants().OfType<TextBlock>().First(item => item.Text == "Synthetischer Verteiler · Verteiler");
        groupRow.BringIntoView();
        await Task.Delay(60);
        var groupMenu = groupRow.GetVisualAncestors().OfType<ListBox>().Single().ContextMenu!;
        MainMenuInput.ClickVisible(groupRow, MouseButton.Right);
        await ExpectAsync(() => groupMenu.IsOpen && groupMenu.Items.OfType<MenuItem>().Any(item =>
            Equals(item.Header, "Gruppe bearbeiten …") && item.IsEnabled), "Gruppenmenü öffnet sich nicht am angeklickten Verteiler.");
        groupMenu.Close();
        var allGroups = book.GetVisualDescendants().OfType<ListBox>().Single(item => ReferenceEquals(item.ContextMenu, groupMenu));
        allGroups.SelectedIndex = 0;
        Console.WriteLine($"BESTANDEN · {mode} · Rechtsklick auf Kontaktgruppe bietet gruppenbezogene Aktionen");
        await ExpectAsync(() => list.Items.Count == 3 && list.GetVisualDescendants().OfType<TextBlock>()
            .Any(item => item.IsEffectivelyVisible && item.Text == "Prüfkontakt Eins"), "Die drei gespeicherten Kontakte fehlen.");
        TextBlock Name(string name) => list.GetVisualDescendants().OfType<TextBlock>().Single(item => item.Text == name && item.IsEffectivelyVisible);
        ClickContact(book, Name("Prüfkontakt Eins"));
        await ExpectAsync(() => list.SelectedItems?.Count == 1, "Einzelne Zeile lässt sich nicht auswählen.");
        Click(book, Control<Button>(book, "Bearbeiten …"));
        var edit = await DialogAsync(book, "Kontakt bearbeiten");
        Click(edit, Control<TabItem>(edit, "Firma"));
        Type(edit, Control<TextBox>(edit, "Firma"), "Synthetisch GmbH");
        Click(edit, Control<Button>(edit, "Kontakt speichern"));
        await ExpectAsync(() => Control<Button>(book, "Neuer Kontakt …").IsEnabled, "Kontaktänderung wurde nicht gespeichert.");
        var search = Control<TextBox>(book, "Kontakte durchsuchen");
        Type(book, search, "Synthetisch GmbH");
        await ExpectAsync(() => list.Items.Count == 1, "Die Firmensuche findet den bearbeiteten Kontakt nicht.");
        Type(book, search, "");
        await ExpectAsync(() => list.Items.Count == 3, "Die leere Suche stellt die Liste nicht wieder her.");
        Console.WriteLine($"BESTANDEN · {mode} · Gruppe, Kontaktanlage, Bearbeiten, Firmensuche und einzelne Auswahl mit der Maus");

        string[] Marked() => list.SelectedItems!.OfType<MailContact>().Select(item => item.Name).Order().ToArray();
        bool IsMarked(params string[] names) => Marked().SequenceEqual(names.Order());
        var count = Control<TextBlock>(book, "Kontaktauswahl");
        ClickContact(book, Name("Prüfkontakt Eins"));
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins") && list.IsKeyboardFocusWithin,
            "Auswahl oder Fokus nach dem Zurücksetzen des Suchfilters fehlen.");
        Press(book, PhysicalKey.A, RawInputModifiers.Control);
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins", "Prüfkontakt Mitte", "Prüfkontakt Zwei") &&
            count.Text == "3 sichtbar · 3 ausgewählt", "Strg+A oder der Auswahlzähler meldet nach dem Filtern eine falsche Auswahl.");
        Console.WriteLine($"BESTANDEN · {mode} · Eindeutige Einzelauswahl, Fokus und Strg+A nach dem Filtern");

        await Task.Delay(550);
        ClickContact(book, Name("Prüfkontakt Eins"));
        ClickContact(book, Name("Prüfkontakt Zwei"), RawInputModifiers.Control);
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins", "Prüfkontakt Zwei"), "Strg-Klick erhält eine bestehende Einzelauswahl nicht.");
        var menu = list.ContextMenu!;
        ClickContact(book, Name("Prüfkontakt Zwei"), right: true);
        await ExpectAsync(() => menu.IsOpen && IsMarked("Prüfkontakt Eins", "Prüfkontakt Zwei"),
            "Rechtsklick öffnet das Menü nicht oder verändert die Mehrfachauswahl.");
        menu.Close();
        await Task.Delay(550);
        ClickContact(book, Name("Prüfkontakt Eins"));
        ClickContact(book, Name("Prüfkontakt Zwei"), RawInputModifiers.Shift);
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins", "Prüfkontakt Mitte", "Prüfkontakt Zwei"),
            "Umschalt-Klick markiert den Bereich nicht vollständig.");
        var check = Name("Prüfkontakt Mitte").FindAncestorOfType<ListBoxItem>()!.GetVisualDescendants().OfType<CheckBox>().Single();
        Require(check.IsChecked == true, "Kontrollkästchen stimmt nicht mit der Bereichsauswahl überein.");
        ClickContact(book, check);
        await ExpectAsync(() => check.IsChecked == false && IsMarked("Prüfkontakt Eins", "Prüfkontakt Zwei"),
            "Das Kontrollkästchen entfernt nicht genau seinen Kontakt aus der Auswahl.");
        Type(book, search, "Prüfkontakt Eins");
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins") && count.Text == "1 sichtbar · 1 ausgewählt",
            "Ein ausgeblendeter Kontakt bleibt in der Auswahl.");
        Type(book, search, "");
        await ExpectAsync(() => IsMarked("Prüfkontakt Eins") && count.Text == "3 sichtbar · 1 ausgewählt",
            "Ein wieder sichtbarer Kontakt wird ungefragt erneut ausgewählt.");
        Console.WriteLine($"BESTANDEN · {mode} · Strg-, Umschalt- und Rechtsklick, Kontrollkästchen und Ausschluss ausgeblendeter Kontakte");
        var navigation = book.GetVisualDescendants().OfType<GridSplitter>().Single(item =>
            Equals(ToolTip.GetTip(item), "Breite der Adressbuchnavigation ändern."));
        var navigationGrid = (Grid)navigation.Parent!;
        var previousWidth = navigationGrid.ColumnDefinitions[0].ActualWidth;
        Drag(book, navigation, 25);
        await ExpectAsync(() => navigationGrid.ColumnDefinitions[0].ActualWidth > previousWidth + 15,
            "Die Adressbuchnavigation lässt sich mit dem Splitter nicht verbreitern.");
        Require(book.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text == "Gruppen und Verteiler" &&
            item.TextWrapping == Avalonia.Media.TextWrapping.Wrap && Equals(ToolTip.GetTip(item), item.Text)), "Der vollständige Navigationsname oder der Umbruch fehlt.");
        Console.WriteLine($"BESTANDEN · {mode} · Verstellbare Adressbuchnavigation mit vollständiger Beschriftung und Maus-Erklärung");
        Dispatcher.UIThread.RunJobs();
        var size = new PixelSize((int)book.Bounds.Width, (int)book.Bounds.Height);
        using (var screenshot = new RenderTargetBitmap(size))
        {
            screenshot.Render(book);
            using var png = File.Create(Path.Combine(output, $"Adressbuch-{mode}.png"));
            screenshot.Save(png, PngBitmapEncoderOptions.Default);
        }
        book.Close();
        Click(main, Control<Button>(main, "Neue Nachricht"));
        var compose = await DialogAsync(main, "Nachricht verfassen");
        Click(compose, Control<Button>(compose, "Adressbuch …"));
        var recipients = await DialogAsync(compose, "Empfänger wählen");
        var field = Control<ComboBox>(recipients, "Empfängerfeld");
        field.SelectedIndex = 2;
        var choices = Control<ListBox>(recipients, "Auswählbare Adressen");
        await ExpectAsync(() => choices.Items.Count == 3, "Gemeinsame Adressen sind ohne Konto nicht auswählbar.");
        Control<ComboBox>(recipients, "Kontaktgruppe oder Verteiler").SelectedIndex = 1;
        await ExpectAsync(() => choices.Items.Count == 1, "Der Verteilerfilter zeigt seine Mitglieder nicht korrekt an.");
        Control<ComboBox>(recipients, "Kontaktgruppe oder Verteiler").SelectedIndex = 0;
        await ExpectAsync(() => choices.Items.Count == 3 && choices.GetVisualDescendants().OfType<ListBoxItem>().Any(item => item.IsEffectivelyVisible),
            "Der Gruppenfilter lässt sich nicht zurücksetzen.");
        var recipient = choices.GetVisualDescendants().OfType<ListBoxItem>().First(item =>
            item.IsEffectivelyVisible && item.DataContext?.ToString()?.Contains("kontakt-eins@example.invalid", StringComparison.Ordinal) == true);
        Click(recipients, recipient);
        Click(recipients, Control<Button>(recipients, "Auswahl übernehmen"));
        await ExpectAsync(() => Control<TextBox>(compose, "BCC") is { IsEffectivelyVisible: true, Text: "kontakt-eins@example.invalid" },
            "Adressbuchauswahl hat BCC nicht korrekt eingeblendet oder befüllt.");
        Require(!Control<TextBox>(compose, "CC").IsEffectivelyVisible && string.IsNullOrEmpty(Control<TextBox>(compose, "Empfänger").Text),
            "Übernahme nach BCC hat ein anderes Empfängerfeld verändert.");
        Console.WriteLine($"BESTANDEN · {mode} · Adressbuch im Editor, gezielte Übernahme nach BCC und getrennte Empfängerfelder");
        Type(compose, Control<TextBox>(compose, "Empfänger"), "kontakt-enis@example.invalid");
        var watcher = Control<Button>(compose, "Kontakt-Wächter …");
        watcher.BringIntoView();
        Click(compose, watcher);
        var findings = await DialogAsync(compose, "Kontakt-Wächter");
        await ExpectAsync(() => findings.GetVisualDescendants().OfType<TextBlock>().Any(item =>
            item.Text?.Contains("ähnliche Adresse", StringComparison.OrdinalIgnoreCase) == true),
            "Der Kontakt-Wächter zeigt den ähnlich geschriebenen Testempfänger nicht an.");
        findings.Close();
        Console.WriteLine($"BESTANDEN · {mode} · Kontakt-Wächter meldet einen ähnlich geschriebenen synthetischen Empfänger");

        async Task AddAsync(string name, string email)
        {
            Click(book, Control<Button>(book, "Neuer Kontakt …"));
            var contact = await DialogAsync(book, "Neuer Kontakt");
            Type(contact, Control<TextBox>(contact, "Anzeigename"), name);
            Click(contact, Control<TabItem>(contact, "E-Mail-Adressen"));
            Type(contact, Control<TextBox>(contact, "E-Mail-Adressen (mit Semikolon trennen)"), email);
            if (email == "kontakt-eins@example.invalid")
            {
                Click(contact, Control<TabItem>(contact, "Allgemein"));
                var member = Control<CheckBox>(contact, "Synthetischer Verteiler");
                member.BringIntoView();
                Click(contact, member);
            }
            Click(contact, Control<Button>(contact, "Kontakt speichern"));
            await ExpectAsync(() => Control<Button>(book, "Neuer Kontakt …").IsEnabled, "Kontakt wurde nicht gespeichert.");
        }
    }

    private static T Control<T>(Window root, string title) where T : Control => root.GetVisualDescendants().OfType<T>()
        .Single(item => AutomationProperties.GetName(item) == title);

    private static async Task<Window> DialogAsync(Window owner, string title)
    {
        Window? Match() => owner.OwnedWindows.Cast<Window>().FirstOrDefault(item => item.IsVisible && item.Title?.Contains(title) == true);
        await ExpectAsync(() => Match() is not null, "Dialog fehlt: " + title);
        return Match()!;
    }

    private static void Type(Window window, TextBox input, string text)
    {
        input.BringIntoView();
        Click(window, input);
        Press(window, PhysicalKey.A, RawInputModifiers.Control);
        if (text.Length == 0) Press(window, PhysicalKey.Backspace, RawInputModifiers.None);
        else window.KeyTextInput(text);
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    private static void ClickContact(Window window, Control target, RawInputModifiers modifiers = RawInputModifiers.None, bool right = false)
    {
        target.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window);
        Require(point.HasValue, "Kontakt liegt außerhalb des sichtbaren Fensters.");
        var button = right ? MouseButton.Right : MouseButton.Left;
        var pressed = right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        window.MouseMove(point!.Value, modifiers);
        window.MouseDown(point.Value, button, modifiers | pressed);
        window.MouseUp(point.Value, button, modifiers);
    }

    private static void Drag(Window window, Control target, int delta)
    {
        Dispatcher.UIThread.RunJobs();
        var origin = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
        window.MouseMove(origin, RawInputModifiers.None);
        window.MouseDown(origin, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(origin + new Vector(delta / 2d, 0), RawInputModifiers.LeftMouseButton);
        window.MouseMove(origin + new Vector(delta, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(origin + new Vector(delta, 0), MouseButton.Left, RawInputModifiers.None);
    }
}
