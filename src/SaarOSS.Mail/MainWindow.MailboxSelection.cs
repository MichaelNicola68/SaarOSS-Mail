// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly MailboxSelection _batchSelection = new();
    private uint _mailboxValidity;
    private int _nextMessageOffset;
    private MailboxActionSupport? _mailboxActionSupport;
    private MessageIdentity? _pendingMessageContext;

    private bool HasListFilter => _messageFilter != MessageFilter.All || !string.IsNullOrWhiteSpace(SearchBox?.Text);
    private MailboxIdentity? ActiveMailbox => _selectedAccount is { } account && _mailboxValidity != 0
        ? new MailboxIdentity(account.Id, _currentFolder, _mailboxValidity) : null;
    private int SelectedMessageCount => _batchSelection.Count;

    private bool IsSelectableMessage(MailSummary item) => item.Uid != 0 &&
        (_readingOffline ? item.OfflineLabel.Length > 0 : InSmartFolder ? IsValidSmartRow(item) : item.Identity.Mailbox == ActiveMailbox);
    private MailSummary[] SelectedVisibleMessages() =>
        _visibleMessages.Where(item => IsSelectableMessage(item) && _batchSelection.Contains(item.Identity)).ToArray();

    private MailSummary? ActionReader => _selectedMessage is { } item && IsSelectableMessage(item) && _visibleMessages.Contains(item)
        ? item : null;

    private MailboxActionTarget CurrentActionTarget(MessageIdentity? contextual = null)
    {
        if (SelectedMessageCount == 0 && contextual is { } clicked && !_visibleMessages.Any(item => item.Identity == clicked)) return default;
        if (InSmartFolder)
        {
            var rows = SmartActionRows(contextual);
            if (rows.Length == 0) return default;
            return SelectedMessageCount > 0 ? new(MailboxActionScope.Visible, rows.Length) :
                new(contextual.HasValue ? MailboxActionScope.ContextMenu : MailboxActionScope.Reader, 1, rows[0].Identity);
        }
        return MailboxActionTarget.Resolve(ActiveMailbox, SelectedMessageCount, _batchSelection.WholeFolder,
            ActionReader?.Identity, contextual, HasListFilter);
    }

    private MailSummary? SingleActionMessage()
    {
        var target = CurrentActionTarget();
        return target.Count != 1 || target.Scope == MailboxActionScope.WholeFolder ? null :
            target.Single is { } id ? _visibleMessages.FirstOrDefault(item => item.Identity == id) : SelectedVisibleMessages().SingleOrDefault();
    }

    private MessageIdentity[] VisibleInDisplayOrder() =>
        MessageList.Items.OfType<MailSummary>().Where(IsSelectableMessage).Select(item => item.Identity).ToArray();

    private void UpdateMailboxSelection()
    {
        if (MessageList is null || SelectVisibleCheck is null || SelectionLabel is null) return;
        var visible = 0;
        var checkedCount = 0;
        foreach (var item in _visibleMessages)
        {
            var selectable = IsSelectableMessage(item);
            item.IsBatchSelected = selectable && _batchSelection.Contains(item.Identity);
            if (selectable) visible++;
            if (item.IsBatchSelected) checkedCount++;
        }
        SelectVisibleCheck.IsEnabled = visible > 0;
        SelectVisibleCheck.IsChecked = checkedCount == 0 ? false : checkedCount == visible ? true : null;
        var target = CurrentActionTarget();
        SelectionMenuButton.IsEnabled = target.Count > 0 && _mailboxWork is null;
        SetActionButton(ReadButton, MailboxAction.Read, null, "Den Gelesen-Status nach Bestätigung ändern.");
        SetActionButton(FlagButton, MailboxAction.Flag, null, "Die Wichtigkeitskennzeichnung nach Bestätigung ändern.");
        SetActionButton(ArchiveButton, MailboxAction.Move, new(null, MailboxRole.Archive), "Nach Bestätigung in das Archiv verschieben.");
        SetActionButton(TrashButton, MailboxAction.Move, new(null, MailboxRole.Trash), "Nach Bestätigung in den Papierkorb verschieben.");
        ReplyButton.IsEnabled = ReplyAllButton.IsEnabled = ForwardButton.IsEnabled = ActionReader is not null;
        ReplyAllButton.ToolTip = ReplyAllButton.IsEnabled ? "Einen Entwurf für den Absender und sichtbare Empfänger öffnen." : "Öffne zuerst eine Nachricht im Lesebereich.";
        ToolTipService.SetShowOnDisabled(ReplyAllButton, true);
        ProtectionAttachmentButton.IsEnabled = HasReaderAttachments;
        AddFavoriteButton.IsEnabled = ActiveMailbox.HasValue;
        UpdateEmptyTrashButton();
        if (InSmartFolder) UpdateSmartScope();
        var filtered = HasListFilter ? " · Suche/Filter aktiv" : "";
        SelectionLabel.Text = _batchSelection.WholeFolder is not null
            ? $"{SelectedMessageCount:N0} ausgewählt · gesamter Ordner zum Abrufzeitpunkt"
            : target is { Scope: MailboxActionScope.Reader, Count: 1 }
                ? $"1 Nachricht aus dem Lesebereich für Aktionen · {visible:N0} sichtbar, {_messages.Count:N0} geladen{filtered}"
                : $"{SelectedMessageCount:N0} ausgewählt · {visible:N0} sichtbar, {_messages.Count:N0} geladen{filtered}";

        void SetActionButton(Button button, MailboxAction action, BatchDestination? destination, string tip)
        {
            var reason = _mailboxWork is not null ? "Warte, bis die laufende Ordneraktion abgeschlossen ist." :
                target.Count == 0 ? "Öffne eine Nachricht oder wähle Nachrichten mit den Kontrollkästchen aus." :
                ServerActionRestriction(action, destination);
            button.IsEnabled = reason is null;
            button.ToolTip = reason ?? $"{tip} Betroffene Nachrichten: {target.Count:N0}.";
        }
    }

    private void ClearMailboxSelection()
    {
        _batchSelection.Clear();
        UpdateMailboxSelection();
    }

    private void ResetMailboxView()
    {
        _mailboxValidity = 0;
        _nextMessageOffset = 0;
        _mailboxActionSupport = null;
        _pendingMessageContext = null;
        ClearMailboxSelection();
        _messages.Clear();
        ApplyListFilter();
        LoadOlderButton.Visibility = Visibility.Collapsed;
    }

    private void SelectVisibleMessages()
    {
        _batchSelection.SetVisible(VisibleInDisplayOrder());
        UpdateMailboxSelection();
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs e)
    {
        if (_batchSelection.WholeFolder is not null || SelectedMessageCount == VisibleInDisplayOrder().Length)
            ClearMailboxSelection();
        else SelectVisibleMessages();
    }

    private void SelectRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: MailSummary message }) ApplyRowSelection(message, Keyboard.Modifiers);
    }

    private void ApplyRowSelection(MailSummary message, ModifierKeys modifiers)
    {
        if (!IsSelectableMessage(message)) return;
        var visible = VisibleInDisplayOrder();
        if (modifiers.HasFlag(ModifierKeys.Shift))
            _batchSelection.SelectRange(visible, message.Identity, modifiers.HasFlag(ModifierKeys.Control),
                (MessageList.SelectedItem as MailSummary)?.Identity);
        else _batchSelection.Toggle(message.Identity, visible);
        UpdateMailboxSelection();
    }

    private async void MessageList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SelectVisibleMessages();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClearMailboxSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && MessageList.CurrentItem is MailSummary current)
        {
            ApplyRowSelection(current, Keyboard.Modifiers);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && MessageList.CurrentItem is MailSummary item)
        {
            e.Handled = true;
            await OpenMessageReaderAsync(item);
        }
        else if (Keyboard.Modifiers == ModifierKeys.None &&
                 e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            await System.Windows.Threading.Dispatcher.Yield();
            if (MessageList.IsKeyboardFocusWithin && MessageList.CurrentItem is MailSummary next)
                await OpenMessageReaderAsync(next);
        }
    }

    private void MessageList_RightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pendingMessageContext = null;
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(MessageList, source) is DataGridRow { Item: MailSummary item })
        {
            e.Handled = true;
            if (IsSelectableMessage(item)) _pendingMessageContext = item.Identity;
        }
    }

    private async void MessageList_LeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(MessageList, source) is not DataGridRow { Item: MailSummary item }) return;
        var modifiers = Keyboard.Modifiers;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0 || CellUnderPointer(source)?.Column == SelectionColumn)
        {
            e.Handled = true;
            MessageList.Focus();
            ApplyRowSelection(item, modifiers);
        }
        else await OpenMessageReaderAsync(item);
    }

    private static DataGridCell? CellUnderPointer(DependencyObject source)
    {
        for (DependencyObject? element = source; element is not null; element = element is Visual
                 ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
            if (element is DataGridCell cell) return cell;
        return null;
    }

    private async Task SelectWholeMailboxAsync(AccountConfig account, string path)
    {
        if (HasListFilter || _mailboxWork is not null) return;
        using var cancel = BeginMailboxWork();
        try
        {
            var snapshot = await _mailboxActions.SnapshotMailboxAsync(account, path, cancel.Token);
            if (_selectedAccount?.Id != account.Id || _currentFolder != path || HasListFilter) return;
            if (snapshot.Mailbox != ActiveMailbox) throw new MailboxChangedException();
            _batchSelection.SelectWhole(snapshot);
            UpdateMailboxSelection();
            SetStatus($"{snapshot.Uids.Count:N0} Nachrichten im Ordner erfasst, einschließlich ungeladener Nachrichten. Neu eingehende Nachrichten sind nicht Teil der Auswahl.", true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { SetStatus("Ordnerauswahl abgebrochen.", false); }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }
}
