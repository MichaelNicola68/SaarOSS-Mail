// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using MailKit;
using MailKit.Net.Imap;
using SaarOSS.Mail.Services;
using MailService = SaarOSS.Mail.Services.MailService;

internal static class TrashImapChecks
{
    public static async Task<int> RunAsync()
    {
        var failed = 0;
        var expected = new MailboxIdentity("synthetisch", "Trash", 16);
        var messages = new Dictionary<uint, MessageFlags> { [1] = MessageFlags.None, [2] = MessageFlags.Deleted, [9] = MessageFlags.None };
        var stores = new List<uint[]>();
        var purges = new List<uint[]>();
        var unknownCommand = false;
        var supported = true;
        var mailbox = DispatchProxy.Create<IMailFolder, MailboxAdapterChecks.MockMailbox>();
        ((MailboxAdapterChecks.MockMailbox)(object)mailbox).Call = (name, args) =>
        {
            if (name == "get_UidValidity") return 16u;
            if (args.Length == 0 || args[0] is not IList<UniqueId> ids || ids.Count == 0 || ids.Any(uid => uid.Validity != 16))
            {
                unknownCommand = true;
                throw new InvalidOperationException("Unerwarteter Befehl ohne konkrete bestätigte UID-Liste.");
            }
            if (name == "FetchAsync")
                return Task.FromResult<IList<IMessageSummary>>(ids.Where(uid => messages.ContainsKey(uid.Id))
                    .Select((uid, index) => (IMessageSummary)new MessageSummary(index) { UniqueId = uid, Flags = messages[uid.Id] }).ToArray());
            if (name == "StoreAsync" && args[1] is IStoreFlagsRequest { Flags: MessageFlags.Deleted, Action: StoreAction.Add })
            {
                stores.Add(ids.Select(uid => uid.Id).ToArray());
                foreach (var uid in ids) messages[uid.Id] |= MessageFlags.Deleted;
                return Task.FromResult<IList<UniqueId>>([]);
            }
            if (name == "ExpungeAsync" && args[1] is IExpungeRequest)
            {
                purges.Add(ids.Select(uid => uid.Id).ToArray());
                foreach (var uid in ids.Where(uid => messages[uid.Id].HasFlag(MessageFlags.Deleted))) messages.Remove(uid.Id);
                return Task.CompletedTask;
            }
            unknownCommand = true;
            throw new InvalidOperationException("Unerwarteter Befehl im Papierkorb.");
        };
        var type = typeof(MailService).GetNestedType("ImapTrashPurgeFolder", BindingFlags.NonPublic)!;
        var folder = (ITrashPurgeFolder)Activator.CreateInstance(type, mailbox, 16u, (Func<bool>)(() => supported))!;
        var result = await MailboxBatch.ExecuteAsync(new(expected, [1]), new TrashPurgeBatch(expected, folder));
        Check("MailKit verwendet nur die UID-Überladung von EXPUNGE mit der bestätigten Generation",
            result.Complete && !unknownCommand && stores.Single().SequenceEqual([1u]) && purges.Single().SequenceEqual([1u]));
        Check("Eine fremde bereits gelöschte UID behält ihre Löschmarkierung und bleibt im Ordner",
            messages.Count == 2 && messages[2] == MessageFlags.Deleted && messages[9] == MessageFlags.None);
        supported = false;
        try { await folder.PurgeMarkedAsync([2], CancellationToken.None); }
        catch (MailboxRequestException) { }
        Check("MailKit-Adapter verweigert ohne UIDPLUS auch einen direkten Aufruf der Löschmethode",
            purges.Count == 1 && messages.ContainsKey(2));
        using var unconfigured = new ImapClient();
        var inspect = typeof(MailService).GetMethod("InspectTrashPurgeSupportAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var unavailable = await (Task<TrashPurgeSupport>)inspect.Invoke(null, [unconfigured, null, CancellationToken.None])!;
        Check("IMAP-Verbindung ohne angekündigtes UIDPLUS wird als nicht unterstützt gemeldet", unavailable == TrashPurgeSupport.UidPlusMissing);
        return failed;

        void Check(string title, bool passed)
        {
            if (!passed) failed++;
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }
}
