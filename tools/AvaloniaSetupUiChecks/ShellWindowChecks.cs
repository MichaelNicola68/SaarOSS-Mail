// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static partial class MessageWindowChecks
{
    private static async Task ExerciseShellAsync(Window window, AppearanceMode design, string output)
    {
        Directory.CreateDirectory(output);
        var toolbar = window.GetVisualDescendants().OfType<StackPanel>()
            .Single(item => AutomationProperties.GetName(item) == "Symbolleiste");
        foreach (var header in new[] { "Favoriten", "Smart-Ordner", "Konten und Ordner" })
        {
            var section = window.GetVisualDescendants().OfType<Expander>().Single(s => Equals(s.Header, header));
            var handle = section.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First();
            await RightAsync(handle, section.IsExpanded ? "Bereich einklappen" : "Bereich aufklappen", header);
        }
        var firstButton = (Button)toolbar.Children[0];
        Require(AutomationProperties.GetName(firstButton) == "Neue Nachricht", "Neue Nachricht muss links stehen.");
        Require(AutomationProperties.GetName(toolbar.Children[1]) == "Abrufen", "Abrufen muss direkt neben Neue Nachricht stehen.");
        var title = window.GetVisualDescendants().OfType<Menu>()
            .Single(item => AutomationProperties.GetName(item) == "Hauptmenü");
        var expected = new[] { "Datei", "Bearbeiten", "Ansicht", "Nachrichten", "Ordner", "Sicherheit", "Extras", "Hilfe" };
        Require(title.Items.OfType<MenuItem>().Select(AutomationProperties.GetName).SequenceEqual(expected),
            "Menüreihenfolge stimmt nicht.");
        foreach (var name in expected)
        {
            var category = MainMenuInput.Path(window, name)[0];
            MainMenuInput.ClickVisible(category);
            await ExpectAsync(() => category.IsSubMenuOpen, "Hauptmenü öffnet sich nicht: " + name);
            await RecordAsync(TopLevel.GetTopLevel(category.Items.OfType<MenuItem>().FirstOrDefault() ?? category) ?? window, name);
            category.IsSubMenuOpen = false;
        }
        title.Close();
        Console.WriteLine($"BESTANDEN · {design} · Alle acht Hauptmenüs mit der Maus geöffnet");

        window.Width = 930;
        window.Height = 670;
        await ExpectAsync(() => toolbar.Bounds.Width < 950, "Kleine Fenstergröße fehlt.");
        var overflow = toolbar.Children.OfType<Button>().Single(item => AutomationProperties.GetName(item) == "Weitere Befehle …");
        Require(overflow.IsVisible && overflow.ContextMenu!.Items.Count + toolbar.Children.OfType<Button>()
            .Count(b => b.IsVisible && b != overflow) == 11, "Überlauf verliert Befehle.");
        if (overflow.IsVisible)
        {
            MainMenuInput.ClickVisible(overflow);
            await ExpectAsync(() => overflow.ContextMenu?.IsOpen == true, "Überlaufmenü öffnet sich nicht.");
            var entry = overflow.ContextMenu!.Items.OfType<MenuItem>().First();
            await RecordAsync(TopLevel.GetTopLevel(entry) ?? window, "Überlauf");
            overflow.ContextMenu.Close();
        }
        await RecordAsync(window, "Kleines-Hauptfenster");
        window.Width = 1440;
        window.Height = 970;
        await ExpectAsync(() => toolbar.Bounds.Width >= 1300 && !overflow.IsVisible, "Große Symbolleiste enthält noch einen Überlauf.");
        Require(toolbar.Children.OfType<Button>().Count(item => item.IsVisible) == 11, "Symbolleistenbefehle fehlen.");
        Console.WriteLine($"BESTANDEN · {design} · Kompakte Symbolleiste und Größenwechsel geprüft");

        MainMenuInput.Click(window, MainMenuInput.Command(window, "Alle Konten abrufen"));
        var fetch = MainMenuInput.Command(window, "Alle Konten abrufen");
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(item => AutomationProperties.GetName(item) == "Nachrichtenliste");
        await ExpectAsync(() => list.Items.Count >= 6 && fetch.IsEnabled, "Synthetische Übersichten fehlen.");
        var inbox = window.GetVisualDescendants().OfType<Button>().First(item => ToolTip.GetTip(item) as string == "INBOX · eins");
        await RecordAsync(window, "Posteingang");
        Require(list.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Prüfkontakt" &&
            x.FontWeight == Avalonia.Media.FontWeight.SemiBold), "Ungelesene Absender sind nicht hervorgehoben.");
        Require(inbox.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(), "Ordnersymbol fehlt.");
        await RightAsync(inbox, "Ordner öffnen", "Ordner");
        var account = window.GetVisualDescendants().OfType<Expander>().First(item => Equals(item.Header, "eins"));
        var accountHead = account.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().First();
        await RightAsync(accountHead, "Kontoeigenschaften", "Konto");
        var smart = window.GetVisualDescendants().OfType<Button>().First(item => AutomationProperties.GetName(item)?.StartsWith("Alle Posteingänge") == true);
        await RightAsync(smart, null, "Smart-Ordner");
        MainMenuInput.ClickVisible(inbox);
        await ExpectAsync(() => list.Items.Count > 0 && fetch.IsEnabled, "Testposteingang fehlt.");

        var subject = list.GetVisualDescendants().OfType<TextBlock>().First(item => item.Text?.StartsWith("Synthetische Nachricht") == true);
        MainMenuInput.ClickVisible(subject);
        await ExpectAsync(() => window.GetVisualDescendants().OfType<Button>().Any(item =>
            AutomationProperties.GetName(item) == "Antworten" && item.IsEnabled), "Nachricht nicht vollständig geladen.");
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.Control);
        var marked = list.Items.Cast<OfflineMailHeader>().Count(item => item.Summary.IsBatchSelected);
        Require(marked == list.Items.Count && marked > 1, "Mehrfachauswahl wurde nicht gesetzt.");
        await RightAsync(subject, "Nachricht lesen", "Nachrichtenliste");
        Require(list.Items.Cast<OfflineMailHeader>().Count(item => item.Summary.IsBatchSelected) == marked,
            "Rechtsklick hat die Mehrfachauswahl geändert.");
        var body = window.GetVisualDescendants().OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Nachrichtentext");
        await RightAsync(body, "Erkannte Internetadressen prüfen …", "Lesebereich");
        body.Focus();
        window.KeyPressQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
        window.KeyReleaseQwerty(PhysicalKey.F10, RawInputModifiers.Shift);
        await ExpectAsync(() => body.ContextMenu?.IsOpen == true, "Umschalt+F10 öffnet das Lesemenü nicht.");
        body.ContextMenu!.Close();

        var column = window.GetVisualDescendants().OfType<Button>()
            .First(item => AutomationProperties.GetName(item)?.StartsWith("Datum / Uhrzeit", StringComparison.Ordinal) == true);
        await RightAsync(column, "Nachrichtenspalten …", "Tabellenspalte");
        var favorites = window.GetVisualDescendants().OfType<Expander>().Single(item => Equals(item.Header, "Favoriten"));
        MainMenuInput.ClickVisible(favorites.GetVisualDescendants().OfType<Button>()
            .Single(item => AutomationProperties.GetName(item) == "Favorit umschalten"));
        var pinned = favorites.GetVisualDescendants().OfType<Button>().First(item => ToolTip.GetTip(item) as string == "INBOX · eins");
        await RightAsync(pinned, "Aus Favoriten entfernen", "Favorit");
        foreach (var (path, command) in new[] { ("Junk", "Spamordner leeren …"), ("Trash", "Papierkorb leeren …") })
        {
            var folder = Folder(path);
            folder.BringIntoView();
            await Task.Delay(50);
            MainMenuInput.ClickVisible(folder);
            await ExpectAsync(() => fetch.IsEnabled, "Ordner konnte nicht abgerufen werden.");
            await RightAsync(Folder(path), command, path == "Junk" ? "Spamordner" : "Papierkorb");
        }

        var back = Folder("INBOX");
        back.BringIntoView();
        await Task.Delay(50);
        MainMenuInput.ClickVisible(back);
        await ExpectAsync(() => list.Items.Count > 0 && fetch.IsEnabled, "Posteingang nach Ordnerwechsel fehlt.");
        subject = list.GetVisualDescendants().OfType<TextBlock>().First(item => item.Text?.StartsWith("Synthetische Nachricht") == true);
        MainMenuInput.ClickVisible(subject);
        await ExpectAsync(() => window.GetVisualDescendants().OfType<Button>().Any(item =>
            AutomationProperties.GetName(item) == "Antworten" && item.IsEnabled), "Nachricht zum Prüfen nicht vollständig geladen.");
        await ChooseReaderAsync("Erkannte Internetadressen prüfen …", "Link-Wächter", "Erkannte Internetadressen", "Adresse kopieren", "Internetadresse");
        await ChooseReaderAsync("Anhänge prüfen und speichern …", "Anhang-Wächter", "Anhänge der Nachricht", "Dateiangaben anzeigen …", "Dateianhang");

        MainMenuInput.ClickVisible(firstButton);
        var editor = await DialogAsync(window, "Nachricht verfassen");
        var subjectInput = editor.GetVisualDescendants().OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Betreff");
        await RightAsync(subjectInput, "Einfügen", "Nachrichteneditor");
        editor.Close();
        MainMenuInput.Click(window, MainMenuInput.Command(window, "Signaturen …"));
        var signatures = await DialogAsync(window, "Signaturverwaltung");
        var signatureList = signatures.GetVisualDescendants().OfType<ListBox>().Single(item => AutomationProperties.GetName(item) == "Gespeicherte Signaturen");
        await RightAsync(signatureList, "Neue Signatur …", "Signaturverwaltung");
        signatures.Close();
        var designName = design switch
        {
            AppearanceMode.Dark => "Dunkel",
            AppearanceMode.System => "Systemautomatik",
            AppearanceMode.HighContrast => "Hoher Kontrast",
            _ => "Hell"
        };
        var alternate = design == AppearanceMode.Dark ? "Hell" : "Dunkel";
        MainMenuInput.Click(window, MainMenuInput.Command(window, alternate));
        MainMenuInput.Click(window, MainMenuInput.Command(window, designName));
        MainMenuInput.Click(window, MainMenuInput.Command(window, "Rechts"));
        window.Width = 930;
        await ExpectAsync(() => list.Bounds.Width < 520, "Schmale Liste fehlt.");
        await Task.Delay(180);
        var narrowSubject = list.GetVisualDescendants().OfType<TextBlock>().First(x => x.Text?.StartsWith("Synthetische Nachricht") == true);
        await RecordAsync(window, "Schmale-Liste");
        Require(Grid.GetRow(narrowSubject) == 1 && narrowSubject.Bounds.Width > 160,
            $"Betreff im schmalen Lesebereich abgeschnitten. Zeile {Grid.GetRow(narrowSubject)}, Breite {narrowSubject.Bounds.Width}.");
        var titleCell = window.GetVisualDescendants().OfType<Button>().First(item => AutomationProperties.GetName(item)?.StartsWith("Betreff") == true);
        Require(Grid.GetRow(titleCell) == 1, "Kopf und Liste verwenden unterschiedliche Anordnungen.");
        window.Width = 1920;
        await ExpectAsync(() => list.Bounds.Width >= 600 && Grid.GetRow(narrowSubject) == 0, "Rückkehr zur Tabellenansicht fehlgeschlagen.");
        await RecordAsync(window, "Breite-Liste");
        Console.WriteLine($"BESTANDEN · {design} · Design und Lesebereich im Ansichtsmenü eingestellt");
        Console.WriteLine($"BESTANDEN · {design} · Rechtsklick in Nachrichtenliste, Konto, Ordner, Smart-Ordner, Favoriten, Spam, Papierkorb, Lesebereich, Links, Anhängen, Editor, Signaturverwaltung und Tabellenspalten");

        Button Folder(string path) => window.GetVisualDescendants().OfType<Button>().Last(item => ToolTip.GetTip(item) as string == path + " · eins");

        async Task<Window> DialogAsync(Window owner, string title)
        {
            await ExpectAsync(() => owner.OwnedWindows.Any(item => item.IsVisible && item.Title?.Contains(title) == true), "Dialog fehlt: " + title);
            return owner.OwnedWindows.Single(item => item.IsVisible && item.Title?.Contains(title) == true);
        }

        async Task ChooseReaderAsync(string command, string title, string name, string contextItem, string picture)
        {
            MainMenuInput.ClickVisible(body, MouseButton.Right);
            await ExpectAsync(() => body.ContextMenu?.IsOpen == true, "Lesemenü fehlt.");
            var action = body.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, command));
            MainMenuInput.ClickVisible(action);
            var dialog = await DialogAsync(window, title);
            var itemList = dialog.GetVisualDescendants().OfType<ListBox>().Single(item => AutomationProperties.GetName(item) == name);
            await ExpectAsync(() => itemList.ItemCount != 0, "Synthetischer Listeneintrag fehlt.");
            var row = itemList.GetVisualDescendants().OfType<ListBoxItem>().First();
            await RightAsync(row, contextItem, picture);
            dialog.Close();
        }

        async Task RecordAsync(TopLevel top, string name)
        {
            await Task.Delay(45);
            using var png = top.CaptureRenderedFrame();
            png?.Save(Path.Combine(output, $"{name}-{design}.png"), PngBitmapEncoderOptions.Default);
        }

        async Task RightAsync(Control target, string? action, string screenshot)
        {
            target.BringIntoView();
            await Task.Delay(50);
            var menu = target.GetSelfAndVisualAncestors().OfType<Control>().First(item => item.ContextMenu is not null).ContextMenu!;
            MainMenuInput.ClickVisible(target, MouseButton.Right);
            await ExpectAsync(() => menu.IsOpen, $"Rechtsklick öffnet das Kontextmenü nicht: {screenshot}");
            var available = menu.Items.OfType<MenuItem>().Where(item => item.IsVisible).ToArray();
            Require(available.Length > 0 && (action is null || available.Any(item => Equals(item.Header, action))),
                "Der passende Menüeintrag fehlt: " + action);
            await RecordAsync(TopLevel.GetTopLevel(available[0]) ?? window, screenshot);
            menu.Close();
        }
    }
}
