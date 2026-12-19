// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class CrashFollowupChecks
{
    private const string Address = "prozessabbruch@example.invalid";
    private const string Secret = "SaarOSS-nur-Test-0.3.0.24!";

    internal static int Run(string oldDirectory)
    {
        var old = new PreviousRelease(oldDirectory);
        try
        {
            var oldAssembly = old.LoadFromAssemblyPath(Path.Combine(Path.GetFullPath(oldDirectory), "SaarOSS.Mail.Desktop.Avalonia.dll"));
            Require(oldAssembly.GetName().Version is not null &&
                oldAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] == "0.3.0-alpha2.2",
                "Der Vergleich benötigt die gepackte Alpha2.2.");
            try
            {
                MakeEmptyRow(oldAssembly);
                throw new InvalidOperationException("Die ursprüngliche Ausnahme blieb aus.");
            }
            catch (TargetInvocationException error) when (error.InnerException is NullReferenceException) { }
            Require(MakeEmptyRow(typeof(DesktopApp).Assembly) is Border, "Die aktuelle Vorlage liefert keinen leeren Container.");
            Console.WriteLine($"BESTANDEN · Identischer Null-Aufruf der Vorlage reproduziert die dokumentierte Alpha2.2-Ausnahme. {SaarOSS.Mail.Desktop.Program.Version} liefert einen leeren Container.");
        }
        finally { old.Unload(); }

        var id = Guid.NewGuid();
        string credentialKey;
        using (var profile = DesktopProfile.Open(id))
        {
            var account = new AccountConfig
            {
                Email = Address, DisplayName = "Isoliertes Wiederanlaufkonto", CredentialRevision = Guid.NewGuid().ToString("N"),
                ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid",
                ImapSecurity = MailEncryption.Tls, SmtpSecurity = MailEncryption.StartTls, ImapPort = 993, SmtpPort = 587
            };
            var store = new DesktopAccountStore(profile);
            store.SaveAccounts([account]).GetAwaiter().GetResult();
            store.SavePreferences(new(Offline: true));
            profile.SaveLayout(new() { Appearance = new() { Mode = AppearanceMode.Dark }, NavigationWidth = 315 });
            credentialKey = AccountChanges.CredentialKey(account);
            DesktopSecrets.Passwords(profile).Save(credentialKey, account.Email, Secret);
        }
        try
        {
            var initial = ProfileHashes(id, credentialKey);
            Child("abrupt", id);
            Require(initial.SequenceEqual(ProfileHashes(id, credentialKey)), "Konto, Einstellungen oder Testkennwort änderten sich nach dem Prozessende.");
            using (var profile = DesktopProfile.Open(id))
                Require(!File.Exists(Path.Combine(profile.Diagnostics, "letzter-absturz.json")),
                    "Ein hart beendeter Prozess sollte keinen Ausnahmebericht vortäuschen.");
            Console.WriteLine("BESTANDEN · Isolierter GUI-Testprozess abrupt beendet. Profil konnte wieder geöffnet werden. Konto, Einstellungen und geschütztes Kennwort blieben erhalten.");

            Child("ausnahme", id);
            Require(initial.SequenceEqual(ProfileHashes(id, credentialKey)), "Konto, Einstellungen oder Testkennwort änderten sich nach der unbehandelten Ausnahme.");
            using (var profile = DesktopProfile.Open(id))
            {
                var journal = File.ReadAllText(Path.Combine(profile.Diagnostics, "letzter-absturz.json"));
                using var report = JsonDocument.Parse(journal);
                Require(report.RootElement.GetProperty("Fehlerklasse").GetString() == typeof(InvalidOperationException).FullName &&
                    report.RootElement.GetProperty("Version").GetString() == SaarOSS.Mail.Desktop.Program.Version &&
                    !journal.Contains(Address) && !journal.Contains(Secret) && !journal.Contains(profile.Data),
                    "Der automatische Absturzbericht ist unvollständig oder enthält private Prüffelder.");
            }
            Console.WriteLine("BESTANDEN · Unbehandelte UI-Ausnahme erzeugte den anonymisierten Bericht automatisch.");

            Child("wiederanlauf", id);
            using var reopened = DesktopProfile.Open(id);
            var stored = new DesktopAccountStore(reopened);
            Require(stored.LoadAccounts().Single().Email == Address && stored.LoadPreferences().Offline &&
                reopened.LoadLayout().NavigationWidth == 315 && DesktopSecrets.Passwords(reopened).Read(credentialKey) == Secret,
                "Der Wiederanlauf änderte gespeicherte Testdaten.");
            Console.WriteLine("BESTANDEN · Kontrollierter Wiederanlauf mit Hauptfenster und regulärem Schließen. Testkonto, Einstellungen und Kennwort erhalten.");
            return 0;
        }
        finally
        {
            using var profile = DesktopProfile.Open(id);
            DesktopSecrets.Passwords(profile).Delete(credentialKey);
        }
    }

    internal static int RunChild(string phase, Guid id)
    {
        if (phase is not ("abrupt" or "ausnahme" or "wiederanlauf")) return 2;
        return AppBuilder.Configure(() => new DesktopApp(id)).UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ =>
            {
                if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
                    throw new InvalidOperationException("Keine Avalonia-Desktop-Sitzung.");
                Dispatcher.UIThread.Post(async () =>
                {
                    await ExpectAsync(() => lifetime.MainWindow is { IsVisible: true } main && MainMenuInput.Command(main, "Konten …").IsEnabled, "Das Test-Hauptfenster hat das Profil nicht geladen.");
                    Console.WriteLine("TESTFENSTER-BEREIT");
                    if (phase == "ausnahme")
                        throw new InvalidOperationException($"Nur synthetisch: {Address} {Secret}");
                    if (phase == "wiederanlauf") lifetime.MainWindow!.Close();
                });
            }).StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static void Child(string phase, Guid profile)
    {
        var command = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(command.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.ArgumentList.Add(typeof(CrashFollowupChecks).Assembly.Location);
        command.ArgumentList.Add("--absturz-kindprozess");
        command.ArgumentList.Add(phase);
        command.ArgumentList.Add(profile.ToString("N"));
        using var child = Process.Start(command) ?? throw new InvalidOperationException("Der Testprozess konnte nicht gestartet werden.");
        var output = child.StandardOutput.ReadLineAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            var ready = output.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (ready != "TESTFENSTER-BEREIT")
            {
                var detail = child.HasExited ? errors.GetAwaiter().GetResult().Split('\n')[0].Trim() : "Das Bereitschaftssignal fehlt.";
                throw new InvalidOperationException($"Das Test-Hauptfenster wurde im Schritt {phase} nicht geladen. {detail}");
            }
            if (phase == "abrupt") child.Kill();
            Require(child.WaitForExit(15000), "Der vorbereitete Testprozess wurde nicht rechtzeitig beendet.");
            Require(phase == "wiederanlauf" ? child.ExitCode == 0 : child.ExitCode != 0, "Unerwarteter Rückgabecode im Testprozess.");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); child.WaitForExit(3000); }
        }
    }

    private static string[] ProfileHashes(Guid id, string credentialKey)
    {
        using var profile = DesktopProfile.Open(id);
        Require(DesktopSecrets.Passwords(profile).Read(credentialKey) == Secret, "Das synthetische Kennwort konnte nicht gelesen werden.");
        return new[] { Path.Combine(profile.Data, "konten.json"), Path.Combine(profile.Data, "mailansicht.json"),
                Path.Combine(profile.Configuration, "ansicht.json") }
            .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
    }

    private static object? MakeEmptyRow(Assembly assembly)
    {
        var window = assembly.GetType("SaarOSS.Mail.Desktop.ArchiveWindow", throwOnError: true)!;
        return window.GetMethod("MakeRow", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(RuntimeHelpers.GetUninitializedObject(window), [null]);
    }

    private sealed class PreviousRelease(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var path = Path.Combine(Path.GetFullPath(directory), assemblyName.Name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
