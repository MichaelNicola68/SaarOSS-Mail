// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class MailboxChecks
{
    public static async Task<int> RunAsync()
    {
        var failed = 0;
        var count = 0;
        var source = new MailboxIdentity("synthetisch", "INBOX", 100);
        var snapshot = new MailboxSnapshot(source, Enumerable.Range(1, 150).Select(i => (uint)i));
        Check("Geladene Auswahl dedupliziert, sortiert und eingefroren", () =>
        {
            uint[] ids = [8, 3, 8];
            var selection = new MailboxSnapshot(source, ids);
            ids[0] = 9;
            return selection.Uids.SequenceEqual(new uint[] { 3, 8 });
        });
        Check("Kein optionaler Platzhalter für UIDVALIDITY oder UID", () =>
            Reject(() => new MailboxSnapshot(source with { Validity = 0 }, [1])) &&
            Reject(() => new MailboxSnapshot(source, [0])));
        Check("Grenze für große E-Mail-Ordner gilt auch bei wiederholten Kennungen", () =>
            Reject(() => new MailboxSnapshot(source, Enumerable.Repeat(1u, MailboxSnapshot.Limit + 1))));
        Check("Konto- oder Ordnerwechsel blockiert eine veraltete Auswahl", () =>
            Reject(() => MailboxSnapshot.FromSelection("anderes", source.Path, [Message(1)])) &&
            Reject(() => MailboxSnapshot.FromSelection(source.AccountId, "Ablage", [Message(1)])));
        Check("Gemischte UID-Generationen werden verworfen", () =>
        {
            var replaced = Message(8);
            replaced.UidValidity++;
            return Reject(() => MailboxSnapshot.FromSelection(source.AccountId, source.Path, [Message(42), replaced]));
        });
        Check("Gefilterte Auswahl enthält ausschließlich übergebene sichtbare Nachrichten", () =>
            MailboxSnapshot.FromSelection(source.AccountId, source.Path, Enumerable.Range(1, 6)
                .Select(id => Message((uint)id)).Where(message => message.Uid % 2 == 0)).Uids.SequenceEqual(new uint[] { 2, 4, 6 }));

        var server = new Stub { Validity = 101 };
        var result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Geänderte UIDVALIDITY vor der Aktion verhindert jede Änderung",
            () => result.NotAttempted == 150 && server.Attempts.Count == 0 && result.Detail.Contains("Kennungen"));
        server = new();
        server.Find = ids => { server.Validity++; return ids; };
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("UIDVALIDITY-Wechsel während der Nachprüfung verhindert jede Änderung",
            () => result.NotAttempted == 150 && server.Attempts.Count == 0);

        server = new() { Find = ids => ids.Where(uid => uid != 15).Append(5_000u).ToArray() };
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Nachträglich eingegangene und entfernte Nachrichten werden nicht verändert",
            () => result is { Confirmed: 149, Missing: 1, Uncertain: 0, NotAttempted: 0 } &&
                server.Attempts.All(batch => batch.Length <= 64) &&
                server.Attempts.SelectMany(batch => batch).All(uid => uid != 15 && uid <= 150));

        var large = new MailboxSnapshot(source, Enumerable.Range(1, MailboxSnapshot.Limit).Select(i => (uint)i));
        server = new();
        result = await MailboxBatch.ExecuteAsync(large, server);
        Check("100.000 synthetische Nachrichten vollständig in begrenzten Gruppen bearbeitet",
            () => result.Complete && server.Attempts.Count == 1563 && server.Attempts[^1].Length == 32);

        server = new();
        server.Write = ids => server.Attempts.Count == 1 ? new(ids.Length, 0, 0) : new(10, 0, ids.Length - 10, "Teilantwort");
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Teilantwort erhält bestätigte Abschnitte und stoppt ohne automatische Wiederholung",
            () => result is { Confirmed: 74, Uncertain: 54, NotAttempted: 22, Complete: false } && server.Attempts.Count == 2);

        server = new() { Find = _ => throw new IOException("Synthetischer Verbindungsabbruch vor dem Befehl") };
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Verbindungsabbruch bei der Leseprüfung beginnt keine Änderung",
            () => result is { Confirmed: 0, Uncertain: 0, NotAttempted: 150 } && server.Attempts.Count == 0);
        server = new() { Write = _ => throw new IOException("Synthetischer Verbindungsabbruch während des Schreibens") };
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Verbindungsabbruch während eines Schreibbefehls meldet unklare Ergebnisse",
            () => result is { Confirmed: 0, Uncertain: 64, NotAttempted: 86 } && server.Attempts.Count == 1);
        server = new() { Write = _ => new(4, 0, 0) };
        result = await MailboxBatch.ExecuteAsync(snapshot, server);
        Check("Nicht vollständige Serverantwort wird vollständig als unklar gewertet",
            () => result is { Confirmed: 0, Uncertain: 64, NotAttempted: 86 } && server.Attempts.Count == 1);

        using var cancel = new CancellationTokenSource();
        server = new() { Write = ids => { cancel.Cancel(); return new(ids.Length, 0, 0); } };
        result = await MailboxBatch.ExecuteAsync(snapshot, server, token: cancel.Token);
        Check("Abbruch nach bestätigter Gruppe erhält die belegten Änderungen",
            () => result is { Cancelled: true, Confirmed: 64, Uncertain: 0, NotAttempted: 86 } && server.Attempts.Count == 1);
        server = new();
        result = await MailboxBatch.ExecuteAsync(snapshot, server, token: cancel.Token);
        Check("Vorher abgebrochene Aktion beginnt keinen Schreibvorgang", () => result.Cancelled && server.Attempts.Count == 0);
        Check("Befehlsmodell bietet nur Gelesenstatus, Kennzeichnungen und Verschieben",
            () => Enum.GetValues<MailboxAction>().SequenceEqual([MailboxAction.Read, MailboxAction.Unread, MailboxAction.Flag, MailboxAction.Unflag, MailboxAction.Move]));

        Console.WriteLine($"{count - failed}/{count} Prüfungen der Nachrichtenverwaltung bestanden.");
        return failed;

        MailSummary Message(uint uid) => new() { AccountId = source.AccountId, FolderPath = source.Path, UidValidity = source.Validity, Uid = uid };
        void Check(string title, Func<bool> test)
        {
            count++;
            var pass = test();
            if (!pass) failed++;
            Console.WriteLine($"{(pass ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static bool Reject(Action test)
    {
        try { test(); return false; }
        catch (InvalidDataException) { return true; }
    }

    private sealed class Stub : IMailboxBatchTransport
    {
        public uint Validity { get; set; } = 100;
        public Func<uint[], uint[]> Find { get; set; } = ids => ids;
        public Func<uint[], MailboxStep> Write { get; set; } = ids => new(ids.Length, 0, 0);
        public List<uint[]> Attempts { get; } = [];
        public Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token) => Task.FromResult<IReadOnlyList<uint>>(Find(uids));
        public Task<MailboxStep> ApplyAsync(uint[] uids, CancellationToken token)
        {
            Attempts.Add(uids);
            return Task.FromResult(Write(uids));
        }
    }
}
