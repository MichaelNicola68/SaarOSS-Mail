// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Reflection;
using MailKit;
using MailKit.Net.Imap;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using MailService = SaarOSS.Mail.Services.MailService;

internal static class MailboxAdapterChecks
{
    public static async Task<int> RunAsync()
    {
        var failed = 0;
        var source = new MailboxIdentity("synthetisch", "INBOX", 16);
        var original = new UniqueId(16, 5);
        var destination = new UniqueId(44, 80);
        var snapshot = new MailboxSnapshot(source, [original.Id]);
        var target = new MailboxTarget("Papierkorb", 44);
        var receipts = new List<MoveReceipt>();
        var trace = new List<string>();
        var targetFolder = Proxy(44, (method, args) =>
        {
            if (method != "FetchAsync" || ((IList<UniqueId>)args[0]!).Single() != destination)
                throw new InvalidOperationException("Unerwarteter Zugriff auf das Ziel.");
            trace.Add(method + ": Ziel");
            return Summaries(destination);
        });
        var emptied = false;
        var sourceFolder = Proxy(16, (method, args) =>
        {
            trace.Add(method + ": Quelle");
            var ids = (IList<UniqueId>)args[0]!;
            if (ids.Single() != original || ids.Single().Validity != 16) throw new InvalidOperationException("Falsche UID im Quellordner.");
            if (method == "FetchAsync") return emptied ? Summaries() : Summaries(original);
            if (method == "MoveToAsync" && args[1] is IMoveRequest request && ReferenceEquals(request.Destination, targetFolder))
            {
                emptied = true;
                return Task.FromResult(new UniqueIdMap([original], [destination]));
            }
            throw new InvalidOperationException("Unerwarteter Befehl für die Quelle.");
        });
        var result = await MailboxBatch.ExecuteAsync(snapshot, Adapter(sourceFolder, MailboxAction.Move, target, targetFolder, targetFolder, receipts));
        Check("MailKit-Adapter prüft Quell-UID, führt MOVE aus und liest Quelle und Ziel erneut",
            result.Complete && trace.SequenceEqual(["FetchAsync: Quelle", "MoveToAsync: Quelle", "FetchAsync: Quelle", "FetchAsync: Ziel"]));
        Check("Wiederherstellungszuordnung braucht bestätigte Ziel-UID und Ziel-UIDVALIDITY",
            receipts is [{ Source: { Mailbox.Validity: 16, Uid: 5 }, Destination: { Mailbox.Validity: 44, Uid: 80 } }]);

        trace.Clear();
        emptied = false;
        receipts.Clear();
        var replacedTarget = Proxy(50, (_, _) => throw new InvalidOperationException("Ziel darf nicht verwendet werden."));
        result = await MailboxBatch.ExecuteAsync(snapshot, Adapter(sourceFolder, MailboxAction.Move, target, replacedTarget, replacedTarget, receipts));
        Check("MailKit-Adapter blockiert MOVE bei geänderter Generation des Ziels",
            result.NotAttempted == 1 && trace.SequenceEqual(["FetchAsync: Quelle"]) && receipts.Count == 0);

        emptied = false;
        var noMapping = Proxy(16, (method, _) => method switch
        {
            "FetchAsync" => emptied ? Summaries() : Summaries(original),
            "MoveToAsync" => MarkMoved(),
            _ => throw new InvalidOperationException("Unerwarteter Befehl.")
        });
        result = await MailboxBatch.ExecuteAsync(snapshot, Adapter(noMapping, MailboxAction.Move, target, targetFolder, targetFolder, receipts));
        Check("MOVE ohne Zielzuordnung bleibt unklar und erzeugt keinen Wiederherstellungsverweis", result.Uncertain == 1 && receipts.Count == 0);

        var flags = MessageFlags.None;
        var flagsOnly = Proxy(16, (method, args) =>
        {
            if (method == "FetchAsync") return Task.FromResult<IList<IMessageSummary>>(
                [new MessageSummary(0) { UniqueId = original, Flags = flags }]);
            if (method == "StoreAsync" && args[1] is IStoreFlagsRequest request && request.Flags == MessageFlags.Seen)
            {
                flags = request.Action == StoreAction.Add ? MessageFlags.Seen : MessageFlags.None;
                return Task.FromResult<IList<UniqueId>>([]);
            }
            throw new InvalidOperationException("Unerwarteter Befehl in einer Statusaktion.");
        });
        var read = await MailboxBatch.ExecuteAsync(snapshot, Adapter(flagsOnly, MailboxAction.Read));
        var wasRead = flags == MessageFlags.Seen;
        var unread = await MailboxBatch.ExecuteAsync(snapshot, Adapter(flagsOnly, MailboxAction.Unread));
        Check("MailKit-Adapter setzt und entfernt nur Seen und bestätigt beide Zustände",
            read.Complete && wasRead && unread.Complete && flags == MessageFlags.None);

        using var unconfigured = new ImapClient();
        var require = typeof(MailService).GetMethod("RequireMove", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool rejected = false;
        try { require.Invoke(null, [unconfigured]); }
        catch (TargetInvocationException error) when (error.InnerException is MailboxRequestException) { rejected = true; }
        Check("Server ohne MOVE und UIDPLUS wird vor dem Verschieben blockiert", rejected);
        return failed;

        Task<UniqueIdMap> MarkMoved()
        {
            emptied = true;
            return Task.FromResult(new UniqueIdMap([], []));
        }

        IMailboxBatchTransport Adapter(IMailFolder folder, MailboxAction action, MailboxTarget? goal = null,
            IMailFolder? writeTo = null, IMailFolder? verify = null, ICollection<MoveReceipt>? history = null)
        {
            var type = typeof(MailService).GetNestedType("ImapBatchTransport", BindingFlags.NonPublic)!;
            return (IMailboxBatchTransport)Activator.CreateInstance(type, source, folder, action, MessageFlags.Seen,
                goal, writeTo, verify, history)!;
        }

        void Check(string title, bool pass)
        {
            if (!pass) failed++;
            Console.WriteLine($"{(pass ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static Task<IList<IMessageSummary>> Summaries(params UniqueId[] ids) => Task.FromResult<IList<IMessageSummary>>(
        ids.Select((uid, index) => (IMessageSummary)new MessageSummary(index) { UniqueId = uid }).ToArray());

    private static IMailFolder Proxy(uint validity, Func<string, object?[], object> call)
    {
        var folder = DispatchProxy.Create<IMailFolder, MockMailbox>();
        ((MockMailbox)(object)folder).Call = (name, args) => name == "get_UidValidity" ? validity : call(name, args);
        return folder;
    }

    public class MockMailbox : DispatchProxy
    {
        public Func<string, object?[], object>? Call { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call!(targetMethod!.Name, args ?? []);
    }
}
