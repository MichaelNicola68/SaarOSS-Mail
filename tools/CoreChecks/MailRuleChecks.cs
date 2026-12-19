// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class MailRuleChecks
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, MailboxFolder[]> Folders = new(StringComparer.Ordinal)
    {
        ["a"] = [new("INBOX", MailboxRole.Inbox, true, true), new("Archiv", MailboxRole.Archive, true, false),
            new("Spam", MailboxRole.Spam, true, false), new("Papierkorb", MailboxRole.Trash, true, false)],
        ["b"] = [new("INBOX", MailboxRole.Inbox, true, true), new("NurB", MailboxRole.Custom, true, false)]
    };
    private static readonly RuleCondition Invoice = new(RuleField.Subject, RuleComparison.Contains, "Rechnung");

    internal static async Task<int> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("SaarOSS-Regelpruefung-").FullName;
        var protector = new TestProtector();
        var store = new MailRuleStore(root, protector);
        var regular = Rule("Nur synthetisch", RuleActionKind.Read);
        var first = Sample(1);
        var second = Sample(2);
        var count = 0;
        var failed = 0;

        var combined = regular with { Conditions = [Invoice, new(RuleField.Body, RuleComparison.NotContains, "Vertraulich")] };
        Check("UND behandelt fehlenden Nurtext trotz Negativoperator als unbekannt", MailRuleEngine.Matches(combined, first, Now) == RuleMatch.Unknown);
        Check("ODER kann bei einer bestätigten Bedingung treffen, auch wenn eine andere unbekannt bleibt",
            MailRuleEngine.Matches(combined with { AllConditions = false }, first, Now) == RuleMatch.Yes);
        Check("Ein unbekannter ODER-Zweig ersetzt keinen fehlenden Treffer", MailRuleEngine.Matches(combined with { AllConditions = false },
            first with { Summary = Sample(8, subject: "Mitteilung").Summary }, Now) == RuleMatch.Unknown);
        Check("Numerische und inklusive UTC-Datumsgrenzen werden geprüft", MailRuleEngine.Matches(regular with { Conditions =
            [new(RuleField.Size, RuleComparison.Greater, "100"), new(RuleField.Date, RuleComparison.Between, "2026-12-09", "2026-12-09"),
                new(RuleField.AgeDays, RuleComparison.Equal, "1")] }, first, Now) == RuleMatch.Yes);
        Check("Kontakt, Anhangstyp und überprüfter OpenPGP-Status bleiben getrennte Bedingungen", MailRuleEngine.Matches(regular with { Conditions =
            [new(RuleField.SenderDomain, RuleComparison.Equal, "example.invalid"), new(RuleField.AttachmentType, RuleComparison.Equal, "text/plain"),
                new(RuleField.KnownContact, RuleComparison.Equal, "ja"), new(RuleField.ContactGroup, RuleComparison.Equal, "Testgruppe"),
                new(RuleField.Signature, RuleComparison.Equal, "Confirmed")] }, first with { KnownContact = true, ContactGroups = ["Testgruppe"],
                    Signature = OpenPgpSignatureStatus.Confirmed }, Now) == RuleMatch.Yes);
        Check("Nicht ausgewerteter Sicherheitsstatus bleibt bei Ungleichheitsprüfung unbekannt", MailRuleEngine.Matches(regular with { Conditions =
            [new(RuleField.SecurityStatus, RuleComparison.NotEqual, "Severe")] }, first with { SecurityStatus = PhishingStatus.Incomplete }, Now) == RuleMatch.Unknown);

        var archive = Rule("Archiv", RuleActionKind.Archive);
        var unread = Rule("Ungelesen", RuleActionKind.Unread);
        var flag = Rule("Flagge", RuleActionKind.Flag);
        var plan = Plan([regular, unread, archive, flag], [first]);
        Check("Reihenfolge verhindert gegenläufige Flags und Folgeaktionen nach einem geplanten Verschieben",
            plan.Steps.Select(step => step.Key.Action).SequenceEqual([RuleActionKind.Read, RuleActionKind.Archive]) && plan.Conflicts.Length == 1);
        var stop = Rule("Beenden", RuleActionKind.Stop);
        Check("Stopp unterbindet spätere Trefferaktionen", Plan([stop, regular], [first]).Steps.Length == 0);
        Check("Archivregel erkennt fehlendes Ziel ohne fremdes Konto", Plan([archive], [Sample(1, account: "b")]).Steps.Length == 0);
        Check("Manuelle Standardregel schließt pausierte Konten und Spam aus", Plan([regular], [first with { Active = false },
            Sample(2, folder: "Spam", role: MailboxRole.Spam)]).OutsideScope == 2);
        var smart = Guid.NewGuid();
        var scoped = regular with { Scope = new(["b"], "INBOX", true, smart) };
        Check("Smart-Regel nutzt virtuelle Zugehörigkeit mit Konto, echtem Ordner und gültiger Kennung",
            Plan([scoped], [first with { SmartFolders = [smart] }, Sample(1, account: "b") with { SmartFolders = [smart] }]).Steps.Single().Key.Message.Mailbox.AccountId == "b");
        Check("Schreibende Automatik wird bei der Validierung abgelehnt", Throws<InvalidDataException>(() =>
            MailRuleFormat.Validate(new(1, [regular with { Automatic = true }]))));
        var notice = Rule("Lokaler Hinweis", RuleActionKind.Notice) with { Automatic = true };
        Check("Automatik plant nur freigegebene lokale Hinweise", MailRuleEngine.Plan(Document(notice, regular), [first], Folders, Now, false,
            automatic: true).Steps.Single().Key.Action == RuleActionKind.Notice);

        var saved = store.Edit(Guid.Empty, new(1, [regular, archive, notice]));
        Check("Deaktivierte Regel lässt sich geschützt anlegen und mit Versionsschutz bearbeiten",
            store.Load().Definitions.Rules.First().Name == regular.Name && Throws<InvalidOperationException>(() => store.Edit(Guid.Empty, new(1, []))));
        var path = Path.Combine(root, MailRuleStore.FileName);
        Check("Geschützter Regelbestand enthält Namen und Suchwert nicht im Klartext", File.ReadAllBytes(path).AsSpan().IndexOf("Nur synthetisch"u8) < 0 &&
            File.ReadAllBytes(path).AsSpan().IndexOf("Rechnung"u8) < 0);
        Check("Entschlüsselung mit fremdem Testschlüssel schlägt fehl", Throws<CryptographicException>(() => new MailRuleStore(root, new TestProtector()).Load()));
        plan = MailRuleEngine.Plan(saved, [first, second], Folders, Now, false, regular.Id);
        Check("Simulation liest 2 Nachrichten ohne Änderung am Regelprotokoll", plan is { Matched: 2, Examined: 2 } && store.Load().History.Length == 0);

        var sent = 0;
        var approval = new RuleApproval(plan, new HashSet<MessageIdentity> { first.Summary.Identity }, false);
        var confirmed = await MailRuleExecution.ExecuteAsync(store, approval, (step, _) =>
        {
            sent++;
            return Task.FromResult(new RuleResult(step.Key.Message == first.Summary.Identity ? RuleActionState.Confirmed : RuleActionState.Failed,
                new RuleFlagUndo(MailboxAction.Unread, 42)));
        }, default);
        Check("Manueller Bestätigungsumfang schließt nicht markierte und später eingegangene Nachrichten aus", confirmed == 1 && sent == 1 &&
            await ThrowsAsync<InvalidOperationException>(() => MailRuleExecution.ExecuteAsync(store, approval, (_, _) => throw new Exception(), default)));
        Check("Bereits bestätigte Regeloperation wird auch bei neuer Vorschau nicht wiederholt",
            MailRuleEngine.Plan(store.Load(), [first, second], Folders, Now, false, regular.Id).Steps.Single().Key.Message == second.Summary.Identity);
        var entry = store.Load().History.Single();
        Check("Nur der bestätigte Kennzeichnungsbeleg kann einmal zur Rücknahme markiert werden", store.BeginUndo(entry.Id).Undo?.ModSequence == 42 &&
            Throws<InvalidOperationException>(() => store.BeginUndo(entry.Id)));
        store.FinishUndo(entry.Id, RuleActionState.Conflict);
        Check("Rücknahmekonflikt erhält den ursprünglichen Erfolg und sperrt eine unsichere Wiederholung",
            store.Load().History.Single() is { Status: RuleActionState.Confirmed, UndoOutcome: RuleActionState.Conflict, Undo: null });

        plan = MailRuleEngine.Plan(store.Load(), [second, Sample(3)], Folders, Now, false, archive.Id);
        sent = 0;
        confirmed = await MailRuleExecution.ExecuteAsync(store, new(plan, plan.Steps.Select(step => step.Key.Message).ToHashSet(), false), (_, _) =>
        { sent++; throw new IOException("Simulierte unklare Serverantwort"); }, default);
        Check("Unklare Serverantwort wird protokolliert und stoppt die Verarbeitung ohne Wiederholung", sent == 1 && confirmed == 0 &&
            store.Load().History.Last().Status == RuleActionState.Uncertain);
        var syntheticArchive = new MessageIdentity(new("a", "Archiv", 22), 90);
        var moved = Plan([archive], [first]).Steps.Single();
        var proof = new RuleLogEntry(Guid.NewGuid(), moved.Key, moved.Revision, moved.RuleName, moved.SourceRole, moved.Target, Now,
            RuleActionState.Confirmed, Destination: syntheticArchive);
        var back = new MailRule(Guid.NewGuid(), 1, "Rückweg", new([]), true, [Invoice], [new(RuleActionKind.Move, "INBOX")], true);
        Check("Verschiebebeleg unterbindet eine weitere Regelverschiebung derselben Nachricht",
            MailRuleEngine.Plan(Document(back) with { History = [proof] }, [Sample(90, folder: "Archiv", generation: 22, role: MailboxRole.Archive)],
                Folders, Now, false).Steps.Length == 0);
        var trash = Rule("Nur manuell in Papierkorb", RuleActionKind.Trash);
        Check("Papierkorbregel setzt zusätzliche Sicherheitsbestätigung voraus", Throws<InvalidOperationException>(() =>
            new RuleApproval(Plan([trash], [first]), new HashSet<MessageIdentity> { first.Summary.Identity }, false)));

        OfflineNetwork.SetOffline(true);
        try
        {
            var offline = MailRuleEngine.Plan(store.Load(), [Sample(5) with { IsLocal = true, Stale = true }], Folders, Now, false);
            var changes = 0;
            var applied = await MailRuleExecution.ExecuteAsync(store, new(offline, offline.Steps.Select(step => step.Key.Message).ToHashSet(), false),
                (_, _) => { changes++; throw new Exception(); }, default);
            Check("Offline-Simulation zeigt veraltete Kopien und löst keine Serveraktion aus", offline.Steps.Any(step => step.Stale) && changes == 0 && applied == 0);
            var localPlan = MailRuleEngine.Plan(store.Load(), [Sample(5) with { IsLocal = true }], Folders, Now, false, notice.Id);
            Check("Offline-Sicherheitshinweis ist rein lokal ausführbar", await MailRuleExecution.ExecuteAsync(store,
                new(localPlan, new HashSet<MessageIdentity> { localPlan.Steps.Single().Key.Message }, false), (_, _) => throw new Exception(), default) == 1);
        }
        finally { OfflineNetwork.SetOffline(false); }

        var transfer = Path.Combine(root, "synthetisch.saarrules");
        MailRuleFormat.Export(transfer, new(1, [notice]));
        var read = MailRuleFormat.ReadTransfer(transfer);
        Check("Regeltransfer übernimmt Regeln stets deaktiviert und lässt Duplikate unverändert", read.Rules.Single() is { Enabled: false, Automatic: false } &&
            MailRuleFormat.Merge(saved.Definitions, read.Rules).Rules.Length == saved.Definitions.Rules.Length);
        var damaged = Path.Combine(root, "manipuliert.saarrules");
        File.WriteAllText(damaged, "{\"Format\":1,\"Format\":1,\"Rules\":[]}");
        Check("Manipulierter JSON-Import mit doppeltem Feld wird abgelehnt", Throws<InvalidDataException>(() => MailRuleFormat.ReadTransfer(damaged)));
        var backup = Path.Combine(root, "regeln.smbak");
        var password = "Synthetisches Testkennwort 028"u8.ToArray();
        var hash = ProfileBackupFile.SaveNew(backup, new(Now) { Rules = saved.Definitions }, password);
        var restored = ProfileBackupFile.Read(backup, password);
        Check("Getrennte Regeln in der verschlüsselten Profilsicherung bleiben vollständig", restored.Areas == BackupAreas.Rules &&
            restored.Rules?.Rules.Length == 3 && hash == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(backup))) &&
            File.ReadAllBytes(backup).AsSpan().IndexOf("Rechnung"u8) < 0);
        Console.WriteLine($"{count - failed}/{count} Regelprüfungen bestanden.");
        return failed;

        void Check(string title, bool result)
        {
            count++;
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: Regel-Zentrum · {title}");
        }
    }

    internal static int Measure()
    {
        var rows = Enumerable.Range(1, 100000).Select(id => Sample((uint)id, subject: id % 997 == 0 ? "Rechnung Projekt A" : "Synthetische Mitteilung")).ToArray();
        var search = new SmartCriteria { Subject = "Rechnung" };
        using var process = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();
        var found = rows.Count(row => search.Matches(row.Summary));
        Console.WriteLine(FormattableString.Invariant($"Lokaler Betrefffilter: 100.000 synthetische Nachrichten · {found} Treffer · {watch.Elapsed.TotalMilliseconds:F2} ms."));
        foreach (var size in new[] { 1, 10, 50, 100 })
        {
            var rules = Enumerable.Range(0, size).Select(index => Rule($"Synthetisch {index}", RuleActionKind.Notice) with
                { Conditions = [index == 0 ? Invoice : new(RuleField.Subject, RuleComparison.Equal, $"Nirgends passende Regel {index}")] }).ToArray();
            var memory = GC.GetTotalAllocatedBytes();
            watch.Restart();
            var plan = MailRuleEngine.Plan(Document(rules), rows, Folders, Now, false);
            watch.Stop();
            process.Refresh();
            Console.WriteLine(FormattableString.Invariant($"{size} Regeln · {plan.Examined:N0} Nachrichten · {plan.Matched} Treffer · {watch.Elapsed.TotalMilliseconds:F2} ms · {GC.GetTotalAllocatedBytes() - memory:N0} B Allokationen · {process.PeakWorkingSet64:N0} B Peak-Prozessspeicher."));
            if (plan.Examined != rows.Length || plan.Matched != found || plan.PlanLimited) return 1;
        }
        return 0;
    }

    private static RulePlan Plan(MailRule[] rules, RuleMessage[] messages) => MailRuleEngine.Plan(Document(rules), messages, Folders, Now, false);
    private static RuleDocument Document(params MailRule[] rules) => new(Guid.NewGuid(), new(1, rules), []);
    private static MailRule Rule(string name, RuleActionKind action) => new(Guid.NewGuid(), 1, name, new([]), true, [Invoice], [new(action)], true);
    private static RuleMessage Sample(uint uid, string account = "a", string folder = "INBOX", uint generation = 11, string subject = "Rechnung Projekt A",
        MailboxRole role = MailboxRole.Inbox) => new(new MailSummary
    {
        AccountId = account, FolderPath = folder, UidValidity = generation, Uid = uid, Subject = subject, SenderAddress = "saaross@example.invalid",
        Size = 8192, Date = Now.AddDays(-1), Attachments = [new("2", "synthetisch.txt", 36, "text/plain", "7bit")], AttachmentNames = ["synthetisch.txt"]
    }, role);

    private static bool Throws<T>(Action action) where T : Exception
    { try { action(); return false; } catch (T) { return true; } }
    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    { try { await action(); return false; } catch (T) { return true; } }
}
