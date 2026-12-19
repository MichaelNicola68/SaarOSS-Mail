// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static partial class MessageWindowChecks
{
    private static async Task ExerciseDurationAsync(Window window, SimulatedMailbox mailbox, int seconds)
    {
        await ExpectAsync(() => window.IsVisible && window.Bounds.Width > 0, "Das Testfenster fehlt.");
        var list = window.GetVisualDescendants().OfType<ListBox>()
            .Single(item => AutomationProperties.GetName(item) == "Nachrichtenliste");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var last = DateTimeOffset.UtcNow;
        var cycles = 0;
        var recovered = 0;
        var stages = new Queue<int>(new[] { 3600, 14400, 86400 });
        while (true)
        {
            var fault = cycles % 5 == 1;
            var failures = mailbox.Failures;
            mailbox.CompletedAccounts.Clear();
            mailbox.FailNextNavigation = fault;
            MainMenuInput.Click(window, MainMenuInput.Command(window, "Alle Konten abrufen"));
            await ExpectAsync(() => mailbox.CompletedAccounts.Count == (fault ? 1 : 2) &&
                MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Abruf unvollständig.");
            Require(mailbox.Failures == failures + (fault ? 1 : 0) && mailbox.Executed.Count == 0 &&
                mailbox.PurgeCalls == 0, "Abbruchsimulation oder Schreibschutz fehlerhaft.");
            if (!fault)
            {
                Require(list.Items.Count >= 6, "Übersichten fehlen nach dem Abruf.");
                recovered = mailbox.Failures;
            }
            var now = DateTimeOffset.UtcNow;
            Require((now - last).TotalSeconds is >= 0 and < 120, "Zeitlücke oder Uhränderung im Dauerlauf.");
            last = now;
            Console.WriteLine($"{now:O} | {watch.Elapsed} | Zyklus {++cycles} | Abbrüche {mailbox.Failures} | Erholt {recovered} | Speicher {Environment.WorkingSet}");
            if (!fault && recovered > 0)
            {
                while (stages.Count > 0 && watch.Elapsed.TotalSeconds >= stages.Peek())
                    Console.WriteLine($"ETAPPE {stages.Dequeue()}");
                if (watch.Elapsed.TotalSeconds >= seconds) break;
            }
            await Task.Delay(seconds == 60 ? 3000 : 30000);
        }
        Console.WriteLine($"DAUER_OK {seconds}");
    }
}
