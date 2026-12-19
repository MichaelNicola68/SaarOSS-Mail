// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private CancellationTokenSource? _mailboxWork;
    private readonly Dictionary<MessageIdentity, MailboxIdentity> _moveOrigins = [];
    private readonly record struct BatchDestination(string? Path, MailboxRole Role, bool Restore = false);

    private CancellationTokenSource BeginMailboxWork()
    {
        _mailboxWork = new CancellationTokenSource();
        MailboxProgress.Value = 0;
        MailboxProgress.IsIndeterminate = true;
        MailboxProgress.Visibility = CancelMailboxActionButton.Visibility = Visibility.Visible;
        CancelMailboxActionButton.IsEnabled = true;
        UpdateMailboxSelection();
        return _mailboxWork;
    }

    private void EndMailboxWork()
    {
        _mailboxWork = null;
        MailboxProgress.Visibility = CancelMailboxActionButton.Visibility = Visibility.Collapsed;
        UpdateMailboxSelection();
    }

    private void CancelMailboxAction_Click(object sender, RoutedEventArgs e)
    {
        _mailboxWork?.Cancel();
        CancelMailboxActionButton.IsEnabled = false;
        SetStatus("Abbruch angefordert. Bereits bestätigte Änderungen bleiben erhalten.", false);
    }

    private static ContextMenu BuildContext(FrameworkElement owner)
    {
        var menu = owner.ContextMenu ??= new ContextMenu();
        menu.Items.Clear();
        return menu;
    }

    private static void Menu(ContextMenu menu, string title, string tip, Action run, bool enabled = true, string shortcut = "")
    {
        var item = new MenuItem { Header = title, ToolTip = tip, IsEnabled = enabled, InputGestureText = shortcut };
        ToolTipService.SetShowOnDisabled(item, true);
        item.Click += (_, _) => run();
        menu.Items.Add(item);
    }

    private void SelectionMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildContext(SelectionMenuButton);
        BuildMessageMenu(menu);
        menu.PlacementTarget = SelectionMenuButton;
        menu.IsOpen = true;
    }

    private void ToolbarMessageMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildContext(MailboxMoreButton);
        BuildMessageMenu(menu);
        if (menu.Items.Count == 0) Menu(menu, "Keine Nachricht ausgewählt", "Öffne oder markiere zuerst Nachrichten.", () => { }, enabled: false);
        menu.PlacementTarget = MailboxMoreButton;
        menu.IsOpen = true;
    }

    private void MessageMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        var context = e.CursorLeft < 0 ? null : _pendingMessageContext;
        _pendingMessageContext = null;
        BuildMessageMenu(BuildContext(MessageList), context);
        if (MessageList.ContextMenu.Items.Count == 0) e.Handled = true;
    }

    private void BuildMessageMenu(ContextMenu menu, MessageIdentity? contextual = null)
    {
        if (InSmartFolder) { BuildSmartMessageMenu(menu, contextual); AddMessageAddressMenu(menu, contextual); AddRuleMenu(menu, contextual); return; }
        if (_selectedAccount is not { } account || _mailboxWork is not null) return;
        var available = CurrentActionTarget(contextual).Count > 0;
        var folder = FindNavigationItem(account)?.Folders.FirstOrDefault(entry => entry.Path == _currentFolder);
        var role = folder?.Role ?? MailboxRole.Protected;
        var hasVisible = MessageList.Items.Count > 0;
        if (available)
        {
            MessageAction("Als gelesen markieren", "Den Gelesen-Status am Server setzen.", MailboxAction.Read);
            MessageAction("Als ungelesen markieren", "Den Gelesen-Status am Server entfernen.", MailboxAction.Unread);
            MessageAction("Kennzeichnen", "Die Wichtigkeitskennzeichnung setzen.", MailboxAction.Flag);
            MessageAction("Kennzeichnung entfernen", "Die Wichtigkeitskennzeichnung entfernen.", MailboxAction.Unflag);
            menu.Items.Add(new Separator());
            if (role != MailboxRole.Archive) Move("Archivieren …", "In den vom Server erkannten Archivordner verschieben.", new(null, MailboxRole.Archive));
            Move("Verschieben …", "Einen anderen Ordner dieses Kontos auswählen.", new(null, MailboxRole.Custom));
            if (role != MailboxRole.Spam && role != MailboxRole.Trash) Move("Als Spam markieren …", "In den vom Server erkannten Spamordner verschieben.", new(null, MailboxRole.Spam));
            if (role is MailboxRole.Spam or MailboxRole.Trash) Move(role == MailboxRole.Spam ? "Aus Spam wiederherstellen …" : "Wiederherstellen …",
                "Bekannte Herkunft verwenden. Für Nachrichten ohne sichere Zuordnung das Ziel wählen.", new(null, role, Restore: true));
            if (role != MailboxRole.Trash) Move("In den Papierkorb …", "In den vom Server erkannten Papierkorb verschieben.", new(null, MailboxRole.Trash));
            menu.Items.Add(new Separator());
        }
        if (role == MailboxRole.Trash)
        {
            AddTrashActions(menu, account, _currentFolder, available, contextual);
            menu.Items.Add(new Separator());
        }
        Menu(menu, "Sichtbare Nachrichten auswählen", "Nur die geladenen Zeilen der aktuellen Ansicht auswählen.", SelectVisibleMessages, hasVisible, "Strg+A");
        Menu(menu, "Auswahl aufheben", "Auswahl der sichtbaren Zeilen und eine erfasste Ordnerauswahl aufheben.", ClearMailboxSelection, SelectedMessageCount > 0, "Esc");
        if (!HasListFilter)
            Menu(menu, "Gesamten Ordner auswählen …", "Alle Nachrichten im Ordner vom Server erfassen, auch noch ungeladene.", async () => await SelectWholeMailboxAsync(account, _currentFolder));

        AddMessageAddressMenu(menu, contextual);
        AddRuleMenu(menu, contextual);

        void MessageAction(string title, string tip, MailboxAction action, BatchDestination? destination = null)
        {
            var restriction = ServerActionRestriction(action, destination);
            Menu(menu, title, restriction ?? tip, async () => await RunSelectedMailboxBatchAsync(title, action, destination, contextual),
                restriction is null);
        }
        void Move(string title, string tip, BatchDestination target) => MessageAction(title, tip, MailboxAction.Move, target);
    }

    private void AddRuleMenu(ContextMenu menu, MessageIdentity? contextual)
    {
        if (_mailboxWork is not null) return;
        var scope = SelectedMessageCount > 0 ? RuleInputScope.Checked : RuleInputScope.Current;
        Menu(menu, "Regel-Zentrum für die Auswahl …", "Ausschließlich die markierten Nachrichten oder die angeklickte Nachricht in einer Vorschau prüfen.",
            async () => await OpenRulesAsync(this, scope, contextual));
    }

    private string? ServerActionRestriction(MailboxAction action, BatchDestination? destination = null)
    {
        if (OfflineNetwork.IsOffline || _readingOffline) return OfflineActionHint;
        if (InSmartFolder) return SmartActionRestriction(action, destination);
        var role = _selectedAccount is { } account ? FindNavigationItem(account)?.Folders.FirstOrDefault(folder => folder.Path == _currentFolder)?.Role : null;
        return ActionRestriction(action, destination, role, _mailboxActionSupport);
    }

    private static string? ActionRestriction(MailboxAction action, BatchDestination? destination, MailboxRole? role, MailboxActionSupport? support)
    {
        if (action == MailboxAction.Move && destination is { Restore: false } move && role == move.Role && move.Role != MailboxRole.Custom)
            return "Die Nachrichten befinden sich bereits in diesem Zielordner.";
        if (support is null) return null;
        return action switch
        {
            MailboxAction.Read or MailboxAction.Unread when !support.Seen => "Der Server erlaubt in diesem Ordner keine Änderung des Gelesenstatus.",
            MailboxAction.Flag or MailboxAction.Unflag when !support.Flagged => "Der Server erlaubt in diesem Ordner keine Änderung der Kennzeichnung.",
            MailboxAction.Move when !support.NativeMove => "Der Server unterstützt kein direktes Verschieben mit MOVE und UIDPLUS.",
            MailboxAction.Move when !support.SourceMoveAllowed => "Der Server meldet fehlende Verschieberechte im Quellordner.",
            MailboxAction.Move when destination is { Restore: false, Role: MailboxRole.Archive } && !support.Archive =>
                "Der Server stellt keinen nutzbaren Archivordner für diese Aktion bereit.",
            MailboxAction.Move when destination is { Restore: false, Role: MailboxRole.Trash } && !support.Trash =>
                "Der Server stellt keinen nutzbaren Papierkorb für diese Aktion bereit.",
            MailboxAction.Move when destination is { Restore: false, Role: MailboxRole.Spam } && !support.Spam =>
                "Der Server stellt keinen nutzbaren Spamordner für diese Aktion bereit.",
            _ => null
        };
    }

    private async Task RunSelectedMailboxBatchAsync(string title, MailboxAction action, BatchDestination? destination = null,
        MessageIdentity? contextual = null)
    {
        if (InSmartFolder) { await RunSmartBatchAsync(title, action, destination, contextual); return; }
        if (_selectedAccount is not { } account || _mailboxWork is not null || ServerActionRestriction(action, destination) is not null) return;
        var target = CurrentActionTarget(contextual);
        if (SnapshotOfSelection(target) is not { } selection) return;
        var path = _currentFolder;
        var scope = target.Scope switch
        {
            MailboxActionScope.WholeFolder => "Gesamter Ordner zum Zeitpunkt der Auswahl",
            MailboxActionScope.Reader => "Geöffnete Nachricht im Lesebereich",
            MailboxActionScope.ContextMenu => "Angeklickte Nachricht im Kontextmenü",
            _ => HasListFilter ? "Sichtbare Auswahl aus geladenen Nachrichten (Suche/Filter aktiv)" : "Sichtbare Auswahl aus geladenen Nachrichten"
        };
        await RunMailboxBatchAsync(account, path, title, action, destination, scope, _ => Task.FromResult(selection),
            confirmSelection: snapshot => ServerActionRestriction(action, destination) is null &&
                                          SnapshotOfSelection(CurrentActionTarget(contextual)) is { } current && snapshot.Mailbox == current.Mailbox &&
                                          snapshot.Uids.SequenceEqual(current.Uids));
    }

    private MailboxSnapshot? SnapshotOfSelection(MailboxActionTarget target)
    {
        if (target.Count == 0 || ActiveMailbox is not MailboxIdentity mailbox) return null;
        if (target.Scope == MailboxActionScope.WholeFolder) return _batchSelection.WholeFolder;
        if (target.Single is MessageIdentity single) return new MailboxSnapshot(mailbox, [single.Uid]);
        var selected = SelectedVisibleMessages();
        return selected.Length != target.Count
            ? null : MailboxSnapshot.FromSelection(mailbox.AccountId, mailbox.Path, selected);
    }

    private async Task RunMailboxBatchAsync(AccountConfig account, string path, string title, MailboxAction action,
        BatchDestination? destination, string scope, Func<CancellationToken, Task<MailboxSnapshot>> capture,
        MailboxRole? expectedSource = null, Func<MailboxSnapshot, bool>? confirmSelection = null)
    {
        if (_mailboxWork is not null) return;
        using var cancel = BeginMailboxWork();
        var token = cancel.Token;
        try
        {
            if (expectedSource.HasValue && (await _mail.InspectMailboxAsync(account, path, token)).Folder.Role != expectedSource.Value)
                throw new MailboxRequestException("Die Rolle des Quellordners wurde vom Server nicht mehr bestätigt.");
            var snapshot = await capture(token);
            if (snapshot.Uids.Count == 0) { SetStatus("Es wurden keine betroffenen Nachrichten gefunden.", true); return; }
            if (snapshot.Mailbox.AccountId != account.Id || snapshot.Mailbox.Path != path) throw new MailboxChangedException();
            var plans = await PlanMailboxDestinationsAsync(account, snapshot, destination, token);
            if (plans is null) return;
            token.ThrowIfCancellationRequested();
            var targets = string.Join("\n", plans.Select(plan =>
                $"{plan.Target?.Path ?? path} · {plan.Snapshot.Uids.Count:N0}"));
            var details = $"{title.TrimEnd(' ', '…')}\n\nKonto: {account.DisplayName} <{account.Email}>\n" +
                $"Quelle: {path}\nAuswahl: {scope}\nAnzahl: {snapshot.Uids.Count:N0}\n\nZielordner und Anzahl";
            var targetList = new TextBox { Text = targets, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 32, MaxHeight = 230,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            System.Windows.Automation.AutomationProperties.SetName(targetList, "Bestätigte Zielordner und Nachrichtenanzahl");
            LocalContextMenu.TextEditing(targetList);
            var confirm = CreateMailboxDialog("Serveraktion bestätigen", details, targetList,
                "Die Aktion für die erfassten Nachrichten ausdrücklich starten.", () => true, "Aktion ausführen", defaultAccept: false);
            if (confirm.ShowDialog() != true) return;
            if (confirmSelection is not null && !confirmSelection(snapshot))
                throw new MailboxRequestException("Die Auswahl hat sich seit der Vorschau geändert. Starte die Aktion erneut mit der aktuellen Auswahl.");

            var total = snapshot.Uids.Count;
            var confirmed = 0;
            var missing = 0;
            var uncertain = 0;
            var issue = "";
            MailboxProgress.IsIndeterminate = false;
            MailboxProgress.Maximum = total;
            SetStatus($"Serveraktion läuft · 0 von {total:N0}", true);
            foreach (var plan in plans)
            {
                if (token.IsCancellationRequested) break;
                var previous = confirmed + missing + uncertain;
                var progress = new Progress<int>(value =>
                {
                    if (!ReferenceEquals(_mailboxWork, cancel) || token.IsCancellationRequested) return;
                    MailboxProgress.Value = previous + value;
                    SetStatus($"Serveraktion läuft · {previous + value:N0} von {total:N0}", true);
                });
                var receipts = new List<MoveReceipt>();
                MailboxBatchResult result;
                try { result = await _mailboxActions.ExecuteMailboxBatchAsync(account, plan.Snapshot, action, plan.Target, progress, receipts, token, expectedSource); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) { issue = MailboxErrorText(error); break; }
                confirmed += result.Confirmed;
                missing += result.Missing;
                uncertain += result.Uncertain;
                RememberMoveOrigins(receipts);
                issue = result.Detail;
                if (uncertain > 0 || issue.Length > 0 || result.Cancelled) break;
            }
            var outstanding = total - confirmed - missing - uncertain;
            var report = $"{confirmed:N0} bestätigt · {missing:N0} nicht mehr vorhanden · {uncertain:N0} unklar · {outstanding:N0} nicht begonnen.";
            if (token.IsCancellationRequested) report = "Abgebrochen. " + report;
            if (issue.Length > 0) report += " " + issue;
            if (uncertain > 0) report += " Quelle und Ziel neu abrufen, bevor du über weitere Schritte entscheidest.";
            if (confirmed > 0 || uncertain > 0)
            {
                if (_selectedAccount?.Id == account.Id && _currentFolder == path)
                {
                    ClearMailboxSelection();
                    try { await LoadMessagesAsync(); }
                    catch (Exception) { report += " Die Übersicht konnte anschließend nicht neu geladen werden."; }
                }
                try { UpdateFolderUnreadCount(account.Id, path, await _mailboxActions.GetUnreadCountAsync(account, path)); }
                catch (Exception) { UpdateFolderUnreadCount(account.Id, path, null); }
            }
            if (issue.Length > 0 || uncertain > 0 || outstanding > 0)
                _diagnostics.Warning("Ordneraktion", $"Bestätigt: {confirmed}, fehlend: {missing}, unklar: {uncertain}, nicht begonnen: {outstanding}.");
            var complete = confirmed == total && issue.Length == 0 && !token.IsCancellationRequested;
            SetStatus(report, complete);
            MessageBox.Show(this, report, "Ergebnis der Serveraktion", MessageBoxButton.OK,
                complete ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { SetStatus("Vorgang vor Beginn abgebrochen.", false); }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }

    private sealed record BatchPlan(MailboxSnapshot Snapshot, MailboxTarget? Target);

    private async Task<List<BatchPlan>?> PlanMailboxDestinationsAsync(AccountConfig account, MailboxSnapshot snapshot,
        BatchDestination? destination, CancellationToken token)
    {
        if (destination is null) return [new(snapshot, null)];
        var request = destination.Value;
        if (!request.Restore)
        {
            var path = request.Path;
            if (request.Role == MailboxRole.Custom)
            {
                path = await ChooseMailboxTargetAsync(account, snapshot.Mailbox.Path, token);
                if (path is null) return null;
            }
            var target = await _mailboxActions.InspectMoveTargetAsync(account, path, request.Role, token);
            if (target.Path == snapshot.Mailbox.Path) throw new MailboxRequestException("Quelle und Ziel sind derselbe Ordner.");
            return [new(snapshot, target)];
        }

        var known = new List<BatchPlan>();
        var unknown = new List<uint>();
        foreach (var group in snapshot.Uids.GroupBy(uid => _moveOrigins.TryGetValue(new(snapshot.Mailbox, uid), out var origin)
                     && origin.Path != snapshot.Mailbox.Path ? origin : (MailboxIdentity?)null))
        {
            if (group.Key is MailboxIdentity previous)
            {
                try
                {
                    var target = await _mailboxActions.InspectMoveTargetAsync(account, previous.Path, MailboxRole.Custom, token);
                    if (target.Validity == previous.Validity) { known.Add(new(new(snapshot.Mailbox, group), target)); continue; }
                }
                catch (MailKit.FolderNotFoundException) { }
            }
            unknown.AddRange(group);
        }
        if (unknown.Count > 0)
        {
            var path = await ChooseMailboxTargetAsync(account, snapshot.Mailbox.Path, token,
                $"{unknown.Count:N0} ohne bestätigten ursprünglichen Ordner", restore: true);
            if (path is null) return null;
            var target = await _mailboxActions.InspectMoveTargetAsync(account, path, MailboxRole.Custom, token);
            known.Add(new(new(snapshot.Mailbox, unknown), target));
        }
        return known;
    }

    private async Task<string?> ChooseMailboxTargetAsync(AccountConfig account, string source, CancellationToken token, string note = "", bool restore = false)
    {
        var folders = (await _mailboxReader.ListMailboxesAsync(account, token)).Where(folder => folder.Selectable && folder.Path != source &&
                (!restore || folder.Role is not (MailboxRole.Spam or MailboxRole.Trash or MailboxRole.Protected)))
            .OrderBy(folder => folder.Path, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (folders.Length == 0) throw new MailboxRequestException("Dieses Konto hat keinen anderen auswählbaren Ordner.");
        var list = new ListBox { ItemsSource = folders, DisplayMemberPath = nameof(MailboxFolder.Path), MinHeight = 120, MaxHeight = 300 };
        var dialog = CreateMailboxDialog("Zielordner auswählen", "Konto: " + account.Email + (note.Length > 0 ? "\n" + note : ""),
            list, "Ausgewählten Zielordner verwenden", () => list.SelectedItem is MailboxFolder);
        return dialog.ShowDialog() == true && list.SelectedItem is MailboxFolder folder ? folder.Path : null;
    }

    private void RememberMoveOrigins(IEnumerable<MoveReceipt> receipts)
    {
        foreach (var receipt in receipts)
        {
            var origin = _moveOrigins.Remove(receipt.Source, out var previous) ? previous : receipt.Source.Mailbox;
            if (_moveOrigins.Count >= MailboxSnapshot.Limit) _moveOrigins.Remove(_moveOrigins.Keys.First());
            _moveOrigins[receipt.Destination] = origin;
        }
    }

    private Window CreateMailboxDialog(string title, string description, FrameworkElement field, string confirmTip, Func<bool> valid,
        string confirmLabel = "Übernehmen", bool defaultAccept = true)
    {
        var dialog = new Window { Owner = this, Title = title, Width = 480, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(ComposeUi.Text(description, 13));
        panel.Children.Add(field);
        var buttons = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        var use = ComposeUi.Button(confirmLabel, confirmTip, () =>
        {
            if (valid()) dialog.DialogResult = true;
            else MessageBox.Show(dialog, "Wähle einen Eintrag oder gib einen gültigen Namen ein.", title, MessageBoxButton.OK, MessageBoxImage.Information);
        }, primary: true);
        use.IsDefault = defaultAccept;
        buttons.Children.Add(use);
        var abort = ComposeUi.Button("Abbrechen", "Dialog ohne Änderung schließen.");
        abort.IsCancel = true;
        buttons.Children.Add(abort);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => field.Focus();
        return dialog;
    }

    private void ReportMailboxError(Exception error)
    {
        _diagnostics.Warning("Ordneraktion", "Die Aktion wurde nicht bestätigt. Typ: " + error.GetType().Name);
        SetStatus(MailboxErrorText(error), false);
        MessageBox.Show(this, MailboxErrorText(error), "Ordneraktion", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static string MailboxErrorText(Exception error) =>
        error is MailboxChangedException or MailboxRequestException or InvalidDataException ? error.Message :
              error is NotSupportedException ? "Der Server unterstützt die gewählte Aktion oder den Ordner nicht." :
              error is ArgumentException ? "Der angegebene Ordnername oder das Ziel ist ungültig." :
              "Die Aktion konnte nicht bestätigt werden. Bitte die Ordner neu abrufen und den Zustand prüfen.";
}
