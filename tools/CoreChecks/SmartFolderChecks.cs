// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class SmartFolderChecks
{
    internal static async Task<int> RunAsync()
    {
        var failed = 0;
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        SmartSourceKey inboxA = new("A", "INBOX"), inboxB = new("B", "INBOX"), archiveA = new("A", "Archiv");
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        var index = new SmartMailboxIndex();
        var first = Row(inboxA, 4, 1, now);
        var second = Row(inboxB, 4, 1, now.AddMinutes(2), isRead: true, isFlagged: true);
        var third = Row(archiveA, 4, 1, now.AddMinutes(-2), attachment: true);
        index.Apply(inboxA, new([first], true, 4, 1), false);
        index.Apply(inboxB, new([second], false, 4, 1), false);
        index.Apply(archiveA, new([third], false, 4, 1), false);
        Check("Übereinstimmende UIDs in mehreren Konten und Ordnern bleiben getrennt und chronologisch sortiert",
            index.Rows([inboxA, inboxB, archiveA], new()).Select(row => row.Identity).SequenceEqual([second.Identity, first.Identity, third.Identity]));
        Check("Kontenfilter und exakter Ordnerpfad werden in der gemeinsamen Bibliothek angewendet",
            index.Rows([inboxA, inboxB, archiveA], new() { AccountIds = ["A"], FolderPath = "Archiv" }).Single().Identity == third.Identity &&
            index.Rows([inboxA, inboxB], new() { AccountIds = [] }).Length == 0);
        Check("Absender, Empfänger, Betreff, Zeitraum, Lesestatus, Kennzeichnung und Anhang lassen sich kombinieren",
            index.Rows([inboxA, inboxB, archiveA], new() { Sender = "absender@", Recipient = "cc@", Subject = "SYNTHETISCH",
                Attachments = true, Read = SmartReadStatus.Unread, FromDate = day, ToDate = day }).Single().Identity == third.Identity &&
            index.Rows([inboxA, inboxB, archiveA], new() { Flagged = true, Read = SmartReadStatus.Read }).Single().Identity == second.Identity);
        var any = SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.All);
        var spam = new MailboxFolder("Junk", MailboxRole.Spam, true, true);
        var trash = new MailboxFolder("Trash", MailboxRole.Trash, true, true);
        var unverified = new MailboxFolder("Papierkorb", MailboxRole.Protected, true, true);
        Check("Normale virtuelle Ansichten schließen Spam, Papierkorb und unbestätigte Sonderordner aus",
            !any.IncludesFolder(spam, new()) && !any.IncludesFolder(trash, new()) && !any.IncludesFolder(unverified, new()));
        Check("Gemeinsamer Papierkorb und Gesendet-Ordner verlangen bestätigte auswählbare Serverrollen",
            SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.Trash).IncludesFolder(trash, new()) &&
            !SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.Trash).IncludesFolder(unverified, new()) &&
            !SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.Sent).IncludesFolder(new("Gesendet", MailboxRole.Sent, false, false), new()));

        var other = Row(inboxA, 4, 2, now.AddMinutes(4));
        index.Apply(inboxA, new([other, first], false, 4, 2), true);
        Check("Nachladen dedupliziert vollständige Identitäten und sortiert über Kontogrenzen hinweg",
            index.Rows([inboxA, inboxB], new()).Select(row => row.Identity).SequenceEqual([other.Identity, second.Identity, first.Identity]));
        var selection = new MailboxSelection();
        selection.Toggle(first.Identity, [first.Identity, second.Identity]);
        selection.Toggle(second.Identity, [first.Identity, second.Identity]);
        selection.Reconcile(null, index.Rows([inboxA, inboxB], new()).Select(row => row.Identity), false);
        Check("Nachladen erhält die kontoübergreifende Auswahl; Ausblenden entfernt betroffene Ziele",
            selection.Count == 2 && !selection.Contains(other.Identity));
        selection.Reconcile(null, [first.Identity], true);
        Check("Filterung entfernt ausgeblendete Auswahl dauerhaft", selection.Count == 1 && selection.Contains(first.Identity));
        var newGeneration = Row(inboxA, 6, 1, now);
        Check("UIDVALIDITY-Wechsel beim Nachladen verwirft die betroffene Quellliste",
            !index.Apply(inboxA, new([newGeneration], false, 6, 0), true) && !index.Owns(first.Identity) && index.Owns(second.Identity));
        Check("Fremde Konto-, Ordner- oder Generationseinträge können einer Quelle nicht zugeordnet werden",
            Fails(() => index.Apply(inboxA, new([second], false, 4), false)) &&
            Fails(() => index.Apply(inboxA, new([third], false, 4), false)) &&
            Fails(() => index.Apply(inboxA, new([first], false, 6), false)));
        Check("Gemischte Generationen im selben Quellordner werden vor dem Schreiben blockiert",
            Fails(() => SmartMailboxBatch.Group([first.Identity, newGeneration.Identity])));
        var groups = SmartMailboxBatch.Group([third.Identity, second.Identity, first.Identity, first.Identity]);
        Check("Sammelplan gruppiert nach Konto, echtem Ordner und Generation", groups.Length == 3 && groups.All(group => group.Uids.SequenceEqual([1u])));
        var accountA = new AccountConfig { Id = "A" };
        var accountB = new AccountConfig { Id = "B" };
        var plans = groups.Select(group => group.Mailbox.AccountId == "A" ?
            new SmartBatchPlan(accountA, group, new("Trash-A", 44, "A")) :
            new SmartBatchPlan(accountB, group, new("Trash-B", 50, "B"))).ToArray();
        var calls = new List<string>();
        var report = await SmartMailboxBatch.ExecuteAsync(plans, _ => true, (plan, _) =>
        {
            calls.Add(plan.Target!.Path);
            return plan.Source.Mailbox.Path == "Archiv" ? throw new IOException("Synthetischer Verbindungsabbruch") :
                Task.FromResult(new MailboxBatchResult(1, Confirmed: 1));
        }, null, CancellationToken.None);
        Check("Teilweiser Fehler wird als unklar je Gruppe ausgewiesen, andere Konten verwenden ihre eigenen Ziele",
            calls.SequenceEqual(["Trash-A", "Trash-A", "Trash-B"]) && report.Count(item => item.Result.Uncertain == 1) == 1 &&
            report.Count(item => item.Result.Complete) == 2);
        var rejected = await SmartMailboxBatch.ExecuteAsync([plans[0] with { Target = new("fremd", 5, "B") }],
            _ => true, (_, _) => throw new InvalidOperationException("Darf nicht starten"), null, CancellationToken.None);
        Check("Kontofremdes Verschiebeziel wird vor einem Schreibversuch ausgeschlossen", rejected[0].Result is { NotAttempted: 1, Uncertain: 0 });
        accountA.Paused = true;
        var paused = await SmartMailboxBatch.ExecuteAsync(plans, _ => true, (plan, _) =>
            plan.Account.Id == "A" ? throw new InvalidOperationException() : Task.FromResult(new MailboxBatchResult(1, Confirmed: 1)), null, CancellationToken.None);
        Check("Nach Vorschau pausiertes Konto wird nicht verändert", paused.Count(item => item.Result.NotAttempted == 1) == 2 && paused[2].Result.Complete);
        accountA.Paused = false;
        using var cancel = new CancellationTokenSource();
        var cancelled = await SmartMailboxBatch.ExecuteAsync(plans, _ => true, (_, _) =>
        {
            cancel.Cancel();
            return Task.FromResult(new MailboxBatchResult(1, Confirmed: 1));
        }, null, cancel.Token);
        Check("Abbruch erhält bereits bestätigte Aktionen und stoppt übrige Konten", cancelled[0].Result.Complete && cancelled.Skip(1).All(item => item.Result is { Cancelled: true, NotAttempted: 1 }));
        var same = plans[0];
        var uncertain = await SmartMailboxBatch.ExecuteAsync([same, same], _ => true, (_, _) =>
            Task.FromResult(new MailboxBatchResult(1, Uncertain: 1)), null, CancellationToken.None);
        Check("Unklare Schreibantwort wird in diesem Quellordner nicht erneut gesendet", uncertain[0].Result.Uncertain == 1 && uncertain[1].Result.NotAttempted == 1);

        var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
        var large = new SmartMailboxIndex();
        var stopwatch = Stopwatch.StartNew();
        var largeKeys = new List<SmartSourceKey>();
        for (var account = 0; account < 10; account++)
        {
            var key = new SmartSourceKey("test-" + account, "INBOX");
            largeKeys.Add(key);
            for (var offset = 0; offset < 1_000; offset += 20)
            {
                var page = Enumerable.Range(offset + 1, 20).Select(sequence => Row(key, 9, (uint)sequence,
                    now.AddMilliseconds(-sequence * 10 - account), isRead: sequence % 2 == 0)).ToArray();
                large.Apply(key, new(page, offset < 980, 9, offset + 20), offset > 0);
            }
        }
        var loadMs = stopwatch.Elapsed.TotalMilliseconds;
        stopwatch.Restart();
        var sorted = large.Rows(largeKeys, new());
        var sortMs = stopwatch.Elapsed.TotalMilliseconds;
        stopwatch.Restart();
        var filtered = large.Rows(largeKeys, new() { Read = SmartReadStatus.Unread });
        var filterMs = stopwatch.Elapsed.TotalMilliseconds;
        var memory = GC.GetTotalMemory(forceFullCollection: true) - memoryBefore;
        Check("Leistungstest verarbeitet 10.000 synthetische Nachrichten aus zehn Konten ohne Duplikate",
            large.Count == 10_000 && sorted.Length == 10_000 && sorted.Select(item => item.Identity).Distinct().Count() == 10_000 &&
            filtered.Length == 5_000 && sorted.Zip(sorted.Skip(1)).All(pair => pair.First.Date >= pair.Second.Date));
        Console.WriteLine(FormattableString.Invariant($"LEISTUNG: 10.000 Nachrichten, 10 Konten, 500 Seiten · Aufbau {loadMs:F2} ms · Zusammenführen und Sortieren {sortMs:F2} ms · Ungelesenfilter mit Sortierung {filterMs:F2} ms · verwalteter Speicherzuwachs {memory / (1024d * 1024):F2} MiB."));
        GC.KeepAlive(large);
        return failed;

        void Check(string title, bool result)
        {
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static MailSummary Row(SmartSourceKey key, uint generation, uint uid, DateTimeOffset when,
        bool isRead = false, bool isFlagged = false, bool attachment = false) => new()
    {
        AccountId = key.AccountId, FolderPath = key.Path, UidValidity = generation, Uid = uid,
        Date = when, Sender = "Synthetischer Absender", SenderAddress = "absender@example.invalid", Recipients = "an@example.invalid; cc@example.invalid",
        Subject = "Synthetische Nachricht", IsRead = isRead, IsFlagged = isFlagged, AttachmentNames = attachment ? ["test.txt"] : []
    };

    private static bool Fails(Action work)
    {
        try { work(); return false; }
        catch (MailboxChangedException) { return true; }
    }
}

