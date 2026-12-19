// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Services;

internal static class TrashPurgeChecks
{
    public static async Task<int> RunAsync()
    {
        var mailbox = new MailboxIdentity("synthetisch", "Trash", 16);
        var count = 0;
        var failed = 0;
        var snapshot = new MailboxSnapshot(mailbox, [1, 3]);
        var approved = TrashPurgeApproval.Confirm(snapshot, true);
        Check("Löschfreigabe ist an eine feste Menge gebunden und nur einmal verwendbar",
            ReferenceEquals(approved.TakeSnapshot(), snapshot) && Reject(() => approved.TakeSnapshot()));
        Check("Leerer Papierkorb und fehlende zusätzliche Bestätigung erzeugen keine Löschfreigabe",
            Reject(() => TrashPurgeApproval.Confirm(snapshot, false)) &&
            Reject(() => TrashPurgeApproval.Confirm(new(mailbox, []), true)));

        var folder = new Folder(Enumerable.Range(1, 7).Select(value => (uint)value));
        folder.Marked.Add(2);
        folder.Marked.Add(3);
        var result = await Execute(snapshot, folder);
        Check("Nur bestätigte UIDs verschwinden, auch wenn andere Nachrichten schon als gelöscht markiert waren",
            result.Complete && folder.Messages.SetEquals([2, 4, 5, 6, 7]) && folder.Marked.SetEquals([2]) &&
            folder.Stores.Single().SequenceEqual([1u, 3u]) && folder.Purges.Single().SequenceEqual([1u, 3u]));
        folder = new Folder([1, 2, 3, 4]);
        folder.Marked.Add(4);
        folder.MarkOverride = ids => ids.Where(uid => uid != 3).ToArray();
        result = await Execute(snapshot, folder);
        Check("Nur vom Server bestätigte Löschmarkierungen werden an die gezielte Löschung übergeben",
            result is { Confirmed: 1, Uncertain: 1 } && folder.Purges.Single().SequenceEqual([1u]) && folder.Messages.Contains(4));
        folder = new Folder([1, 2, 3]) { SupportsTargetedPurge = false };
        result = await Execute(snapshot, folder);
        Check("Ohne UIDPLUS werden weder Markierungen noch Löschoperationen gesendet",
            result.NotAttempted == 2 && folder.Stores.Count == 0 && folder.Purges.Count == 0);
        folder = new Folder([1, 2, 3]) { Validity = 17 };
        result = await Execute(snapshot, folder);
        Check("UIDVALIDITY-Wechsel vor dem Zugriff blockiert Löschung gleicher numerischer UIDs",
            result.NotAttempted == 2 && folder.Stores.Count == 0 && folder.Purges.Count == 0);
        folder = new Folder([1, 2, 3]);
        folder.AfterMark = () => folder.Validity++;
        result = await Execute(snapshot, folder);
        Check("UIDVALIDITY-Wechsel nach der Markierung stoppt vor UID EXPUNGE und meldet unklar",
            result.Uncertain == 2 && folder.Stores.Count == 1 && folder.Purges.Count == 0);
        folder = new Folder([1, 2, 3]);
        folder.AfterMark = () => folder.SupportsTargetedPurge = false;
        result = await Execute(snapshot, folder);
        Check("Verlust von UIDPLUS nach der Markierung führt zu keinem Ersatzverfahren",
            result.Uncertain == 2 && folder.Purges.Count == 0);
        folder = new Folder([1, 2, 3]) { BeforeFind = () => throw new IOException("Synthetischer Verbindungsabbruch") };
        result = await Execute(snapshot, folder);
        Check("Verbindungsabbruch bei der Vorprüfung lässt alle Nachrichten unangetastet",
            result.NotAttempted == 2 && result.Uncertain == 0 && folder.Stores.Count == 0);
        folder = new Folder([1, 2, 3]) { AfterMark = () => throw new IOException("Synthetischer Verbindungsabbruch") };
        result = await Execute(snapshot, folder);
        Check("Abbruch nach STORE meldet unklar und wiederholt keinen Befehl",
            result.Uncertain == 2 && folder.Stores.Count == 1 && folder.Purges.Count == 0);
        folder = new Folder([1, 2, 3]) { AfterPurge = () => throw new IOException("Keine Bestätigung nach UID EXPUNGE") };
        result = await Execute(snapshot, folder);
        Check("Verbindungsabbruch nach UID EXPUNGE ist unklar und wird nicht automatisch wiederholt",
            result.Uncertain == 2 && folder.Purges.Count == 1 && folder.Messages.SetEquals([2]));
        folder = new Folder(Enumerable.Range(1, 130).Select(value => (uint)value));
        folder.AfterPurge = () => { if (folder.Purges.Count == 2) throw new IOException("Unterbrochener zweiter Abschnitt"); };
        result = await Execute(new(mailbox, folder.Messages), folder);
        Check("Teilweiser Erfolg bewahrt die bestätigte Menge und hält den Rest an",
            result is { Confirmed: 64, Uncertain: 64, NotAttempted: 2 } && folder.Purges.Count == 2);
        folder = new Folder([1, 2, 3]);
        result = await Execute(snapshot, folder, new CancellationToken(canceled: true));
        Check("Abgebrochene Freigabe beginnt keine Löschaktion",
            result.Cancelled && folder.Stores.Count == 0 && folder.Purges.Count == 0);
        Console.WriteLine($"{count - failed}/{count} Prüfungen der Papierkorblogik bestanden.");
        return failed;

        async Task<MailboxBatchResult> Execute(MailboxSnapshot selected, Folder target, CancellationToken token = default) =>
            await MailboxBatch.ExecuteAsync(selected, new TrashPurgeBatch(mailbox, target), token: token);

        void Check(string title, bool passed)
        {
            count++;
            if (!passed) failed++;
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static bool Reject(Action test)
    {
        try { test(); return false; }
        catch (MailboxRequestException) { return true; }
    }

    private sealed class Folder(IEnumerable<uint> uids) : ITrashPurgeFolder
    {
        public readonly HashSet<uint> Messages = uids.ToHashSet();
        public readonly HashSet<uint> Marked = [];
        public readonly List<uint[]> Stores = [];
        public readonly List<uint[]> Purges = [];
        public uint Validity { get; set; } = 16;
        public bool SupportsTargetedPurge { get; set; } = true;
        public Func<uint[], uint[]> MarkOverride { get; set; } = ids => ids;
        public Action? BeforeFind { get; set; }
        public Action? AfterMark { get; set; }
        public Action? AfterPurge { get; set; }

        public Task<IReadOnlyList<uint>> FindAsync(uint[] requested, CancellationToken token)
        {
            BeforeFind?.Invoke();
            return Task.FromResult<IReadOnlyList<uint>>(requested.Where(Messages.Contains).ToArray());
        }

        public Task MarkDeletedAsync(uint[] requested, CancellationToken token)
        {
            Stores.Add(requested);
            Marked.UnionWith(MarkOverride(requested));
            AfterMark?.Invoke();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<uint>> FindMarkedAsync(uint[] requested, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<uint>>(requested.Where(Marked.Contains).ToArray());

        public Task PurgeMarkedAsync(uint[] requested, CancellationToken token)
        {
            Purges.Add(requested);
            Messages.ExceptWith(requested.Where(Marked.Contains));
            Marked.ExceptWith(requested);
            AfterPurge?.Invoke();
            return Task.CompletedTask;
        }
    }
}
