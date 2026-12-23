// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal static class Program
{
    internal static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
        .InformationalVersion.Split('+')[0];

    [STAThread]
    public static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
        var profile = args.Length == 2 && args[0] == "--pruefprofil" && Guid.TryParseExact(args[1], "N", out var id)
            ? (Guid?)id : null;
        if (args.Length != 0 && profile is null) return 2;
        return Build().StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);

        AppBuilder Build() => AppBuilder.Configure(() => new DesktopApp(profile)).UsePlatformDetect();
    }
}

internal sealed class DesktopApp(Guid? testProfile,
    Func<DesktopProfile, SessionTlsApprovals, IReadOnlyMailTransport>? testTransport = null, string? testRoot = null) : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new Style(selector => selector.OfType<Button>())
        {
            Setters =
            {
                new Setter(Button.ForegroundProperty, new DynamicResourceExtension("SaarInk")),
                new Setter(Button.BackgroundProperty, new DynamicResourceExtension("SaarRaised")),
                new Setter(Button.BorderBrushProperty, new DynamicResourceExtension("SaarLine")),
                new Setter(Button.BorderThicknessProperty, new Thickness(1))
            }
        });
        Styles.Add(new Style(selector => selector.OfType<Button>().Class("primary"))
        {
            Setters =
            {
                new Setter(Button.ForegroundProperty, new DynamicResourceExtension("SaarOnAccent")),
                new Setter(Button.BackgroundProperty, new DynamicResourceExtension("SaarAccent"))
            }
        });
        Styles.Add(new Style(selector => selector.OfType<Button>().Class(":disabled"))
        {
            Setters =
            {
                new Setter(Button.ForegroundProperty, new DynamicResourceExtension("SaarDisabledInk")),
                new Setter(Button.BackgroundProperty, new DynamicResourceExtension("SaarDisabled"))
            }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                var profile = DesktopProfile.Open(testProfile, testRoot);
                try
                {
                    var restore = new DesktopProfileBackup(profile).ApplyPending();
                    var approvals = new SessionTlsApprovals();
                    var recorded = 0;
                    void Record(Exception error)
                    {
                        if (Interlocked.Exchange(ref recorded, 1) == 0) profile.RecordCrash(Program.Version, error);
                    }
                    AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                    {
                        if (args.IsTerminating && args.ExceptionObject is Exception error) Record(error);
                    };
                    Dispatcher.UIThread.UnhandledException += (_, args) => Record(args.Exception);
                    var window = new ArchiveWindow(profile, approvals, testTransport?.Invoke(profile, approvals));
                    if (restore != RestoreResult.None)
                        window.Opened += async (_, _) => await window.ShowRestoreResultAsync(restore);
                    desktop.MainWindow = window;
                    desktop.Exit += (_, _) => profile.Dispose();
                }
                catch { profile.Dispose(); throw; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                desktop.MainWindow = new Avalonia.Controls.Window
                {
                    Title = "SaarOSS Mail Avalonia · Profilfehler", Width = 480, Height = 190,
                    Content = new Avalonia.Controls.TextBlock
                    {
                        Text = "Das getrennte Avalonia-Profil konnte nicht geöffnet werden. Prüfe, ob es bereits geöffnet ist und der Speicherort dem eigenen Benutzer zur Verfügung steht.",
                        Margin = new Thickness(22), TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
