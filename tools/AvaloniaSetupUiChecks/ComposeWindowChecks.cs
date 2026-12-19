// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class ComposeWindowChecks
{
    internal static int Run(AppearanceMode mode, Guid id)
    {
        using (var profile = DesktopProfile.Open(id))
        {
            profile.SaveLayout(new() { Appearance = new() { Mode = mode } });
            SeedImageDraft(profile);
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
                        await CheckAsync(lifetime.MainWindow!, mode);
                        lifetime.Shutdown(0);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FEHLER · " + error);
                        lifetime.Shutdown(1);
                    }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    private static async Task CheckAsync(Window main, AppearanceMode mode)
    {
        var newMail = Control<Button>(main, "Neue Nachricht");
        await ExpectAsync(() => newMail.IsEnabled, "Verfassen im isolierten Offline-Profil ist gesperrt.");
        Click(main, newMail);
        var editor = await DialogAsync(main, "Nachricht verfassen");
        var body = Control<TextBox>(editor, "Nachrichtentext");
        Require(!Control<Button>(editor, "Prüfen & senden").IsEnabled, "Offline ist die Nachrichtenübergabe freigegeben.");
        Require(Control<CheckBox>(editor, "Automatische Entwurfssicherung").IsChecked == true,
            "Die verschlüsselte Sicherung ist nicht voreingestellt.");
        Type(editor, Control<TextBox>(editor, "Betreff"), "Synthetischer Entwurf");
        Require(!Control<TextBox>(editor, "CC").IsEffectivelyVisible && !Control<TextBox>(editor, "BCC").IsEffectivelyVisible,
            "Kopiefelder müssen beim neuen Entwurf ausgeblendet sein.");
        Click(editor, Control<Button>(editor, "BCC anzeigen"));
        await ExpectAsync(() => Control<TextBox>(editor, "BCC").IsEffectivelyVisible && !Control<TextBox>(editor, "CC").IsEffectivelyVisible,
            "BCC lässt sich nicht unabhängig mit der Maus öffnen.");
        Type(editor, Control<TextBox>(editor, "BCC"), "verdeckt@example.invalid");
        Click(editor, Control<Button>(editor, "CC anzeigen"));
        Type(editor, Control<TextBox>(editor, "CC"), "kopie@example.invalid");
        await ExpectAsync(() => !Control<Button>(editor, "CC ausblenden").IsEnabled && !Control<Button>(editor, "BCC ausblenden").IsEnabled,
            "Befüllte Kopiefelder dürfen nicht einklappbar sein.");
        Type(editor, body, "Synthetischer sicherer Inhalt");
        Console.WriteLine($"BESTANDEN · {mode} · Offline-Editor, getrenntes BCC und gesperrter Versand");

        Press(editor, PhysicalKey.A, RawInputModifiers.Control);
        Click(editor, Control<Button>(editor, "Fett"));
        bool IsBold() => Control<TextBox>(editor, "Nachrichtentext").GetVisualDescendants().OfType<TextPresenter>()
            .SelectMany(presenter => presenter.TextLayout.TextLines).SelectMany(line => line.TextRuns)
            .Any(run => run.Length > 0 && run.Properties?.Typeface.Weight == FontWeight.Bold);
        await ExpectAsync(IsBold, "Markierter Text wird im visuellen Editor nicht fett gerendert.");
        Press(editor, PhysicalKey.Z, RawInputModifiers.Control);
        await ExpectAsync(() => !IsBold(), "Rückgängig stellt die ursprüngliche Darstellung nicht wieder her.");
        Press(editor, PhysicalKey.Y, RawInputModifiers.Control);
        await ExpectAsync(IsBold, "Wiederholen stellt die Fettung nicht wieder her.");
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "Erweitert"));
        var reset = Control<Button>(editor, "Formatierung entfernen");
        await ExpectAsync(() => reset.IsEffectivelyVisible && reset.Bounds.Width > 0, "Formatierungsleiste nicht erreichbar.");
        // Rückgängig und Wiederholen erzeugen eine neue TextBox.
        var restoredBody = Control<TextBox>(editor, "Nachrichtentext");
        Click(editor, restoredBody);
        Press(editor, PhysicalKey.A, RawInputModifiers.Control);
        Require(restoredBody.SelectedText == "Synthetischer sicherer Inhalt", "Nachrichtentext zum Entfernen der Formatierung nicht vollständig markiert.");
        Click(editor, reset);
        await ExpectAsync(() => !IsBold(), "Formatierung entfernen setzt die Fettung nicht zurück.");
        Press(editor, PhysicalKey.A, RawInputModifiers.Control);
        Click(editor, Control<Button>(editor, "Fett"));
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "HTML-Quelltext"));
        await ExpectAsync(() => Control<TextBox>(editor, "Nachrichtentext").Text?.Contains("font-weight:bold") == true, "Optionaler Quelltext enthält die visuelle Formatierung nicht.");
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "HTML-Quelltext"));
        await ExpectAsync(() => Control<TextBox>(editor, "Nachrichtentext").Text == "Synthetischer sicherer Inhalt", "Zurückschalten erhält den visuellen Text nicht.");
        Console.WriteLine($"BESTANDEN · {mode} · Fett im Editor gerendert, Rückgängig, Wiederholen, Formatierung entfernen und optionaler HTML-Quelltext");

        Click(editor, Control<Button>(editor, "Tabelle …"));
        var table = await DialogAsync(editor, "Tabelle");
        Click(table, Control<Button>(table, "Tabelle einfügen"));
        await ExpectAsync(() => EditorTextFields(editor).Length >= 5, "Tabelle hat keine vier sichtbaren Eingabefelder.");
        Type(editor, EditorTextFields(editor)[1], "Synthetische Tabellenzelle");
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "HTML-Quelltext"));
        await ExpectAsync(() =>
        {
            var value = Control<TextBox>(editor, "Nachrichtentext").Text;
            return value?.Contains("<table>") == true && value.Contains("Synthetische Tabellenzelle");
        }, "Editierte Tabellenzelle fehlt im HTML.");
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "HTML-Quelltext"));
        editor.Width = 490;
        editor.Height = 590;
        await ExpectAsync(() => editor.Bounds.Width <= 491 && editor.Bounds.Height <= 591 &&
            new[] { "Absenderkonto", "Empfänger", "CC", "BCC", "Betreff" }.All(name =>
                editor.GetVisualDescendants().OfType<Control>().Any(item => AutomationProperties.GetName(item) == name &&
                    item.IsEffectivelyVisible && item.TranslatePoint(default, editor) is { } origin &&
                    origin.X >= 0 && origin.Y >= 0 && origin.X + item.Bounds.Width <= editor.Bounds.Width &&
                    origin.Y + item.Bounds.Height <= editor.Bounds.Height)),
            "Ein Empfängerfeld oder der Betreff ist bei kleinem Fenster abgeschnitten.");
        editor.Width = 920;
        editor.Height = 790;
        Console.WriteLine($"BESTANDEN · {mode} · Tabelle als bearbeitbare Zellen, HTML-Inhalt und Kopfzeilen bei kleinerem Fenster");

        Click(editor, Control<Button>(editor, "Vorschau …"));
        var preview = await DialogAsync(editor, "Sichere Vorschau");
        Require(preview.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Inlines?.Count > 0),
            "Es wurde keine lokale Darstellung des formatierten Inhalts gefunden.");
        preview.Close();
        Press(editor, PhysicalKey.S, RawInputModifiers.Control);
        await ExpectAsync(() => editor.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text == "Entwurf verschlüsselt gespeichert."),
            "Strg+S hat keinen verschlüsselten Entwurf gespeichert.");
        editor.Close();
        var drafts = MainMenuInput.Command(main, "Lokale Entwürfe …");
        Click(main, drafts);
        var picker = await DialogAsync(main, "Entwürfe und Versandstatus");
        Click(picker, Control<Button>(picker, "Auswahl öffnen"));
        editor = await DialogAsync(main, "Nachricht verfassen");
        Require(Control<TextBox>(editor, "Betreff").Text == "Synthetischer Entwurf" &&
            Control<TextBox>(editor, "CC") is { Text: "kopie@example.invalid", IsEffectivelyVisible: true } &&
            Control<TextBox>(editor, "BCC") is { Text: "verdeckt@example.invalid", IsEffectivelyVisible: true } &&
            EditorTextFields(editor).Any(item => item.Text?.Contains("Synthetischer sicherer Inhalt") == true),
            "Der gespeicherte Entwurf wurde nicht vollständig wiederhergestellt.");
        Console.WriteLine($"BESTANDEN · {mode} · Lokal gerenderte HTML-Vorschau, Strg+S und Entwurf wieder geöffnet");
        editor.Close();

        Click(main, drafts);
        picker = await DialogAsync(main, "Entwürfe und Versandstatus");
        var list = picker.GetVisualDescendants().OfType<ListBox>().Single();
        list.SelectedIndex = Array.FindIndex(list.ItemsSource!.Cast<object>().ToArray(),
            item => item.ToString()!.Contains("Synthetischer Bildentwurf", StringComparison.Ordinal));
        Require(list.SelectedIndex >= 0, "Synthetischer Bildentwurf fehlt.");
        Click(picker, Control<Button>(picker, "Auswahl öffnen"));
        editor = await DialogAsync(main, "Nachricht verfassen");
        await ExpectAsync(() => editor.GetVisualDescendants().OfType<TextBox>().Any(input =>
            AutomationProperties.GetName(input) == "Betreff" && input.Text == "Synthetischer Bildentwurf"),
            "Die Auswahl hat den Bildentwurf nicht geöffnet.");
        await ExpectAsync(() => editor.GetVisualDescendants().OfType<Border>().Any(item =>
            AutomationProperties.GetName(item) == "Bild skalieren" && item.IsEffectivelyVisible && item.Bounds.Height > 0),
            "Der skalierbare Bildgriff fehlt im geöffneten Bildentwurf.");
        var handle = Control<Border>(editor, "Bild skalieren");
        var picture = editor.GetVisualDescendants().OfType<Image>().Single(item => item.Width == 40);
        var start = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), editor)!.Value;
        editor.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        editor.MouseMove(start + new Vector(32, 19), RawInputModifiers.LeftMouseButton);
        editor.MouseUp(start + new Vector(32, 19), MouseButton.Left, RawInputModifiers.None);
        await ExpectAsync(() => picture.Width > 40 && picture.Height > 30, "Visuelles Bild lässt sich mit der Maus nicht skalieren.");
        Click(editor, Control<Avalonia.Controls.Primitives.ToggleButton>(editor, "Erweitert"));
        Click(editor, Control<Button>(editor, "Bildgröße …"));
        var dimensions = await DialogAsync(editor, "Bildgröße");
        Control<NumericUpDown>(dimensions, "Bildbreite").Value = 115;
        Control<NumericUpDown>(dimensions, "Bildhöhe").Value = 78;
        Click(dimensions, Control<Button>(dimensions, "Größe übernehmen"));
        await ExpectAsync(() => editor.GetVisualDescendants().OfType<Image>().Any(item => item.Width == 115 && item.Height == 78),
            "Numerische Bildgröße wurde im visuellen Editor nicht übernommen.");
        Press(editor, PhysicalKey.S, RawInputModifiers.Control);
        await ExpectAsync(() => editor.GetVisualDescendants().OfType<TextBlock>().Any(item => item.Text == "Entwurf verschlüsselt gespeichert."),
            "Geänderte Bildgröße konnte nicht verschlüsselt gespeichert werden.");
        editor.Close();
        Console.WriteLine($"BESTANDEN · {mode} · Eingebettetes Bild mit Maus und Pixelwerten skaliert und verschlüsselt gespeichert");

        Click(main, MainMenuInput.Command(main, "Signaturen …"));
        var manager = await DialogAsync(main, "Signaturverwaltung");
        Click(manager, Control<Button>(manager, "Neue Signatur …"));
        var sign = await DialogAsync(manager, "Signatur bearbeiten");
        Type(sign, Control<TextBox>(sign, "Signaturname"), "Synthetische Signatur");
        var signatureText = Control<TextBox>(sign, "Nachrichtentext");
        Type(sign, signatureText, "Synthetischer Signaturtext");
        Press(sign, PhysicalKey.A, RawInputModifiers.Control);
        Click(sign, Control<Button>(sign, "Unterstrichen"));
        Click(sign, Control<Avalonia.Controls.Primitives.ToggleButton>(sign, "Erweitert"));
        Click(sign, Control<Avalonia.Controls.Primitives.ToggleButton>(sign, "HTML-Quelltext"));
        await ExpectAsync(() => Control<TextBox>(sign, "Nachrichtentext").Text?.Contains("text-decoration:underline") == true,
            "Signatur nutzt die visuelle Formatierung nicht.");
        Click(sign, Control<Avalonia.Controls.Primitives.ToggleButton>(sign, "HTML-Quelltext"));
        Click(sign, Control<Button>(sign, "Signatur übernehmen"));
        await ExpectAsync(() => manager.GetVisualDescendants().OfType<ListBox>().Any(item =>
            item.ItemsSource?.Cast<object>().Any(value => value.ToString()!.Contains("Synthetische Signatur")) == true),
            "Gemeinsame Signatur wurde nicht in die Verwaltung übernommen.");
        manager.Close();
        Console.WriteLine($"BESTANDEN · {mode} · Gemeinsame Signatur visuell formatiert und per Maus und Tastatur gespeichert");
    }

    private static void SeedImageDraft(DesktopProfile profile)
    {
        var image = new EmbeddedMailImage(Guid.NewGuid(), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII="));
        var html = $"<div><p>Synthetisches Bild</p><img src=\"cid:{SafeMailHtml.ContentId(image.Id)}\" alt=\"Prüfbild\" width=\"40\" height=\"30\" /></div>";
        var document = SafeMailHtml.Validate(new(html, [image]));
        new OutgoingDraftStore(profile).Save(new OutgoingDraft
        {
            Subject = "Synthetischer Bildentwurf", Body = document.PlainText, Document = document.Document
        });
    }

    private static TextBox[] EditorTextFields(Window root) => root.GetVisualDescendants().OfType<TextBox>()
        .Where(item => item.IsEffectivelyVisible && AutomationProperties.GetName(item) == "Nachrichtentext").ToArray();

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
        window.KeyTextInput(text);
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers keys)
    {
        window.KeyPressQwerty(key, keys);
        window.KeyReleaseQwerty(key, keys);
    }
}
