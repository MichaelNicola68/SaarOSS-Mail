// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Reflection;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class CredentialRecoveryChecks
{
    internal const string ChildArgument = "--test-zugangsdaten-abbruch";
    internal const string CleanupArgument = "--test-zugangsdaten-aufraeumen";

    internal static async Task<int> CleanupAsync(string root)
    {
        var path = Path.GetFullPath(root);
        var allowed = Path.GetFullPath(Path.Combine("artifacts", "reader-layout-test", "smart-ordner-0.2.2-alpha1")) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(path, "SaarOSS Mail", "abbruchpunkt.txt"))) return 2;
        Environment.SetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT", path);
        var journal = new AccountCredentialJournal();
        using var exclusive = await WaitForJournalAsync(journal);
        var pending = journal.Read();
        if (pending?.New.AccountId.StartsWith("pruefung-abbruch-", StringComparison.Ordinal) != true) return 2;
        var store = new WindowsCredentialStore();
        store.Delete(pending.New.Key());
        if (pending.Previous is not null) store.Delete(pending.Previous.Key());
        journal.Complete();
        Console.WriteLine("Synthetische Zugangseinträge des abgebrochenen Vorlaufs bereinigt.");
        return 0;
    }

    internal static async Task<int> ChildAsync(string[] args)
    {
        if (args is not [ChildArgument, "vor" or "nach", _, _]) return 2;
        Environment.SetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT", args[2]);
        var profile = Path.Combine(args[2], "SaarOSS Mail");
        var store = new AccountStore();
        var original = (await store.LoadAsync()).Single(account => account.Id == args[3]);
        var change = Transaction(new WindowsCredentialStore());
        await change.SaveAsync([original], original, new AccountLogin("synthetisch-neuer-zugang"), async updated =>
        {
            if (args[1] == "nach") await store.SaveAsync(updated);
            File.WriteAllText(Path.Combine(profile, "abbruchpunkt.txt"), args[1]);
            // Beendet den isolierten Prozess unmittelbar, ohne die finally-Blöcke der Transaktion auszuführen.
            Environment.Exit(73);
        });
        return 2;
    }

    internal static async Task<int> RunAsync()
    {
        const string dataRoot = "SAAROSS_MAIL_DATA_ROOT";
        var parent = Environment.GetEnvironmentVariable(dataRoot);
        var directory = Path.Combine(parent ?? Path.GetTempPath(), "zugangsabbruch-" + Guid.NewGuid().ToString("N"));
        var credentials = new WindowsCredentialStore();
        var failed = 0;
        try
        {
            foreach (var phase in new[] { "vor", "nach" })
            {
                var isolated = Path.Combine(directory, phase);
                Environment.SetEnvironmentVariable(dataRoot, isolated);
                var profile = Path.Combine(isolated, "SaarOSS Mail");
                var id = "pruefung-abbruch-" + Guid.NewGuid().ToString("N");
                var journal = new AccountCredentialJournal();
                var store = new AccountStore();
                var initial = new AccountConfig { Id = id, DisplayName = "Isoliertes Prüfpostfach", Email = "test@example.invalid",
                    ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid" };
                await store.SaveAsync([initial]);
                credentials.Save(id, initial.Email, "synthetisch-bisheriger-zugang");
                AccountCredentialChange? pending = null;
                try
                {
                    using var child = Process.Start(ChildProcess(phase, isolated, id)) ?? throw new InvalidOperationException("Der Prüfprozess wurde nicht gestartet.");
                    var checkpoint = Path.Combine(profile, "abbruchpunkt.txt");
                    var deadline = Stopwatch.StartNew();
                    try
                    {
                        while (!child.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
                        if (!child.HasExited || child.ExitCode != 73 || !File.Exists(checkpoint))
                            throw new InvalidOperationException("Der isolierte Schreibpunkt und abrupte Prozessabbruch wurden nicht bestätigt.");
                    }
                    finally
                    {
                        if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                    }
                    using (await WaitForJournalAsync(journal)) pending = journal.Read();
                    var activeBeforeRecovery = (await store.LoadAsync()).Single();
                    var expectedBefore = phase == "nach" ? pending?.New.Revision : "";
                    var journalText = File.ReadAllText(Path.Combine(profile, "pending-credential.json"));
                    Check($"Abrupter Prozessabbruch {phase} dem Kontodateiwechsel hinterlässt ein Protokoll ohne Zugangsdaten",
                        pending is not null && activeBeforeRecovery.CredentialRevision == expectedBefore &&
                        credentials.Read(pending.New.Key()) == "synthetisch-neuer-zugang" &&
                        !journalText.Contains("synthetisch-", StringComparison.Ordinal));
                    await Transaction(credentials).RecoverAsync(async () => await store.LoadAsync());
                    var current = (await store.LoadAsync()).Single();
                    var key = AccountChanges.CredentialKey(current);
                    var removed = pending is not null && Missing(credentials, phase == "vor" ? pending.New.Key() : id);
                    Check($"Wiederanlauf {phase} dem Kontodateiwechsel erhält die bestätigte Fassung und räumt nur den anderen Eintrag auf",
                        removed && credentials.Read(key) == (phase == "vor" ? "synthetisch-bisheriger-zugang" : "synthetisch-neuer-zugang") &&
                        !File.Exists(Path.Combine(profile, "pending-credential.json")));
                }
                finally
                {
                    using (await WaitForJournalAsync(journal))
                        pending ??= journal.Read();
                    if (pending?.New.AccountId == id) credentials.Delete(pending.New.Key());
                    credentials.Delete(id);
                }
            }

            return failed;
        }
        finally { Environment.SetEnvironmentVariable(dataRoot, parent); }

        void Check(string title, bool result)
        {
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static async Task<IDisposable> WaitForJournalAsync(AccountCredentialJournal journal)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return journal.Acquire(); }
            catch (IOException) when (clock.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(100); }
        }
    }

    private static AccountChanges Transaction(ICredentialStore credentials) =>
        new(credentials, new UnusedOAuthStore(), journal: new AccountCredentialJournal());

    private static ProcessStartInfo ChildProcess(string phase, string root, string id)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Prüfprogramm konnte nicht ermittelt werden.");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        foreach (var arg in new[] { ChildArgument, phase, root, id }) start.ArgumentList.Add(arg);
        return start;
    }

    private static bool Missing(ICredentialStore credentials, string key)
    {
        try { _ = credentials.Read(key); return false; }
        catch (AccountCredentialMissingException) { return true; }
    }

    private sealed class UnusedOAuthStore : IOAuthTokenStore
    {
        public OAuthMailToken? Read(string key) => throw new InvalidOperationException();
        public void Save(string key, OAuthMailToken token) => throw new InvalidOperationException();
        public void Delete(string key) => throw new InvalidOperationException();
    }
}

