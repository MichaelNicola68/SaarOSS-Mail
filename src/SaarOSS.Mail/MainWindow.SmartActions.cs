// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private MailSummary[] SmartActionRows(MessageIdentity? contextual = null)
    {
        if (SelectedMessageCount > 0) return SelectedVisibleMessages();
        var row = contextual is { } id ? _visibleMessages.FirstOrDefault(message => message.Identity == id) : ActionReader;
        return row is not null && IsSelectableMessage(row) ? [row] : [];
    }

    private string? SmartActionRestriction(MailboxAction action, BatchDestination? destination, MessageIdentity? contextual = null)
    {
        if (OfflineNetwork.IsOffline || _readingOffline) return OfflineActionHint;
        if (_smartLoad is not null || _refreshInProgress) return "Warte, bis der laufende Abruf abgeschlossen ist.";
        return SmartActionRestrictionForRows(action, destination, SmartActionRows(contextual));
    }

    private string? SmartActionRestrictionForRows(MailboxAction action, BatchDestination? destination, IEnumerable<MailSummary> rows)
    {
        if (OfflineNetwork.IsOffline || _readingOffline) return OfflineActionHint;
        foreach (var group in rows.Select(row => new SmartSourceKey(row.AccountId, row.FolderPath)).Distinct())
        {
            if (!_smartByKey.TryGetValue(group, out var source) || SourceAccountForKey(group) is null)
                return "Mindestens ein Quellkonto ist pausiert oder nicht verfügbar.";
            if (_smartAccountNotes.ContainsKey(group.AccountId) || _smartSourceNotes.ContainsKey(group))
                return "Rufe den betroffenen Quellordner erneut ab, bevor du diese Aktion ausführst.";
            var role = source.Folder.Role;
            if (destination is { Restore: true } && role is not (MailboxRole.Spam or MailboxRole.Trash))
                return "Markiere nur Nachrichten aus bestätigten Spamordnern oder Papierkörben.";
            if (destination is { Role: MailboxRole.Spam, Restore: false } && role is (MailboxRole.Spam or MailboxRole.Trash))
                return "Nachrichten in Spamordnern oder Papierkörben können wiederhergestellt werden.";
            var reason = ActionRestriction(action, destination, role, ActiveSmartIndex.Get(group)?.Support);
            if (reason is not null) return $"{source.Account.DisplayName} / {group.Path} · {reason}";
        }
        return null;
    }

    private void BuildSmartMessageMenu(ContextMenu menu, MessageIdentity? contextual)
    {
        if (_mailboxWork is not null) return;
        var rows = SmartActionRows(contextual);
        if (rows.Length > 0)
        {
            Add("Als gelesen markieren", "Den Gelesen-Status am Server setzen.", MailboxAction.Read);
            Add("Als ungelesen markieren", "Den Gelesen-Status am Server entfernen.", MailboxAction.Unread);
            Add("Kennzeichnen", "Die Wichtigkeitskennzeichnung setzen.", MailboxAction.Flag);
            Add("Kennzeichnung entfernen", "Die Wichtigkeitskennzeichnung entfernen.", MailboxAction.Unflag);
            menu.Items.Add(new Separator());
            Add("Archivieren …", "In das Archiv des jeweiligen Kontos verschieben.", MailboxAction.Move, new(null, MailboxRole.Archive));
            Add("Verschieben …", "Ein Ziel im ursprünglichen Konto wählen.", MailboxAction.Move, new(null, MailboxRole.Custom));
            Add("Als Spam markieren …", "In den Spamordner des jeweiligen Kontos verschieben.", MailboxAction.Move, new(null, MailboxRole.Spam));
            Add("In den Papierkorb …", "In den Papierkorb des jeweiligen Kontos verschieben.", MailboxAction.Move, new(null, MailboxRole.Trash));
            Add("Wiederherstellen …", "Aus Spam oder Papierkorb in einen Ordner des ursprünglichen Kontos verschieben.", MailboxAction.Move,
                new(null, MailboxRole.Trash, Restore: true));
            if (rows.Length == 1 && _smartByKey.TryGetValue(new(rows[0].AccountId, rows[0].FolderPath), out var source))
            {
                Menu(menu, source.Folder.Role == MailboxRole.Trash ? "Tatsächlichen Papierkorb öffnen" : "Tatsächlichen Ordner öffnen",
                    "Zum ursprünglichen Konto und Ordner wechseln. Endgültiges Löschen ist nur im tatsächlichen Papierkorb möglich.", async () =>
                    {
                        if (FindNavigationItem(source.Account) is { } navigation)
                            await OpenMailboxAsync(navigation, source.Key.Path, refreshFolders: true);
                    }, _smartLoad is null && !_refreshInProgress);
            }
            menu.Items.Add(new Separator());
        }
        Menu(menu, "Sichtbare Nachrichten auswählen", "Nur die geladenen Zeilen der aktuellen Ansicht auswählen.",
            SelectVisibleMessages, _visibleMessages.Count > 0, "Strg+A");
        Menu(menu, "Auswahl aufheben", "Auswahl der sichtbaren Zeilen aufheben.", ClearMailboxSelection, SelectedMessageCount > 0, "Esc");

        void Add(string title, string tip, MailboxAction action, BatchDestination? destination = null)
        {
            var reason = SmartActionRestriction(action, destination, contextual);
            Menu(menu, title, reason ?? tip, async () => await RunSmartBatchAsync(title, action, destination, contextual), reason is null);
        }
    }

    private async Task RunSmartBatchAsync(string title, MailboxAction action, BatchDestination? destination, MessageIdentity? contextual)
    {
        if (_smartFolder is not { } folder || _mailboxWork is not null || SmartActionRestriction(action, destination, contextual) is not null) return;
        var rows = SmartActionRows(contextual);
        if (rows.Length == 0) return;
        var snapshot = rows.Select(row => row.Identity).ToHashSet();
        using var request = BeginMailboxWork();
        var token = request.Token;
        try
        {
            var plans = new List<SmartBatchPlan>();
            foreach (var group in SmartMailboxBatch.Group(snapshot))
            {
                token.ThrowIfCancellationRequested();
                var key = new SmartSourceKey(group.Mailbox.AccountId, group.Mailbox.Path);
                if (!_smartByKey.TryGetValue(key, out var source) || !ReferenceEquals(source.Account, SourceAccountForKey(key)))
                    throw new MailboxChangedException();
                var groupPlans = await PlanMailboxDestinationsAsync(source.Account, group, destination, token);
                if (groupPlans is null) { SetStatus("Vorgang vor Beginn abgebrochen.", false); return; }
                plans.AddRange(groupPlans.Select(plan => new SmartBatchPlan(source.Account, plan.Snapshot, plan.Target, source.Folder.Role)));
            }
            token.ThrowIfCancellationRequested();
            var preview = string.Join("\n\n", plans.GroupBy(plan => plan.Account.Id).Select(group =>
                $"{group.First().Account.DisplayName} <{group.First().Account.Email}> · {group.Sum(plan => plan.Source.Uids.Count):N0} Nachrichten\n" +
                string.Join("\n", group.Select(plan => $"{plan.Source.Mailbox.Path} → {plan.Target?.Path ?? plan.Source.Mailbox.Path} · {plan.Source.Uids.Count:N0}"))));
            var details = $"{title.TrimEnd(' ', '…')}\n\nAuswahl: {snapshot.Count:N0} · {plans.Select(plan => plan.Account.Id).Distinct().Count():N0} Konten\n" +
                "Bitte Quellordner, Zielordner und Anzahl je Konto überprüfen.";
            var field = new TextBox { Text = preview, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 42, MaxHeight = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            if (CreateMailboxDialog("Kontoübergreifende Serveraktion bestätigen", details, field,
                    "Nur die angezeigte Nachrichtenauswahl je Konto bearbeiten.", () => true, "Aktion ausführen", defaultAccept: false).ShowDialog() != true)
            { SetStatus("Vorgang vor Beginn abgebrochen.", false); return; }
            if (!ReferenceEquals(folder, _smartFolder) || !snapshot.SetEquals(SmartActionRows(contextual).Select(row => row.Identity)) ||
                SmartActionRestriction(action, destination, contextual) is not null) throw new MailboxChangedException();

            MailboxProgress.IsIndeterminate = false;
            MailboxProgress.Maximum = snapshot.Count;
            var progress = new Progress<int>(value =>
            {
                if (!ReferenceEquals(_mailboxWork, request)) return;
                MailboxProgress.Value = value;
                SetStatus($"Serveraktion · {value:N0} von {snapshot.Count:N0} ausgewertet", !token.IsCancellationRequested);
            });
            var outcomes = await SmartMailboxBatch.ExecuteAsync(plans, plan => ReferenceEquals(folder, _smartFolder) &&
                ReferenceEquals(plan.Account, SourceAccountForKey(new(plan.Source.Mailbox.AccountId, plan.Source.Mailbox.Path))) &&
                plan.Source.Uids.All(uid => ActiveSmartIndex.Owns(new(plan.Source.Mailbox, uid))), async (plan, cancel) =>
            {
                var receipts = new List<MoveReceipt>();
                var result = await _mailboxActions.ExecuteMailboxBatchAsync(plan.Account, plan.Source, action, plan.Target,
                    receipts: receipts, token: cancel, expectedSource: plan.ExpectedRole);
                RememberMoveOrigins(receipts);
                return result;
            }, progress, token);

            var totals = string.Join("\n\n", outcomes.GroupBy(item => item.Plan.Account.Id).Select(group =>
                $"{group.First().Plan.Account.DisplayName} <{group.First().Plan.Account.Email}>\n" +
                string.Join("\n", group.Select(item =>
                    $"{item.Plan.Source.Mailbox.Path} → {item.Plan.Target?.Path ?? item.Plan.Source.Mailbox.Path} · " +
                    $"{item.Result.Confirmed:N0} bestätigt · {item.Result.Missing:N0} fehlend · {item.Result.Uncertain:N0} unklar · {item.Result.NotAttempted:N0} nicht begonnen." +
                    (item.Result.Detail.Length > 0 ? $" {item.Result.Detail}" : "")))));
            var complete = outcomes.All(item => item.Result.Complete);
            foreach (var outcome in outcomes)
            {
                var key = new SmartSourceKey(outcome.Plan.Source.Mailbox.AccountId, outcome.Plan.Source.Mailbox.Path);
                if (!outcome.Result.Complete)
                {
                    if (outcome.Result.Uncertain > 0 || outcome.Result.Confirmed > 0 || outcome.Result.Missing > 0)
                        _smartSourceNotes[key] = "Nach dieser Serveraktion ist ein neuer Abruf nötig.";
                    continue;
                }
                foreach (var uid in outcome.Plan.Source.Uids)
                {
                    var id = new MessageIdentity(outcome.Plan.Source.Mailbox, uid);
                    ApplyConfirmedSmartChange(_smartIndex, id, action);
                    if (_smartServerIndex is { } server) ApplyConfirmedSmartChange(server, id, action);
                }
            }
            if (ReferenceEquals(folder, _smartFolder))
            {
                ClearMailboxSelection();
                ApplySmartRows();
            }
            var headline = token.IsCancellationRequested ? "Abgebrochen. Bereits bestätigte Änderungen bleiben erhalten." :
                complete ? "Alle Teilaktionen wurden bestätigt." : "Die Aktion wurde nur teilweise bestätigt. Prüfe die Ergebnisse je Konto.";
            SetStatus(headline, complete);
            if (!complete) _diagnostics.Warning("Kontoübergreifende Ordneraktion", "Mindestens eine Teilaktion wurde nicht vollständig bestätigt.");
            var report = new TextBox { Text = totals, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 42, MaxHeight = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            CreateMailboxDialog("Ergebnis der Serveraktion", headline, report, "Ergebnis schließen.", () => true, "Schließen").ShowDialog();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { SetStatus("Vorgang vor Beginn abgebrochen.", false); }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }

    private static void ApplyConfirmedSmartChange(SmartMailboxIndex index, MessageIdentity id, MailboxAction action)
    {
        if (action == MailboxAction.Move) { index.RemoveMessage(id); return; }
        if (index.Message(id) is not { } item) return;
        if (action is MailboxAction.Read or MailboxAction.Unread) item.IsRead = action == MailboxAction.Read;
        else if (action is MailboxAction.Flag or MailboxAction.Unflag) item.IsFlagged = action == MailboxAction.Flag;
    }
}

