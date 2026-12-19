// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using static SetupWindowChecks;

internal static class SupportWindowChecks
{
    private const string Support = "SaarOSS unterstützen";
    private const string Heading = "Gefällt Ihnen das Programm?";
    private const string Explanation =
        "Wenn Ihnen das Programm gefällt und Sie die Weiterentwicklung unterstützen möchten, freuen wir uns über eine freiwillige Spende. Das Programm bleibt selbstverständlich kostenlos und uneingeschränkt nutzbar.";

    internal static int Run(AppearanceMode mode)
    {
        var id = Guid.NewGuid();
        var designName = mode switch
        {
            AppearanceMode.Light => "Hell",
            AppearanceMode.Dark => "Dunkel",
            AppearanceMode.System => "Systemautomatik",
            AppearanceMode.HighContrast => "Hoher Kontrast",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        return AppBuilder.Configure(() => new DesktopApp(id, Program.CreateTransport)).UseSkia().WithInterFont().With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = OperatingSystem.IsWindows() ? null : "avares://Avalonia.Fonts.Inter/Assets#Inter" })
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Die Avalonia-Desktop-Sitzung fehlt.");
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        var main = lifetime.MainWindow!;
                        await ExpectAsync(() => main.IsVisible, "Hauptfenster fehlt.");
                        MainMenuInput.Click(main, MainMenuInput.Command(main, designName));
                        Require(!main.OwnedWindows.Any(window => window.IsVisible),
                            "Der Unterstützungshinweis wurde automatisch angezeigt.");
                        Require(ArchiveWindow.SupportPage.AbsoluteUri == "https://www.saaross.de/",
                            "Die Zieladresse des Unterstützungshinweises stimmt nicht.");
                        MainMenuInput.Click(main, MainMenuInput.Command(main, "SaarOSS auf Discord …"));
                        await CheckDiscord(main);
                        await CheckDialog(main, Support, requireCredits: false);
                        await CheckDialog(main, "Über SaarOSS Mail …", requireCredits: true);
                        Console.WriteLine($"BESTANDEN · {mode} · Discord über beide Wege, Hilfe, Über-Fenster, Hinweistext, Schaltfläche, Tooltip und HTTPS-Ziel.");
                        lifetime.Shutdown();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine("FEHLER · " + error.Message);
                        lifetime.Shutdown(1);
                    }
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static async Task CheckDiscord(Window owner)
    {
        const string url = "https://discord.gg/VK8K5bbJy2";
        await ExpectAsync(() => owner.OwnedWindows.Any(w => w.IsVisible), "Discord-Fenster fehlt.");
        var dialog = owner.OwnedWindows.Single(w => w.IsVisible);
        Require(ArchiveWindow.DiscordInvite.AbsoluteUri == url &&
            dialog.GetVisualDescendants().OfType<SelectableTextBlock>().Any(b => b.Text == url && b.IsEffectivelyVisible),
            "Discord-Ziel oder angezeigte Adresse weicht ab.");
        var actions = dialog.GetVisualDescendants().OfType<Button>().ToArray();
        var open = actions.Single(b => AutomationProperties.GetName(b) == "Im Browser öffnen");
        var close = actions.Single(b => AutomationProperties.GetName(b) == "Schließen");
        Require(open.IsEffectivelyVisible && open.IsEffectivelyEnabled && !open.IsDefault &&
            ToolTip.GetTip(open) is string tip && tip.Contains("discord.gg") && close.IsCancel && close.IsDefault,
            "Discord-Aktionen oder sichere Standardeinstellung fehlen.");
        Click(dialog, close);
        await ExpectAsync(() => !dialog.IsVisible, "Discord-Fenster ließ sich nicht schließen.");
    }

    private static async Task CheckDialog(Window main, string menuText, bool requireCredits)
    {
        var menu = MainMenuInput.Command(main, menuText);
        MainMenuInput.Click(main, menu);
        await ExpectAsync(() => main.OwnedWindows.Any(window => window.IsVisible), "Unterstützungsfenster fehlt.");
        var dialog = main.OwnedWindows.Single(window => window.IsVisible);
        var texts = dialog.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
        Require(texts.Contains(Heading) && texts.Contains(Explanation), "Der genehmigte Text wurde nicht vollständig dargestellt.");
        if (requireCredits)
            Require(texts.Any(text => text?.Contains("Michael Nicola") == true && text.Contains("GNU GPL Version 3.0")),
                "Urheber- oder Lizenzangaben fehlen.");
        if (requireCredits)
        {
            var discord = dialog.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "SaarOSS auf Discord …");
            Click(dialog, discord);
            await CheckDiscord(dialog);
            Require(dialog.IsVisible, "Über-Fenster wurde vorzeitig geschlossen.");
        }
        var button = dialog.GetVisualDescendants().OfType<Button>()
            .Single(candidate => AutomationProperties.GetName(candidate) == Support);
        Require(button.IsEffectivelyVisible && button.IsEffectivelyEnabled &&
            ToolTip.GetTip(button) as string == "Die SaarOSS-Projektseite im Standardbrowser öffnen.",
            "Die Schaltfläche oder ihre Maus-Erklärung fehlt.");
        Require(button.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Any(),
            "Das Herzsymbol fehlt.");
        var close = dialog.GetVisualDescendants().OfType<Button>()
            .Single(candidate => AutomationProperties.GetName(candidate) == "Schließen");
        Click(dialog, close);
        await ExpectAsync(() => !dialog.IsVisible, "Das Fenster wurde nicht regulär geschlossen.");
    }
}
