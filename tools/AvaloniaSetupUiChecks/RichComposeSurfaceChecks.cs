// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Reflection;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class RichComposeSurfaceChecks
{
    internal static int Run(AppearanceMode appearance, bool restoredDraft = false)
    {
        return AppBuilder.Configure(() => new MemoryApp(appearance)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Avalonia-Testoberfläche fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        if (restoredDraft) await CheckRestoredImageAsync(lifetime.MainWindow!, appearance);
                        else await CheckAsync(lifetime.MainWindow!, appearance);
                        lifetime.Shutdown(0);
                    }
                    catch (Exception error) { Console.Error.WriteLine("FEHLER · " + error); lifetime.Shutdown(1); }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
    }

    private static async Task CheckRestoredImageAsync(Window window, AppearanceMode appearance)
    {
        var directory = Directory.CreateTempSubdirectory("saaross-bildentwurf-");
        var image = new EmbeddedMailImage(Guid.NewGuid(), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII="));
        var cid = "cid:" + SafeMailHtml.ContentId(image.Id);
        var store = new OutgoingDraftStore(directory.FullName, new WindowsDraftProtection());
        var saved = store.Save(new OutgoingDraft
        {
            Subject = "Synthetischer Bildentwurf",
            Document = new($"<div><p>Synthetisches Bild</p><img src=\"{cid}\" alt=\"Prüfbild\" width=\"40\" height=\"30\" /></div>", [image])
        });
        var reopenedStore = new OutgoingDraftStore(directory.FullName, new WindowsDraftProtection());
        var restored = reopenedStore.List().Single();
        Require(restored.Revision == saved.Revision && restored.Document?.Images.Single().Png.SequenceEqual(image.Png) == true,
            "Der verschlüsselte Entwurf hat sein eingebettetes Bild nicht wiederhergestellt.");

        const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(ArchiveWindow).GetNestedType("RichComposeSurface", BindingFlags.NonPublic)!;
        using var surface = (IDisposable)Activator.CreateInstance(type, Members, binder: null,
            args: [(Func<bool>)(() => appearance == AppearanceMode.HighContrast), (Action)(() => { })], culture: null)!;
        var load = type.GetMethod("Load", Members)!;
        var document = type.GetProperty("Document", Members)!;
        load.Invoke(surface, [restored.Document, false]);
        var dialog = new Window
        {
            Width = 920, Height = 790,
            RequestedThemeVariant = appearance is AppearanceMode.Dark or AppearanceMode.HighContrast ? ThemeVariant.Dark :
                appearance == AppearanceMode.System ? ThemeVariant.Default : ThemeVariant.Light,
            Content = new ContentControl { Content = (Control)type.GetProperty("View", Members)!.GetValue(surface)! }
        };
        var theme = new AppearanceSettings { Mode = appearance }.Normalize();
        var actualMode = theme.Resolve(new(dialog.ActualThemeVariant == ThemeVariant.Dark, false));
        foreach (var (name, color) in AppearancePalette.Build(actualMode, theme.Accent))
            dialog.Resources["Saar" + name] = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        dialog.Background = (IBrush)dialog.Resources["SaarCanvas"]!;
        Border? FindHandle() => dialog.GetVisualDescendants().OfType<Border>().FirstOrDefault(item =>
            AutomationProperties.GetName(item) == "Bild skalieren" && item.IsEffectivelyVisible && item.Bounds.Height > 0);
        var closed = dialog.ShowDialog(window);
        var readyAtShow = FindHandle() is not null;
        await ExpectAsync(() => FindHandle() is not null, "Der wiederhergestellte Bildentwurf zeigt keinen Bildgriff an.");
        Console.WriteLine($"DIAGNOSE · {appearance} · Dialog sichtbar. Bildgriff direkt nach dem Öffnen: {(readyAtShow ? "bereit" : "noch nicht angeordnet")}. Nach Layout: bereit.");
        var handle = FindHandle()!;
        handle.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var start = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), dialog)!.Value;
        dialog.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        dialog.MouseMove(start + new Vector(31, 16), RawInputModifiers.LeftMouseButton);
        dialog.MouseUp(start + new Vector(31, 16), MouseButton.Left, RawInputModifiers.None);
        var resized = (RichMailDocument)document.GetValue(surface)!;
        var tree = XElement.Parse(SafeMailHtml.Validate(resized).Document.Html);
        var element = tree.Descendants("img").Single();
        Require((int?)element.Attribute("width") == 71 && (int?)element.Attribute("height") == 46,
            "Am Griff gezogene Bildgröße wurde nicht übernommen.");
        Console.WriteLine($"BESTANDEN · {appearance} · Verschlüsselten Entwurf geladen, Bildgriff gefunden und 40 × 30 auf 71 × 46 gezogen");

        var editor = typeof(ArchiveWindow).GetNestedType("ComposeDocument", BindingFlags.NonPublic)!;
        editor.GetMethod("SetImageSize", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [element, 115, 78]);
        var record = reopenedStore.Save(restored with { Document = new(tree.ToString(SaveOptions.DisableFormatting), resized.Images) });
        var persisted = new OutgoingDraftStore(directory.FullName, new WindowsDraftProtection()).List().Single();
        Require(persisted.Revision == record.Revision, "Die numerischen Bildmaße fehlen in der neuen Entwurfsrevision.");
        load.Invoke(surface, [persisted.Document, false]);
        await ExpectAsync(() => FindHandle() is not null && dialog.GetVisualDescendants().OfType<Image>()
            .Any(item => item.Width == 115 && item.Height == 78 && item.IsEffectivelyVisible),
            "Nach verschlüsseltem Speichern und Wiederöffnen fehlen die exakten Bildmaße.");
        var asset = persisted.Document!.Images.Single();
        Require(asset.Id == image.Id && asset.Png.SequenceEqual(image.Png), "Das Bild hat sich bei der Größenänderung byteweise verändert.");
        Console.WriteLine($"BESTANDEN · {appearance} · Numerische Größenverarbeitung mit 115 × 78, erneute verschlüsselte Wiederherstellung und identisches Bild");
        dialog.Close();
        await closed;
    }

    private static async Task CheckAsync(Window window, AppearanceMode appearance)
    {
        const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(ArchiveWindow).GetNestedType("RichComposeSurface", BindingFlags.NonPublic)!;
        using var surface = (IDisposable)Activator.CreateInstance(type, Members, binder: null,
            args: [(Func<bool>)(() => appearance == AppearanceMode.HighContrast), (Action)(() => { })], culture: null)!;
        var view = (Control)type.GetProperty("View", Members)!.GetValue(surface)!;
        var document = type.GetProperty("Document", Members)!;
        void Act(string name, params object?[] values) => type.GetMethod(name, Members)!.Invoke(surface, values);
        RichMailDocument Snapshot() => (RichMailDocument)document.GetValue(surface)!;
        TextBox[] EditBoxes() => window.GetVisualDescendants().OfType<TextBox>()
            .Where(item => item.IsEffectivelyVisible && AutomationProperties.GetName(item) == "Nachrichtentext").ToArray();

        Act("Load", new RichMailDocument("<div><p>Erster Text</p></div>", []), false);
        window.Content = view;
        await ExpectAsync(() => EditBoxes().Length == 1, "Das visuelle Textfeld wurde nicht erstellt.");
        var input = EditBoxes().Single();
        Click(window, input);
        Press(window, PhysicalKey.A);
        window.KeyTextInput("Synthetischer Text");
        await ExpectAsync(() => Snapshot().Html.Contains("Synthetischer Text"), "Die Texteingabe wurde nicht in das Dokument übernommen.");
        Press(window, PhysicalKey.A);
        Press(window, PhysicalKey.B);
        bool IsBold() => EditBoxes().SelectMany(input => input.GetVisualDescendants().OfType<TextPresenter>())
            .SelectMany(presenter => presenter.TextLayout.TextLines).SelectMany(line => line.TextRuns)
            .Any(run => run.Length > 0 && run.Properties?.Typeface.Weight == FontWeight.Bold);
        await ExpectAsync(() => IsBold() && Snapshot().Html.Contains("font-weight:bold"), "Fett fehlt in der Darstellung oder im Dokument.");
        Press(window, PhysicalKey.Z);
        await ExpectAsync(() => !IsBold(), "Rückgängig entfernt die sichtbare Fettung nicht.");
        Press(window, PhysicalKey.Y);
        await ExpectAsync(IsBold, "Wiederholen stellt die sichtbare Fettung nicht wieder her.");
        Console.WriteLine($"BESTANDEN · {appearance} · Native Texteingabe, sichtbare Fettung sowie Rückgängig und Wiederholen");

        Press(window, PhysicalKey.A);
        Press(window, PhysicalKey.I);
        Press(window, PhysicalKey.U);
        Act("Align", "right");
        await ExpectAsync(() => EditBoxes().Single().TextAlignment == TextAlignment.Right &&
            Snapshot().Html.Contains("font-style:italic") && Snapshot().Html.Contains("text-decoration:underline") &&
            Snapshot().Html.Contains("text-align:right"), "Kursiv, Unterstreichung oder Ausrichtung fehlen.");
        Press(window, PhysicalKey.A);
        Act("Link", "https://beispiel.invalid/format", "Sichtbarer Link");
        await ExpectAsync(() => EditBoxes().Single().Text == "Sichtbarer Link" &&
            Snapshot().Html.Contains("href=\"https://beispiel.invalid/format\""), "Linkziel oder sichtbarer Linktext fehlen.");
        Console.WriteLine($"BESTANDEN · {appearance} · Kursiv, Unterstreichung, Ausrichtung und sichtbarer Linktext");

        Act("Load", new RichMailDocument("<div><p>Erste Zeile<br />Zweite Zeile</p></div>", []), false);
        await ExpectAsync(() => EditBoxes().Single().Text?.Contains("Zweite Zeile") == true, "Der zweizeilige Absatz fehlt.");
        Click(window, EditBoxes().Single());
        Press(window, PhysicalKey.A);
        Act("List", "ol");
        await ExpectAsync(() => XElement.Parse(Snapshot().Html).Descendants("ol").SingleOrDefault()?.Elements("li").Count() == 2 &&
            EditBoxes().Any(item => item.Text == "Zweite Zeile"), "Die Nummerierung hat keine zwei bearbeitbaren Einträge.");
        Console.WriteLine($"BESTANDEN · {appearance} · Visuelle Nummerierung mit zwei bearbeitbaren Einträgen");

        Act("Insert", new XElement("table", new XElement("tr", new XElement("td", "Zelle"), new XElement("td", "Nachbar"))), null);
        await ExpectAsync(() => EditBoxes().Length >= 3, "Die Tabelle hat keine bearbeitbaren Zellen.");
        var cell = EditBoxes().Single(item => item.Text == "Zelle");
        cell.BringIntoView();
        Click(window, cell);
        Press(window, PhysicalKey.A);
        window.KeyTextInput("Bearbeitete Tabellenzelle");
        await ExpectAsync(() => Snapshot().Html.Contains("<td>Bearbeitete Tabellenzelle</td>"), "Die Tabellenzelle wurde nicht übernommen.");
        Console.WriteLine($"BESTANDEN · {appearance} · Bearbeitbare Tabelle und erhaltene HTML-Struktur");

        var image = new EmbeddedMailImage(Guid.NewGuid(), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII="));
        Act("Insert", new XElement("img", new XAttribute("src", "cid:" + SafeMailHtml.ContentId(image.Id)),
            new XAttribute("alt", "Prüfbild"), new XAttribute("width", "40"), new XAttribute("height", "30")), image);
        await ExpectAsync(() => Handle() is not null, "Bildgriff fehlt im visuellen Dokument.");
        var handle = Handle()!;
        handle.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var start = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!.Value;
        window.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(start + new Vector(31, 16), RawInputModifiers.LeftMouseButton);
        window.MouseUp(start + new Vector(31, 16), MouseButton.Left, RawInputModifiers.None);
        await ExpectAsync(() => Snapshot().Html.Contains("width=\"71\"") && Snapshot().Html.Contains("height=\"46\""),
            "Die Bildmaße wurden per Maus nicht übernommen.");
        Require(SafeMailHtml.Validate(Snapshot()).Document.Images.Single().Id == image.Id, "In der bereinigten Fassung fehlt das eingebettete Bild.");
        Console.WriteLine($"BESTANDEN · {appearance} · Bildgriff, freie Skalierung mit der Maus und eingebettetes Bild nach HTML-Bereinigung");

        window.Width = 560;
        window.Height = 460;
        await ExpectAsync(() => view.IsEffectivelyVisible && EditBoxes().Length >= 3, "Die visuelle Bearbeitung ist im kleineren Fenster nicht verfügbar.");
        Console.WriteLine($"BESTANDEN · {appearance} · Visueller Editor bei kleinerem Fenster");
        window.Content = null;

        Border? Handle() => window.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(item => AutomationProperties.GetName(item) == "Bild skalieren");
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.Control);
        window.KeyReleaseQwerty(key, RawInputModifiers.Control);
    }

    private sealed class MemoryApp(AppearanceMode mode) : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var dark = mode == AppearanceMode.Dark;
                var window = new Window
                {
                    Width = 900, Height = 670,
                    RequestedThemeVariant = dark ? ThemeVariant.Dark : mode == AppearanceMode.System ? ThemeVariant.Default : ThemeVariant.Light
                };
                window.Resources["SaarInk"] = dark ? Brushes.White : Brushes.Black;
                window.Resources["SaarLine"] = dark ? Brushes.Gray : Brushes.LightGray;
                desktop.MainWindow = window;
            }
            base.OnFrameworkInitializationCompleted();
        }
    }
}
