// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Services;

internal static class MailboxActionTargetChecks
{
    public static int Run()
    {
        var mailbox = new MailboxIdentity("test-a", "INBOX", 16);
        var reader = new MessageIdentity(mailbox, 1);
        var clicked = new MessageIdentity(mailbox, 5);
        var stale = new MessageIdentity(mailbox with { Validity = 17 }, 5);
        var whole = new MailboxSnapshot(mailbox, [1, 2, 3]);
        var tests = new (string Name, bool Passed)[]
        {
            ("Geöffnete Nachricht ist ohne Häkchen genau ein Aktionsziel",
                MailboxActionTarget.Resolve(mailbox, 0, null, reader, null, false) == new MailboxActionTarget(MailboxActionScope.Reader, 1, reader)),
            ("Häkchen haben Vorrang vor Lesebereich und Kontextzeile",
                MailboxActionTarget.Resolve(mailbox, 2, null, reader, clicked, false) == new MailboxActionTarget(MailboxActionScope.Visible, 2)),
            ("Ein einziges Häkchen hat Vorrang vor einer anderen geöffneten Nachricht",
                MailboxActionTarget.Resolve(mailbox, 1, null, reader, null, false) == new MailboxActionTarget(MailboxActionScope.Visible, 1)),
            ("Kontextmenü verwendet ohne Häkchen die angeklickte UID",
                MailboxActionTarget.Resolve(mailbox, 0, null, reader, clicked, false) == new MailboxActionTarget(MailboxActionScope.ContextMenu, 1, clicked)),
            ("Bei veralteter Kontextzeile gibt es keinen stillen Ersatz durch den Leser",
                MailboxActionTarget.Resolve(mailbox, 0, null, reader, stale, false).Count == 0),
            ("Fehlende oder veraltete Leser-UID sperrt Aktionen",
                MailboxActionTarget.Resolve(mailbox, 0, null, null, null, false).Count == 0 &&
                MailboxActionTarget.Resolve(mailbox, 0, null, stale, null, false).Count == 0),
            ("Ordnerauswahl bleibt explizit und wird bei aktivem Filter nicht als Leseraktion weiterverwendet",
                MailboxActionTarget.Resolve(mailbox, 3, whole, reader, null, false) == new MailboxActionTarget(MailboxActionScope.WholeFolder, 3) &&
                MailboxActionTarget.Resolve(mailbox, 3, whole, reader, null, true).Count == 0),
            ("Ohne bestätigten Ordner wird kein Aktionsziel aufgelöst",
                MailboxActionTarget.Resolve(null, 2, null, reader, clicked, false).Count == 0)
        };
        var failing = 0;
        foreach (var test in tests)
        {
            Console.WriteLine($"{(test.Passed ? "BESTANDEN" : "FEHLER")}: {test.Name}");
            if (!test.Passed) failing++;
        }
        Console.WriteLine($"{tests.Length - failing}/{tests.Length} Prüfungen der Aktionszielwahl bestanden.");
        return failing;
    }
}
