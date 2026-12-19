// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Threading;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class App : Application
{
    private FileStream? _profileLease;
    public static DiagnosticLog Diagnostics { get; private set; } = null!;
    public static DateTimeOffset SessionStartedAt { get; private set; } = DateTimeOffset.Now;

    protected override void OnStartup(StartupEventArgs e)
    {
        SessionStartedAt = DateTimeOffset.Now;
        if (e.Args.Contains("--isolated-test-profile", StringComparer.Ordinal))
        {
            var testRoot = Path.Combine(Path.GetTempPath(), "SaarOSS-Mail-Isolated-Test", Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT", testRoot);
        }
        try
        {
            var profile = PrivacyInventory.ProfileDirectory;
            Directory.CreateDirectory(profile);
            _profileLease = File.Open(Path.Combine(profile, "application.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var backupService = new ProfileBackupService(profile);
            RestoreResult result;
            try { result = backupService.ApplyPendingRestore(); }
            catch (Exception) when (!backupService.HasPendingRestore) { result = RestoreResult.Recovered; }
            if (result != RestoreResult.None)
                MessageBox.Show(result switch
                {
                    RestoreResult.Applied => "Die ausgewählten Profildaten wurden wiederhergestellt.",
                    RestoreResult.Recovered => "Die Wiederherstellung wurde unterbrochen. Der vorherige Profilzustand wurde zurückgesetzt.",
                    _ => "Das Profil hat sich seit der Vorschau verändert. Der vorbereitete Import wurde nicht angewendet."
                }, "SaarOSS Mail – Wiederherstellung", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception)
        {
            MessageBox.Show("Das Profil wird bereits verwendet oder eine ausstehende Wiederherstellung konnte nicht sicher beendet werden.",
                "SaarOSS Mail – Profil nicht geöffnet", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        Diagnostics = new DiagnosticLog();
        AppearanceTheme.Initialize(this);
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception) Diagnostics.Error("Nicht abgefangener Fehler", exception);
            else Diagnostics.Error("Nicht abgefangener Fehler", "Unbekannter Fehler außerhalb des UI-Threads.");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Diagnostics.Error("Nicht beobachteter Hintergrundfehler", args.Exception);
            args.SetObserved();
        };
        Diagnostics.Info("Programmstart", "SaarOSS Mail wurde gestartet.");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Diagnostics.Error("Oberfläche", e.Exception);
        if ((MainWindow as SaarOSS.Mail.MainWindow)?.IsProgramLocked == true) { e.Handled = true; return; }
        MessageBox.Show(
            "Ein unerwarteter Fehler ist aufgetreten. Die technischen Details wurden bereinigt in der lokalen Fehlerakte gespeichert.\n\n" + UserMessageFormatter.ToGerman(e.Exception),
            "SaarOSS Mail – Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _profileLease?.Dispose();
        AppearanceTheme.Stop();
        base.OnExit(e);
    }
}
