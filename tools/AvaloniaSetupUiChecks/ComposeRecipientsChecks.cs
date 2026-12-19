// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using static SetupWindowChecks;

internal static class ComposeRecipientsChecks
{
    internal static int Run(AppearanceMode appearance, bool testGrip = false) =>
        AppBuilder.Configure(() => new RecipientApp(appearance)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Avalonia-Testoberfläche fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        if (testGrip) await CheckGripAsync(lifetime.MainWindow!, appearance);
                        else await CheckAsync(lifetime.MainWindow!, appearance);
                        lifetime.Shutdown(0);
                    }
                    catch (Exception error) { Console.Error.WriteLine("FEHLER · " + error); lifetime.Shutdown(1); }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);

    private static async Task CheckGripAsync(Window window, AppearanceMode appearance)
    {
        var cell = new Grid { Width = 200, Height = 32, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        cell.Children.Add(new Button { Content = "Betreff" });
        var grip = ArchiveWindow.MessageColumnGrip("Betreff", () => cell.Width, width => cell.Width = width);
        cell.Children.Add(grip);
        window.Content = cell;
        await ExpectAsync(() => grip.Bounds.Width == 9 && grip.Bounds.Height >= 30, "Der Spaltengriff hat keine bedienbare Trefferfläche.");
        Drag(15, 30);
        await ExpectAsync(() => Math.Abs(cell.Width - 230) < 0.1, $"Die Breite nach dem Vergrößern beträgt {cell.Width} statt 230 Pixel.");
        Drag(-22, -55);
        await ExpectAsync(() => Math.Abs(cell.Width - 175) < 0.1, $"Die Breite nach dem Verkleinern beträgt {cell.Width} statt 175 Pixel.");
        Console.WriteLine($"BESTANDEN · {appearance} · Tatsächliche Mausbewegungen vergrößern 200 auf 230 Pixel und verkleinern wieder auf 175 Pixel");

        void Drag(int step, int distance)
        {
            Dispatcher.UIThread.RunJobs();
            var origin = grip.TranslatePoint(new Point(grip.Bounds.Width / 2, grip.Bounds.Height / 2), window)!.Value;
            window.MouseMove(origin, RawInputModifiers.None);
            window.MouseDown(origin, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseMove(origin + new Vector(step, 0), RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
            window.MouseMove(origin + new Vector(distance, 0), RawInputModifiers.LeftMouseButton);
            window.MouseUp(origin + new Vector(distance, 0), MouseButton.Left, RawInputModifiers.None);
        }
    }

    private static async Task CheckAsync(Window window, AppearanceMode appearance)
    {
        var from = new ComboBox { ItemsSource = new[] { "Synthetisches Testkonto" }, SelectedIndex = 0 };
        var (to, cc, bcc, subject) = (new TextBox(), new TextBox(), new TextBox(), new TextBox());
        var header = new ArchiveWindow.ComposeRecipients(from, to, cc, bcc, subject);
        window.Content = new DockPanel { Margin = new Thickness(14) };
        var panel = (DockPanel)window.Content;
        DockPanel.SetDock(header.View, Dock.Top);
        var body = new TextBox { AcceptsReturn = true, Text = "Synthetischer Nachrichtentext" };
        panel.Children.Add(header.View);
        panel.Children.Add(body);

        Button Toggle(string prefix) => window.GetVisualDescendants().OfType<Button>().Single(item =>
            item.Content is string title && title.StartsWith(prefix + " ", StringComparison.Ordinal));
        await ExpectAsync(() => to.Bounds.Height >= 32 && !cc.IsEffectivelyVisible && !bcc.IsEffectivelyVisible,
            "Der neue Empfängerbereich zeigt leere CC- oder BCC-Felder.");
        var compact = header.View.Bounds.Height;
        var ccToggle = Toggle("CC");
        var bccToggle = Toggle("BCC");
        Click(window, ccToggle);
        await ExpectAsync(() => cc.IsEffectivelyVisible && !bcc.IsEffectivelyVisible && cc.IsFocused,
            "CC lässt sich nicht unabhängig öffnen und per Maus fokussieren.");
        Click(window, ccToggle);
        await ExpectAsync(() => !cc.IsEffectivelyVisible && Math.Abs(header.View.Bounds.Height - compact) < 1,
            "CC gibt nach dem Ausblenden seinen Platz nicht frei.");
        Click(window, bccToggle);
        await ExpectAsync(() => bcc.IsEffectivelyVisible && !cc.IsEffectivelyVisible && bcc.IsFocused,
            "BCC lässt sich nicht unabhängig mit der Maus öffnen.");
        Click(window, bccToggle);
        await ExpectAsync(() => !bcc.IsEffectivelyVisible, "Leeres BCC lässt sich nicht ausblenden.");
        Console.WriteLine($"BESTANDEN · {appearance} · CC und BCC einzeln per Maus öffnen und schließen");

        to.Focus();
        Press(window, PhysicalKey.Tab);
        Require(ccToggle.IsFocused, "Der nächste Tabstopp nach An ist nicht CC.");
        Press(window, PhysicalKey.Space);
        await ExpectAsync(() => cc.IsEffectivelyVisible && cc.IsFocused, "Leertaste öffnet oder fokussiert CC nicht.");
        window.KeyTextInput("kopie@example.invalid");
        await ExpectAsync(() => !ccToggle.IsEnabled && ToolTip.GetTip(ccToggle) is string tip && tip.Contains("bleibt sichtbar"),
            "Befülltes CC lässt sich ausblenden oder der deutsche Hinweis fehlt.");
        to.Focus();
        Press(window, PhysicalKey.Tab);
        Require(bccToggle.IsFocused, "Der BCC-Schalter ist nicht über Tab erreichbar.");
        Press(window, PhysicalKey.Enter);
        await ExpectAsync(() => bcc.IsEffectivelyVisible && cc.IsEffectivelyVisible && bcc.IsFocused,
            "Eingabetaste öffnet oder fokussiert BCC nicht bei sichtbarem CC.");
        window.KeyTextInput("verdeckt@example.invalid");
        await ExpectAsync(() => !bccToggle.IsEnabled && ToolTip.GetShowOnDisabled(bccToggle),
            "Befülltes BCC darf nicht ausgeblendet werden. Der Hinweis muss lesbar bleiben.");
        Console.WriteLine($"BESTANDEN · {appearance} · Tastatur, gleichzeitige Anzeige und Sichtbarkeit befüllter Felder");

        cc.Text = "";
        header.ResetVisibility();
        await ExpectAsync(() => !cc.IsEffectivelyVisible && bcc.IsEffectivelyVisible && !bccToggle.IsEnabled,
            "Beim Laden wird ein einzelnes befülltes Feld nicht unabhängig eingeblendet.");
        cc.Text = "aus-entwurf@example.invalid";
        header.ResetVisibility();
        await ExpectAsync(() => cc.IsEffectivelyVisible && bcc.IsEffectivelyVisible && !ccToggle.IsEnabled &&
            bcc.Text == "verdeckt@example.invalid", "Übernommene Kopieadressen fehlen oder werden ausgeblendet.");
        Click(window, cc);
        Press(window, PhysicalKey.A, RawInputModifiers.Control);
        Press(window, PhysicalKey.Backspace);
        await ExpectAsync(() => cc.IsEffectivelyVisible && ccToggle.IsEnabled && string.IsNullOrEmpty(cc.Text),
            "Ein geleertes Feld muss sichtbar bleiben und sich wieder ausblenden lassen.");
        Click(window, ccToggle);
        await ExpectAsync(() => !cc.IsEffectivelyVisible && bcc.IsEffectivelyVisible && bcc.Text == "verdeckt@example.invalid",
            "Das Ausblenden des leeren Felds ändert BCC.");
        Console.WriteLine($"BESTANDEN · {appearance} · Sichtbarkeit nach Wiederherstellung und beim Leeren eines Felds");

        cc.Text = "aus-entwurf@example.invalid";
        header.ResetVisibility();
        foreach (var size in new[] { new Size(490, 560), new Size(1050, 840) })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            var fields = new Control[] { from, to, cc, bcc, subject, ccToggle, bccToggle };
            await ExpectAsync(() => Math.Abs(window.Bounds.Width - size.Width) < 2 && fields.All(Fits) && body.Bounds.Height > 100,
                $"Empfängerfelder oder Editor werden bei {size.Width} × {size.Height} abgeschnitten.");
            Require(!header.View.GetVisualDescendants().OfType<ScrollBar>().Any(item => item.IsEffectivelyVisible),
                "Im Empfängerbereich wird eine Bildlaufleiste angezeigt.");
            Require(fields.All(item => Math.Abs(item.Bounds.Height - to.Bounds.Height) < 1),
                "Empfängerfelder und Kopieschalter verwenden unterschiedliche Höhen.");
        }
        Console.WriteLine($"BESTANDEN · {appearance} · Alle Felder bei 490 × 560 und 1050 × 840 ohne sichtbaren Bildlauf");

        bool Fits(Control item) => item.IsEffectivelyVisible && item.Bounds.Width > 0 && item.Bounds.Height >= 32 &&
            item.TranslatePoint(default, window) is { } origin && origin.X >= 0 && origin.Y >= 0 &&
            origin.X + item.Bounds.Width <= window.Bounds.Width && origin.Y + item.Bounds.Height <= window.Bounds.Height;
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    private sealed class RecipientApp(AppearanceMode mode) : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                throw new InvalidOperationException("Avalonia-Testoberfläche fehlt.");
            var window = new Window
            {
                Width = 900, Height = 670,
                RequestedThemeVariant = mode is AppearanceMode.Dark or AppearanceMode.HighContrast ? ThemeVariant.Dark :
                    mode == AppearanceMode.System ? ThemeVariant.Default : ThemeVariant.Light
            };
            var appearance = new AppearanceSettings { Mode = mode }.Normalize();
            var effective = appearance.Resolve(new(window.ActualThemeVariant == ThemeVariant.Dark, false));
            foreach (var (name, color) in AppearancePalette.Build(effective, appearance.Accent))
                window.Resources["Saar" + name] = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
            desktop.MainWindow = window;
            base.OnFrameworkInitializationCompleted();
        }
    }
}
