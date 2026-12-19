// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static partial class MessageWindowChecks
{
    private static async Task ExerciseRemainingAsync(Window window, AppearanceMode mode, SimulatedMailbox mailbox, AccountConfig first)
    {
        mailbox.FullTest = true;
        var unsuccessfulContextClicks = 0;
        var list = window.GetVisualDescendants().OfType<ListBox>().Single();
        await Go("INBOX · eins", 6);

        await RowAction(1, "Als ungelesen markieren");
        await Idle();
        Require(mailbox.LastAction == MailboxAction.Unread && mailbox.Executed[^1].Uids.SequenceEqual([1u]) &&
            HasFolderLabel("Posteingang (6)", "INBOX · eins"), "Der Ungelesen-Zähler wurde nach der bestätigten Einzelaktion nicht aktualisiert.");
        Passed("Rechtsklick-Einzelaktion und bestätigter Ungelesen-Zähler");

        await RowAction(2, "Kennzeichnung entfernen");
        await Idle();
        Require(mailbox.LastAction == MailboxAction.Unflag && !mailbox.Flagged(first.Id, "INBOX", 2) &&
            mailbox.Flagged(first.Id, "INBOX", 3), "Die Aktion änderte eine nicht ausgewählte Kennzeichnung.");
        Passed("Kennzeichnung einer Nachricht entfernt; ungewählte Kennzeichnung erhalten");

        mailbox.State(first.Id, "INBOX").Add(7);
        await Toolbar("Alle als gelesen markieren …");
        await Confirm(7);
        await Idle();
        Require(mailbox.Executed[^1].Uids.SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u, 7u]) &&
            HasFolderLabel("Posteingang", "INBOX · eins"), "Der gesamte Ordner bzw. sein Ungelesen-Zähler wurde nicht aktualisiert.");
        Passed("Ganzer Ordner einschließlich einer zuvor ungeladenen Nachricht als gelesen markiert");

        await RowAction(1, "Archivieren …");
        await Confirm(1);
        await Idle();
        Require(mailbox.State(first.Id, "Archive").Count == 1 && !mailbox.State(first.Id, "INBOX").Contains(1),
            "Die Nachricht wurde nicht im Archiv bestätigt.");

        await RowAction(2, "Verschieben …");
        await Choose("Projekt");
        await Confirm(1);
        await Idle();
        Require(mailbox.State(first.Id, "Projekt").Count == 1 && !mailbox.State(first.Id, "INBOX").Contains(2),
            "Die Nachricht wurde nicht im ausgewählten Zielordner bestätigt.");
        Passed("Archivieren und Verschieben in manuell gewählten Serverordner");

        await RowAction(3, "In den Papierkorb …");
        await Confirm(1);
        await Idle();
        var movedUid = mailbox.State(first.Id, "Trash").Single();
        await Go("Trash · eins", 1);
        await RowAction(movedUid, "Wiederherstellen …");
        await Choose("INBOX", alreadySelected: true);
        await Confirm(1);
        await Idle();
        Require(mailbox.State(first.Id, "Trash").Count == 0 && mailbox.State(first.Id, "INBOX").Count == 5,
            "Wiederherstellung in den früheren Ordner wurde nicht bestätigt.");
        Passed("Papierkorb und Wiederherstellung mit vorausgewähltem ursprünglichen Ordner");

        mailbox.State(first.Id, "Junk").UnionWith([81u, 82u]);
        await Go("Junk · eins", 2);
        await Toolbar("Spamordner leeren …");
        await Confirm(2);
        await Idle();
        Require(mailbox.PurgeCalls == 0 && mailbox.State(first.Id, "Junk").Count == 0 && mailbox.State(first.Id, "Trash").Count == 2,
            "Spamordner wurde nicht ausschließlich durch Verschieben geleert.");
        await Go("Trash · eins", 2);
        await Toolbar("Papierkorb leeren …");
        var permanent = await Confirmation(2);
        var apply = FindButton(permanent, "Endgültig löschen");
        Require(!apply.IsEnabled, "Endgültige Löschaktion war vor der Zusatzbestätigung aktiv.");
        const uint newlyArrived = 299;
        mailbox.State(first.Id, "Trash").Add(newlyArrived);
        Click(permanent, permanent.GetVisualDescendants().OfType<CheckBox>().Single());
        Click(permanent, apply);
        await Idle();
        Require(mailbox.PurgeCalls == 1 && mailbox.State(first.Id, "Trash").SetEquals([newlyArrived]) &&
            mailbox.State(first.Id, "Projekt").Count == 1, "Eine hinzugekommene Nachricht oder ein anderer Ordner wurde verändert.");
        Passed("Spam verschoben und Papierkorb nach Zusatzbestätigung geleert; später eingegangene und fremde Nachrichten geschützt");

        await Go("INBOX · eins", 5);
        mailbox.InterruptNextWrite = true;
        var writesBefore = mailbox.Executed.Count;
        await RowAction(4, "Als ungelesen markieren");
        await Idle();
        Require(mailbox.Executed.Count == writesBefore + 1 && window.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text?.Contains("1 unklar", StringComparison.Ordinal) == true), "Unklare Serverantwort wurde nicht richtig angezeigt.");
        Passed("Unklarer Schreibstatus nach simuliertem Abbruch angezeigt. Keine automatische Wiederholung.");

        mailbox.UseLargeInbox(first.Id);
        await Refresh(50);
        for (var index = 0; index < 3; index++)
        {
            Click(window, FindButton(window, "Weitere laden"));
            var count = Math.Min(50 * (index + 2), 180);
            await ExpectAsync(() => list.ItemCount == count, "Nachladen erreichte die erwartete Anzahl nicht.");
        }
        Require(list.GetVisualDescendants().OfType<ListBoxItem>().Count() < list.ItemCount,
            "Die große Nachrichtenliste wurde nicht virtualisiert.");
        var search = window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => AutomationProperties.GetName(box) == "Nachrichten durchsuchen");
        for (var index = 0; index < 8; index++)
        {
            search.Text = "kein Treffer";
            Click(window, FindButton(window, "Suchen"));
            Require(list.ItemCount == 0, "Schnelle Suche entfernte die Listenelemente nicht.");
            search.Text = "";
            Click(window, FindButton(window, "Suchen"));
            Require(list.ItemCount == 180, "Nach Entfernen der Suche fehlen Listeneinträge.");
        }
        Passed("180 Nachrichten seitenweise nachgeladen, sichtbare Container virtualisiert und Liste achtmal vollständig ersetzt");

        mailbox.FetchDelay = 350;
        Click(window, MainMenuInput.Command(window, "Alle Konten abrufen"));
        Require(!MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Der wiederholte Abruf läuft nicht.");
        await SelectSubject(176);
        await SelectSubject(179);
        await Idle();
        Require(list.Items.Cast<OfflineMailHeader>().Any(row => row.Summary.Uid == 179),
            "Die Nachrichtenliste fehlt nach gleichzeitigem Abruf.");
        Require((list.SelectedItem as OfflineMailHeader)?.Summary.Uid == 179, "Der gleichzeitige Abruf ersetzte die letzte Auswahl.");
        mailbox.FetchDelay = 18;
        await Refresh(50);
        await Refresh(50);
        Passed("Nachrichtenwechsel während eines Abrufs und zwei weitere Abrufe im selben Konto");
        Require(unsuccessfulContextClicks == 0, "Mindestens ein Rechtsklick musste über das Zeilenmenü weitergeprüft werden.");

        void Passed(string message) => Console.WriteLine($"BESTANDEN · {mode} · {message}");

        Task Idle() => ExpectAsync(() => MainMenuInput.Command(window, "Alle Konten abrufen").IsEnabled, "Die Nachrichtenaktion wurde nicht beendet.");

        async Task Refresh(int count)
        {
            Click(window, MainMenuInput.Command(window, "Alle Konten abrufen"));
            await Idle();
            await ExpectAsync(() => list.ItemCount == count, "Der Wiederholungsabruf hat eine unerwartete Nachrichtenanzahl.");
        }

        async Task Go(string tooltip, int count)
        {
            var folder = window.GetVisualDescendants().OfType<Button>().First(button =>
                ToolTip.GetTip(button) as string == tooltip);
            folder.BringIntoView();
            await Task.Delay(150);
            Click(window, folder);
            await Idle();
            await ExpectAsync(() => list.ItemCount == count, $"Der Ordner {tooltip} enthält im Test nicht {count} Nachrichten.");
        }

        bool HasFolderLabel(string label, string tooltip) => window.GetVisualDescendants().OfType<Button>().Any(button =>
            ToolTip.GetTip(button) as string == tooltip && AutomationProperties.GetName(button) is { } name &&
            (name == label || name == label + " · ausgewählt"));

        async Task<Control> SelectSubject(uint uid, bool click = true)
        {
            var summary = list.Items.Cast<OfflineMailHeader>().Single(item => item.Summary.Uid == uid);
            list.ScrollIntoView(summary);
            await Task.Delay(100);
            var text = list.GetVisualDescendants().OfType<TextBlock>()
                .First(element => element.IsEffectivelyVisible && element.Text == summary.Summary.Subject && element.Bounds.Width > 0);
            if (click) Click(window, text);
            return text;
        }

        async Task RowAction(uint uid, string title)
        {
            var clicked = await SelectSubject(uid, click: false);
            var menu = clicked.GetVisualAncestors().OfType<Control>().Select(control => control.ContextMenu).First(value => value is not null)!;
            foreach (var x in new[] { 8d, 25d, 50d })
            {
                var point = clicked.TranslatePoint(new Point(Math.Min(x, clicked.Bounds.Width / 2), clicked.Bounds.Height / 2), window);
                Require(point.HasValue, "Keine sichtbare Position für den Rechtsklick.");
                window.MouseMove(point!.Value, RawInputModifiers.None);
                window.MouseDown(point.Value, MouseButton.Right, RawInputModifiers.RightMouseButton);
                window.MouseUp(point.Value, MouseButton.Right, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                if (menu.IsOpen) break;
            }
            if (!menu.IsOpen)
            {
                unsuccessfulContextClicks++;
                Console.WriteLine($"FEHLER · {mode} · Rechtsklick auf Betreff öffnete das Kontextmenü nicht. Die Aktion wird getrennt über sein vorhandenes Zeilenmenü weiter geprüft.");
                var owner = clicked.GetVisualAncestors().OfType<Control>().First(control => ReferenceEquals(control.ContextMenu, menu));
                menu.Open(owner);
            }
            await ExecuteMenu(menu, title);
        }

        Task Toolbar(string title)
        {
            Click(window, MainMenuInput.Command(window, title));
            return Task.CompletedTask;
        }

        async Task ExecuteMenu(ContextMenu menu, string title)
        {
            await ExpectAsync(() => menu.IsOpen, $"Das Kontextmenü für {title} wurde nicht geöffnet.");
            var item = menu.Items.OfType<MenuItem>().Single(entry => (string?)entry.Header == title);
            Require(item.IsEnabled, $"Der Kontextmenüpunkt {title} ist deaktiviert.");
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Close();
        }

        async Task Choose(string path, bool alreadySelected = false)
        {
            await ExpectAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible && dialog.Title?.EndsWith("Zielordner") == true),
                "Der Zielordnerdialog fehlt.");
            var dialog = window.OwnedWindows.Single(item => item.IsVisible);
            var picker = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
            if (alreadySelected) Require((string?)picker.SelectedItem == path, "Der frühere Zielordner wurde nicht vorausgewählt.");
            else picker.SelectedItem = path;
            Click(dialog, FindButton(dialog, "Ziel übernehmen"));
        }

        async Task<Window> Confirmation(int count)
        {
            await ExpectAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible && dialog.Title?.EndsWith("Zielordner") != true),
                "Die Bestätigung fehlt.");
            var dialog = window.OwnedWindows.Single(item => item.IsVisible);
            Require(dialog.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == $"{count} Nachrichten sind betroffen."),
                "Die Anzahl in der Bestätigung stimmt nicht.");
            return dialog;
        }

        async Task Confirm(int count)
        {
            var dialog = await Confirmation(count);
            Click(dialog, FindButton(dialog, "Aktion bestätigen"));
        }
    }

    private static Button FindButton(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == name);

    private sealed partial class SimulatedMailbox
    {
        private readonly Dictionary<(string Account, string Path), HashSet<uint>> _messages = [];
        private readonly HashSet<MessageIdentity> _flagged = [];
        private TaskCompletionSource? _blockNextRead;
        private uint _nextUid = 200;
        private const int PageSize = 50;
        public int FetchDelay { get; set; } = 18;
        public bool FullTest { get; set; }
        public bool InterruptNextWrite { get; set; }
        public MailboxAction LastAction { get; private set; }

        private static readonly MailboxFolder[] Folders =
        [
            new("INBOX", MailboxRole.Inbox, true, true), new("Trash", MailboxRole.Trash, true, true),
            new("Archive", MailboxRole.Archive, true, true), new("Junk", MailboxRole.Spam, true, true),
            new("Projekt", MailboxRole.Custom, true, true)
        ];

        public HashSet<uint> State(string account, string path)
        {
            var key = (account, path);
            if (!_messages.TryGetValue(key, out var set))
                _messages[key] = set = path == "INBOX" ? [1u, 2u, 3u, 4u, 5u, 6u] : [];
            return set;
        }

        public bool Flagged(string account, string path, uint uid) => _flagged.Contains(new(new(account, path, 13), uid));

        private int DisplayUnread(string account, string path) =>
            State(account, path).Count(uid => !_read.Contains(new(new(account, path, 13), uid)));

        public Task BlockNextRead()
        {
            _blockNextRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _blockNextRead.Task;
        }

        public void UseLargeInbox(string account)
        {
            var inbox = State(account, "INBOX");
            inbox.Clear();
            inbox.UnionWith(Enumerable.Range(1, 180).Select(uid => (uint)uid));
        }

        private MailboxBatchResult Apply(MailboxSnapshot snapshot, MailboxAction action, MailboxTarget? target,
            ICollection<MoveReceipt>? receipts)
        {
            LastAction = action;
            if (InterruptNextWrite)
            {
                InterruptNextWrite = false;
                return new(snapshot.Uids.Count, Uncertain: snapshot.Uids.Count, Detail: "Synthetischer Verbindungsabbruch.");
            }
            foreach (var uid in snapshot.Uids)
            {
                var identity = new MessageIdentity(snapshot.Mailbox, uid);
                switch (action)
                {
                    case MailboxAction.Read: _read.Add(identity); break;
                    case MailboxAction.Unread: _read.Remove(identity); break;
                    case MailboxAction.Flag: _flagged.Add(identity); break;
                    case MailboxAction.Unflag: _flagged.Remove(identity); break;
                    case MailboxAction.Move:
                        Require(target is not null && snapshot.Mailbox.AccountId == target.AccountId, "Synthetisches Verschiebeziel ist ungültig.");
                        var next = new MessageIdentity(new(target!.AccountId, target.Path, target.Validity), ++_nextUid);
                        State(snapshot.Mailbox.AccountId, snapshot.Mailbox.Path).Remove(uid);
                        State(target.AccountId, target.Path).Add(next.Uid);
                        if (_read.Remove(identity)) _read.Add(next);
                        if (_flagged.Remove(identity)) _flagged.Add(next);
                        receipts?.Add(new(identity, next));
                        break;
                }
            }
            return new(snapshot.Uids.Count, snapshot.Uids.Count);
        }
    }
}
