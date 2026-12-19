// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using SaarOSS.Mail.Services;

internal static class MailboxWireChecks
{
    internal static async Task<int> RunAsync()
    {
        OfflineNetwork.SetOffline(false);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var flags = new Dictionary<uint, HashSet<string>>
        {
            [1] = [], [2] = [@"\Deleted"], [3] = [], [4] = []
        };
        var archive = new Dictionary<uint, HashSet<string>>();
        var commands = new List<string>();
        var server = PlayAsync(verification: false);
        using var imap = new ImapClient();
        try
        {
            // Nur der synthetische, vorangemeldete Loopback-Prüfserver verwendet Klartext.
            await imap.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
            await imap.Inbox.OpenAsync(FolderAccess.ReadWrite, token);
            var source = new MailboxIdentity("synthetisch", "INBOX", 16);
            var snapshot = new MailboxSnapshot(source, [1]);
            foreach (var (action, flag) in new[]
            {
                (MailboxAction.Read, MessageFlags.Seen), (MailboxAction.Unread, MessageFlags.Seen),
                (MailboxAction.Flag, MessageFlags.Flagged), (MailboxAction.Unflag, MessageFlags.Flagged)
            })
            {
                var adapter = new ReadOnlyMailTransport.ImapBatchTransport(imap, source, imap.Inbox, action, flag, null, null, null, null);
                var result = await MailboxBatch.ExecuteAsync(snapshot, adapter, token: token);
                Assert(result.Complete, $"Der IMAP-Server bestätigte {action} nicht vollständig: {result.Detail}");
                Console.WriteLine($"BESTANDEN · {action} wurde als UID-Änderung geschrieben und über UID FETCH bestätigt.");
            }
            // Der Transportadapter wird hier gegen eine isolierte Test-Mailbox geprüft.
            // Den Papierkorb als Serverrolle erzwingt die aufrufende Produktionsmethode zusätzlich.
            var purgeFolder = new ReadOnlyMailTransport.ImapTrashPurgeFolder(imap.Inbox, 16, () => true);
            var purge = await MailboxBatch.ExecuteAsync(snapshot, new TrashPurgeBatch(source, purgeFolder), token: token);
            Assert(purge.Complete && !flags.ContainsKey(1) && flags[2].SetEquals([@"\Deleted"]) && flags.ContainsKey(3),
                "Gezielte Löschung betraf nicht genau die bestätigte UID.");
            Assert(commands.Count(command => command.Equals("UID EXPUNGE 1", StringComparison.OrdinalIgnoreCase)) == 1 &&
                commands.All(command => !command.StartsWith("EXPUNGE", StringComparison.OrdinalIgnoreCase)),
                "Am IMAP-Server kam eine ungezielte Löschung an.");
            Console.WriteLine("BESTANDEN · UID EXPUNGE schützt ungewählte und bereits als gelöscht markierte Nachrichten.");

            var changed = new MailboxSnapshot(source with { Validity = 17 }, [2]);
            var rejected = await MailboxBatch.ExecuteAsync(changed, new TrashPurgeBatch(changed.Mailbox, purgeFolder), token: token);
            Assert(!rejected.Complete && rejected.Confirmed == 0 && flags.ContainsKey(2),
                "Geänderte UIDVALIDITY wurde nicht abgefangen.");
            Console.WriteLine("BESTANDEN · Geänderte UIDVALIDITY blockiert die Änderung vor einem Schreibbefehl.");

            var unsupported = new ReadOnlyMailTransport.ImapTrashPurgeFolder(imap.Inbox, 16, () => false);
            var unavailable = await MailboxBatch.ExecuteAsync(new(source, [2]), new TrashPurgeBatch(source, unsupported), token: token);
            Assert(!unavailable.Complete && flags.ContainsKey(2), "Fehlendes UIDPLUS hätte eine Nachricht gelöscht.");
            Console.WriteLine("BESTANDEN · Ohne bestätigtes UIDPLUS bleibt die Löschung gesperrt.");

            var verifyServer = PlayAsync(verification: true);
            using (var verifier = new ImapClient())
            {
                await verifier.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, SecureSocketOptions.None, token);
                var destination = await imap.GetFolderAsync("Archiv", token);
                var verification = await verifier.GetFolderAsync("Archiv", token);
                await verification.OpenAsync(FolderAccess.ReadOnly, token);
                var target = new MailboxTarget("Archiv", 17, source.AccountId);
                var receipts = new List<MoveReceipt>();
                var move = new ReadOnlyMailTransport.ImapBatchTransport(imap, source, imap.Inbox, MailboxAction.Move,
                    MessageFlags.Flagged, target, destination, verification, receipts);
                var moved = await MailboxBatch.ExecuteAsync(new(source, [4]), move, token: token);
                Assert(moved.Complete && !flags.ContainsKey(4) && archive.ContainsKey(44) &&
                    receipts.SingleOrDefault()?.Destination == new MessageIdentity(new(source.AccountId, "Archiv", 17), 44),
                    $"UID MOVE wurde in Quelle und Ziel nicht vollständig bestätigt: {moved.Detail}");
                Console.WriteLine("BESTANDEN · Direktes UID MOVE wird im Ziel und in der Quelle geprüft und liefert die neue UID.");
                await verifier.DisconnectAsync(false, token);
            }
            await verifyServer;

            var broken = new ReadOnlyMailTransport.ImapBatchTransport(imap, source, imap.Inbox,
                MailboxAction.Read, MessageFlags.Seen, null, null, null, null);
            var interruption = await MailboxBatch.ExecuteAsync(new(source, [3]), broken, token: token);
            Assert(interruption.Uncertain == 1 && interruption.Confirmed == 0 &&
                commands.Count(command => command.StartsWith("UID STORE 3 ", StringComparison.Ordinal)) == 1,
                "Eine unterbrochene Änderung wurde fälschlich bestätigt oder wiederholt.");
            Console.WriteLine("BESTANDEN · Verbindungsabbruch nach UID STORE wird als unklar gemeldet und nicht automatisch wiederholt.");
            await server;
            return 0;
        }
        finally
        {
            await limit.CancelAsync();
            try { await server; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task PlayAsync(bool verification)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
            const string capabilities = "IMAP4rev1 UIDPLUS MOVE";
            await writer.WriteLineAsync($"* PREAUTH [CAPABILITY {capabilities}] Bereit");
            while (await reader.ReadLineAsync(token) is { } line)
            {
                var pair = line.Split(' ', 2);
                var tag = pair[0];
                var command = pair[1];
                if (!verification) commands.Add(command);
                var fields = command.Split(' ', 5);
                if (fields[0] == "CAPABILITY") await writer.WriteLineAsync($"* CAPABILITY {capabilities}");
                else if (fields[0] == "LIST")
                {
                    if (command.Contains("Archiv", StringComparison.Ordinal)) await writer.WriteLineAsync("* LIST (\\Archive) \"/\" Archiv");
                    else await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" INBOX");
                }
                else if (fields[0] is "SELECT" or "EXAMINE")
                {
                    await writer.WriteLineAsync("* FLAGS (\\Seen \\Flagged \\Deleted)");
                    await writer.WriteLineAsync("* OK [PERMANENTFLAGS (\\Seen \\Flagged \\Deleted)] Verfuegbar");
                    await writer.WriteLineAsync(verification ? "* 0 EXISTS" : "* 4 EXISTS");
                    await writer.WriteLineAsync("* 0 RECENT");
                    await writer.WriteLineAsync(verification ? "* OK [UIDVALIDITY 17] Bestaetigt" : "* OK [UIDVALIDITY 16] Bestaetigt");
                    await writer.WriteLineAsync($"{tag} OK [{(verification ? "READ-ONLY" : "READ-WRITE")}] Ausgewaehlt");
                    continue;
                }
                else if (fields[0] == "STATUS")
                    await writer.WriteLineAsync("* STATUS Archiv (UIDVALIDITY 17)");
                else if (fields[0] == "UID" && fields[1] == "FETCH")
                {
                    var uid = uint.Parse(fields[2]);
                    var mailbox = verification ? archive : flags;
                    if (mailbox.TryGetValue(uid, out var existing))
                    {
                        var sequence = mailbox.Keys.Order().ToList().IndexOf(uid) + 1;
                        var response = command.Contains("FLAGS", StringComparison.Ordinal) ? $" FLAGS ({string.Join(' ', existing)})" : "";
                        await writer.WriteLineAsync($"* {sequence} FETCH (UID {uid}{response})");
                    }
                }
                else if (fields[0] == "UID" && fields[1] == "STORE")
                {
                    var uid = uint.Parse(fields[2]);
                    var flag = fields[4].Trim('(', ')');
                    if (fields[3].StartsWith('+')) flags[uid].Add(flag);
                    else flags[uid].Remove(flag);
                    if (uid == 3) return;
                }
                else if (command == "UID EXPUNGE 1")
                {
                    flags.Remove(1);
                    await writer.WriteLineAsync("* 1 EXPUNGE");
                }
                else if (fields[0] == "UID" && fields[1] == "MOVE" && fields[2] == "4")
                {
                    archive.Add(44, flags[4]);
                    flags.Remove(4);
                    await writer.WriteLineAsync("* OK [COPYUID 17 4 44] Verschoben");
                    await writer.WriteLineAsync("* 3 EXPUNGE");
                }
                else throw new InvalidDataException("Der Prüfserver hat einen unerwarteten IMAP-Befehl empfangen: " + command);
                await writer.WriteLineAsync(tag + " OK Bestaetigt");
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
