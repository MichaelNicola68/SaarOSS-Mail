// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Models;

internal static class MailboxSelectionChecks
{
    public static int Run()
    {
        var mailbox = new MailboxIdentity("test-a", "INBOX", 16);
        MessageIdentity[] firstPage = [new(mailbox, 1), new(mailbox, 2), new(mailbox, 3), new(mailbox, 4)];
        var selection = new MailboxSelection();
        var failed = 0;
        var count = 0;
        selection.Toggle(firstPage[0], firstPage);
        selection.Toggle(firstPage[2], firstPage);
        selection.Toggle(firstPage[0], firstPage);
        Check("Kontrollkästchen ändern genau eine Kennung", selection.Count == 1 && selection.Contains(firstPage[2]));

        MessageIdentity[] order = [firstPage[1], firstPage[2], firstPage[0], firstPage[3]];
        selection.SelectRange(order, firstPage[3], additive: false);
        Check("Bereichsauswahl verwendet die sichtbare Sortierung", selection.Count == 2 && selection.Contains(firstPage[0]) &&
            selection.Contains(firstPage[3]));
        selection.SelectRange(order, firstPage[1], additive: true);
        Check("Erweiterte Bereichsauswahl erhält bereits ausgewählte Kennungen", selection.Count == 4);

        selection.SetVisible([firstPage[0], firstPage[2]]);
        MessageIdentity arrival = new(mailbox, 5);
        selection.Reconcile(mailbox, [arrival, firstPage[0], firstPage[2]], filtered: false);
        Check("Auffrischung behält bestätigte Kennungen bei geänderter Zeilenreihenfolge", selection.Count == 2 &&
            selection.Contains(firstPage[0]) && selection.Contains(firstPage[2]) && !selection.Contains(arrival));
        selection.Reconcile(mailbox, [firstPage[2]], filtered: true);
        selection.Reconcile(mailbox, firstPage, filtered: false);
        Check("Verdeckte Kennung wird nach Ende der Suche nicht erneut ausgewählt",
            selection.Count == 1 && selection.Contains(firstPage[2]) && !selection.Contains(firstPage[0]));

        selection.SelectWhole(new(mailbox, [1, 2, 3, 4, 10, 11]));
        selection.Reconcile(mailbox, [arrival, .. firstPage], filtered: false);
        Check("Feste Ordnerauswahl enthält weder neu geladene unbestätigte UIDs noch neue Nachrichten",
            selection.Count == 6 && !selection.Contains(arrival) && selection.Contains(new(mailbox, 11)));
        selection.Toggle(firstPage[2], firstPage);
        Check("Manuelle Checkbox schränkt erfassten gesamten Ordner sichtbar ein",
            selection.WholeFolder is null && selection.Count == 3 && !selection.Contains(new(mailbox, 11)));
        selection.SelectWhole(new(mailbox, [1, 2, 3, 4, 10, 11]));
        selection.Reconcile(mailbox, [firstPage[1]], filtered: true);
        Check("Filter beendet die Auswahl des gesamten Ordners", selection.WholeFolder is null && selection.Count == 0);

        selection.SetVisible(firstPage);
        var changed = mailbox with { Validity = 17 };
        selection.Reconcile(changed, firstPage.Select(item => new MessageIdentity(changed, item.Uid)), filtered: false);
        Check("Gleiche UIDs mit neuer UIDVALIDITY werden nicht als ausgewählt übernommen", selection.Count == 0);
        foreach (var other in new[] { mailbox with { Path = "Ablage" }, mailbox with { AccountId = "test-b" } })
        {
            selection.SetVisible(firstPage);
            selection.Reconcile(other, firstPage.Select(item => new MessageIdentity(other, item.Uid)), filtered: false);
            Check("Bisherige Auswahl wird bei Wechsel des " + (other.AccountId == mailbox.AccountId ? "Ordners" : "Kontos") + " verworfen",
                selection.Count == 0);
        }
        Check("Ältere ausgewählte UIDs außerhalb des ersten Abschnitts überspringen beim Nachladen keine Lücke",
            MailSummaryPage.CountConsecutiveNewest(99, Enumerable.Range(80, 20).Concat(Enumerable.Range(45, 20))) == 20);

        Console.WriteLine($"{count - failed}/{count} Prüfungen der unabhängigen Nachrichtenwahl bestanden.");
        return failed;

        void Check(string title, bool result)
        {
            count++;
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }
}
