// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private enum MessageAction { Read, Unread, ReadAll, Flag, Unflag, Archive, Move, Spam, Trash, Restore, EmptySpam, EmptyTrash }

    private readonly Dictionary<MessageAction, Button> _messageActions = [];
    private readonly Dictionary<MessageIdentity, MailboxIdentity> _previousLocations = [];
    private CancellationTokenSource? _mailboxMutation;

    private static string ActionTitle(MessageAction action) => action switch
    {
        MessageAction.Read => "Als gelesen markieren",
        MessageAction.Unread => "Als ungelesen markieren",
        MessageAction.ReadAll => "Alle als gelesen markieren …",
        MessageAction.Flag => "Kennzeichnen",
        MessageAction.Unflag => "Kennzeichnung entfernen",
        MessageAction.Archive => "Archivieren …",
        MessageAction.Move => "Verschieben …",
        MessageAction.Spam => "Als Spam markieren …",
        MessageAction.Trash => "In den Papierkorb …",
        MessageAction.Restore => "Wiederherstellen …",
        MessageAction.EmptySpam => "Spamordner leeren …",
        MessageAction.EmptyTrash => "Papierkorb leeren …",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static string ActionHelp(MessageAction action) => action switch
    {
        MessageAction.ReadAll => "Alle ungelesenen Nachrichten dieses Ordners nach Bestätigung als gelesen markieren, einschließlich noch nicht geladener Nachrichten.",
        MessageAction.EmptySpam => "Den bestätigten Inhalt dieses Spamordners in den Papierkorb verschieben.",
        MessageAction.EmptyTrash => "Den bestätigten Inhalt dieses Papierkorbs endgültig und gezielt löschen.",
        MessageAction.Restore => "Markierte Nachrichten aus Spam oder Papierkorb in einen ausgewählten Ordner zurückverschieben.",
        _ => "Auf die sichtbar markierten Nachrichten anwenden. Ohne Markierung gilt die angeklickte Nachricht."
    };

    private static bool WholeFolder(MessageAction action) =>
        action is MessageAction.ReadAll or MessageAction.EmptySpam or MessageAction.EmptyTrash;

    private static bool IsMove(MessageAction action) =>
        action is MessageAction.Archive or MessageAction.Move or MessageAction.Spam or MessageAction.Trash or MessageAction.Restore or MessageAction.EmptySpam;

    private void AddMessageActions()
    {
        foreach (var action in new[] { MessageAction.Read, MessageAction.Unread, MessageAction.Flag,
                     MessageAction.Archive, MessageAction.Move, MessageAction.Trash })
            _messageActions[action] = Button(ActionTitle(action), ActionHelp(action), () => RunMessageActionAsync(action));
    }

    private void AddMessageActionMenu(ContextMenu menu, OfflineMailHeader? row = null, bool folderOnly = false, OfflineFolderScope? folder = null)
    {
        var entries = new Dictionary<MessageAction, MenuItem>();
        foreach (var action in Enum.GetValues<MessageAction>().Where(action => !folderOnly || WholeFolder(action)))
        {
            var entry = new MenuItem { Header = ActionTitle(action) };
            entry.Click += async (_, _) => await RunMessageActionAsync(action, row, folder);
            entries.Add(action, entry);
            menu.Items.Add(entry);
        }
        menu.Opening += (_, _) =>
        {
            foreach (var (action, entry) in entries)
            {
                var reason = MessageActionRestriction(action, row, folder);
                entry.IsVisible = entry.IsEnabled = reason is null;
                Configure(entry, ActionTitle(action), reason ?? ActionHelp(action));
            }
        };
    }

    private void RefreshMessageActions()
    {
        foreach (var (action, button) in _messageActions)
        {
            var reason = MessageActionRestriction(action);
            button.IsEnabled = reason is null;
            Configure(button, ActionTitle(action), reason ?? ActionHelp(action));
        }
    }

    private string? MessageActionBaseRestriction => !CanConnect ? "Wechsle online und schließe gegebenenfalls das Offline-Archiv." :
        _transport is not ILiveMailboxActions ? "Änderungen sind über diese Verbindung nicht verfügbar." :
        _mailboxMutation is not null || _refresh is not null || _changingAccounts ? "Warte, bis der laufende Vorgang abgeschlossen ist." : null;

    private MailSummary[] ActionSelection(OfflineMailHeader? menuRow)
    {
        if (menuRow is not null && !_rows.Contains(menuRow)) return [];
        var marked = _rows.Select(row => row.Summary).Where(item => _selection.Contains(item.Identity)).ToArray();
        if (marked.Length > 0) return marked;
        var row = menuRow ?? _messages.SelectedItem as OfflineMailHeader;
        return row is not null && _rows.Contains(row) ? [row.Summary] : [];
    }

    private MailboxRole Role(MailboxIdentity identity) =>
        _liveFolders.GetValueOrDefault(identity.AccountId)?.FirstOrDefault(folder => folder.Path == identity.Path)?.Role ?? MailboxRole.Custom;

    private IEnumerable<MailboxFolder> MoveDestinations(MailboxIdentity identity, MessageAction action)
    {
        var role = action switch
        {
            MessageAction.Archive => MailboxRole.Archive, MessageAction.Spam => MailboxRole.Spam,
            MessageAction.Trash or MessageAction.EmptySpam => MailboxRole.Trash, _ => (MailboxRole?)null
        };
        return (_liveFolders.GetValueOrDefault(identity.AccountId) ?? [])
            .Where(folder => folder.Selectable && folder.Path != identity.Path &&
                (role is null || folder.Role == role) &&
                (action != MessageAction.Restore || folder.Role is MailboxRole.Inbox or MailboxRole.Custom or MailboxRole.Archive));
    }

    private string? MessageActionRestriction(MessageAction action, OfflineMailHeader? row = null, OfflineFolderScope? folder = null)
    {
        if (MessageActionBaseRestriction is { } reason) return reason;
        MailboxIdentity[] sources;
        if (WholeFolder(action))
        {
            if ((folder ?? _liveFolder) is not { } key || !_livePages.TryGetValue(key, out var page))
                return "Öffne zuerst einen bestätigten Serverordner.";
            sources = [page.Identity];
        }
        else
        {
            sources = ActionSelection(row).Select(message => message.Identity.Mailbox).Distinct().ToArray();
            if (sources.Length == 0) return "Wähle mindestens eine sichtbare Nachricht aus.";
        }
        if (action is MessageAction.Move or MessageAction.Restore &&
            sources.Select(source => source.AccountId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            return "Wähle Nachrichten aus einem einzelnen Konto aus.";
        foreach (var source in sources)
        {
            if (!_liveAccounts.Any(account => account.Id == source.AccountId && !account.Paused))
                return "Das betroffene Konto ist nicht verfügbar oder pausiert.";
            var page = _livePages.GetValueOrDefault(new(source.AccountId, source.Path));
            if (page?.Identity != source || page.Actions is not { } support) return "Rufe den betroffenen Ordner erneut ab.";
            var role = Role(source);
            if (action == MessageAction.EmptyTrash && role != MailboxRole.Trash) return "Öffne den Papierkorb.";
            if (action == MessageAction.EmptyTrash && support.Purge != TrashPurgeSupport.Available)
                return ReadOnlyMailTransport.TrashPurgeRestriction(support.Purge);
            if (action == MessageAction.EmptySpam && role != MailboxRole.Spam) return "Öffne den Spamordner.";
            if (action == MessageAction.Restore && role is not (MailboxRole.Trash or MailboxRole.Spam))
                return "Wähle Nachrichten aus dem Papierkorb oder Spamordner.";
            if (action is MessageAction.Read or MessageAction.Unread or MessageAction.ReadAll && !support.Seen)
                return "Der Server hat die Änderung des Gelesenstatus für diesen Ordner nicht bestätigt.";
            if (action is MessageAction.Flag or MessageAction.Unflag && !support.Flagged)
                return "Der Server hat Kennzeichnungen für diesen Ordner nicht bestätigt.";
            if (IsMove(action) && !support.Move) return "Der Server unterstützt für diesen Ordner kein direktes MOVE mit UIDPLUS.";
            if (IsMove(action) && !MoveDestinations(source, action).Any()) return "Das Konto meldet keinen geeigneten Zielordner.";
        }
        return null;
    }

    private async Task RunMessageActionAsync(MessageAction action, OfflineMailHeader? row = null, OfflineFolderScope? folder = null,
        bool displayedOnly = false)
    {
        if (_transport is not ILiveMailboxActions transport || MessageActionRestriction(action, row, folder) is not null) return;
        var revision = _navigationRevision;
        var selected = WholeFolder(action) ? [] : ActionSelection(row);
        bool StillDisplayed() => action == MessageAction.Read && row is not null && selected.Length == 1 &&
            selected[0].Identity == row.Summary.Identity && _displayedLiveIdentity == row.Summary.Identity &&
            _selection.Count == 0 && ReferenceEquals(row, _messages.SelectedItem) && _rows.Contains(row) &&
            _mailPreferences.MarkReadAfterDisplay && _readerPanel.IsEffectivelyVisible && _layout.ReaderPosition != "Hidden" &&
            _liveReader is { IsCancellationRequested: false } && IsActive && !OwnedWindows.Any();
        if (displayedOnly && !StillDisplayed()) return;
        var active = (folder ?? _liveFolder) is { } key ? _livePages.GetValueOrDefault(key)?.Identity : null;
        var sourceRole = action switch
        {
            MessageAction.EmptySpam => MailboxRole.Spam, MessageAction.EmptyTrash => MailboxRole.Trash, _ => (MailboxRole?)null
        };
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
        _mailboxMutation = request;
        var token = request.Token;
        _activity.Text = "Nachrichtenaktion wird vorbereitet …";
        RefreshAvailability();
        var refresh = new HashSet<MailboxIdentity>();
        var reachedWriteStage = false;
        var total = 0;
        var confirmed = 0;
        var missing = 0;
        var uncertain = 0;
        var resultText = "";
        try
        {
            AccountConfig FindAccount(MailboxIdentity identity) => _liveAccounts.Single(account => account.Id == identity.AccountId && !account.Paused);
            MailboxSnapshot[] snapshots = WholeFolder(action)
                ? [await transport.SnapshotMailboxAsync(FindAccount(active!.Value), active.Value, sourceRole, action == MessageAction.ReadAll, token)]
                : selected.GroupBy(item => item.Identity.Mailbox)
                    .Select(group => new MailboxSnapshot(group.Key, group.Select(item => item.Uid))).ToArray();
            total = snapshots.Sum(snapshot => snapshot.Uids.Count);
            if (total == 0) { resultText = "Der Ordner enthält keine Nachrichten für diese Aktion."; return; }
            if (revision != _navigationRevision || token.IsCancellationRequested) { resultText = "Die Ansicht hat sich geändert. Aktion abgebrochen."; return; }
            var targets = new Dictionary<MailboxIdentity, MailboxTarget>();
            string? chosen = null;
            MailboxIdentity? original = null;
            if (action is MessageAction.Move or MessageAction.Restore)
            {
                var candidates = MoveDestinations(snapshots[0].Mailbox, action)
                    .Where(folder => snapshots.All(source => source.Mailbox.Path != folder.Path)).ToArray();
                if (action == MessageAction.Restore)
                {
                    var places = selected.Select(item => _previousLocations.TryGetValue(item.Identity, out var previous)
                        ? previous : (MailboxIdentity?)null).Distinct().ToArray();
                    if (places.Length == 1) original = places[0];
                }
                chosen = await ChooseMessageTargetAsync(candidates, original?.Path);
                if (chosen is null) { resultText = "Aktion abgebrochen."; return; }
            }
            foreach (var snapshot in snapshots)
            {
                var source = snapshot.Mailbox;
                var account = FindAccount(source);
                var support = await transport.InspectMailboxActionsAsync(account, source, token);
                var sourceKey = new OfflineFolderScope(source.AccountId, source.Path);
                if (_livePages.TryGetValue(sourceKey, out var page) && page.Identity == source)
                    _livePages[sourceKey] = page with { Actions = support };
                if (action == MessageAction.EmptyTrash && support.Purge != TrashPurgeSupport.Available)
                    throw new MailboxRequestException(ReadOnlyMailTransport.TrashPurgeRestriction(support.Purge));
                if ((action is MessageAction.Read or MessageAction.Unread or MessageAction.ReadAll) && !support.Seen ||
                    (action is MessageAction.Flag or MessageAction.Unflag) && !support.Flagged || IsMove(action) && !support.Move)
                    throw new MailboxRequestException("Der Server erlaubt diese Aktion für den ausgewählten Ordner nicht.");
                if (!IsMove(action)) continue;
                var target = MoveDestinations(source, action).FirstOrDefault(folder => chosen is null || folder.Path == chosen);
                if (target is null) throw new MailboxRequestException("Der Zielordner ist nicht mehr verfügbar.");
                var targetRole = action is MessageAction.Move ? MailboxRole.Custom : target.Role;
                if (targetRole == MailboxRole.Protected) targetRole = MailboxRole.Custom;
                var verified = await transport.InspectMoveTargetAsync(account, target.Path, targetRole, token);
                if (original is { } previous && chosen == previous.Path && verified.Validity != previous.Validity)
                    throw new MailboxRequestException("Der ursprüngliche Ordner hat eine neue Kennung. Wähle einen anderen Zielordner.");
                targets.Add(source, verified);
            }
            if (revision != _navigationRevision || token.IsCancellationRequested) { resultText = "Die Ansicht hat sich geändert. Aktion abgebrochen."; return; }
            if ((WholeFolder(action) || IsMove(action) || total > 1) &&
                !await ConfirmMessageActionAsync(action, snapshots, targets, FindAccount))
            {
                resultText = "Aktion abgebrochen.";
                return;
            }
            token.ThrowIfCancellationRequested();
            if (revision != _navigationRevision || !CanConnect || _closing || (displayedOnly && !StillDisplayed())) { resultText = "Die Ansicht hat sich geändert. Aktion abgebrochen."; return; }
            var operation = action switch
            {
                MessageAction.Read or MessageAction.ReadAll => MailboxAction.Read, MessageAction.Unread => MailboxAction.Unread,
                MessageAction.Flag => MailboxAction.Flag, MessageAction.Unflag => MailboxAction.Unflag, _ => MailboxAction.Move
            };
            var attempted = 0;
            foreach (var snapshot in snapshots)
            {
                token.ThrowIfCancellationRequested();
                var account = FindAccount(snapshot.Mailbox);
                var processedBefore = attempted;
                var progress = new Progress<int>(value =>
                {
                    if (ReferenceEquals(_mailboxMutation, request) && !_closing)
                        _activity.Text = $"Nachrichtenaktion · {processedBefore + value:N0} von {total:N0} bearbeitet";
                });
                var target = targets.GetValueOrDefault(snapshot.Mailbox);
                var receipts = new List<MoveReceipt>();
                var expectedRole = action == MessageAction.Restore ? Role(snapshot.Mailbox) : sourceRole;
                reachedWriteStage = true;
                refresh.Add(snapshot.Mailbox);
                if (target is not null) refresh.Add(new(account.Id, target.Path, target.Validity));
                var outcome = action == MessageAction.EmptyTrash
                    ? await transport.PurgeTrashAsync(account, TrashPurgeApproval.Confirm(snapshot, acknowledged: true), progress, token)
                    : await transport.ExecuteMailboxBatchAsync(account, snapshot, operation, target, progress, receipts, token, expectedRole);
                confirmed += outcome.Confirmed;
                missing += outcome.Missing;
                uncertain += outcome.Uncertain;
                attempted += outcome.Total - outcome.NotAttempted;
                foreach (var receipt in receipts)
                {
                    _previousLocations.Remove(receipt.Source);
                    if (action is MessageAction.Trash or MessageAction.Spam or MessageAction.EmptySpam)
                    {
                        if (_previousLocations.Count >= MailboxSnapshot.Limit) _previousLocations.Clear();
                        _previousLocations[receipt.Destination] = receipt.Source.Mailbox;
                    }
                }
                if (!outcome.Complete)
                {
                    resultText = outcome.Detail.Length > 0 ? outcome.Detail : "Die Aktion wurde teilweise ausgeführt oder abgebrochen.";
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            resultText = reachedWriteStage ? "Aktion unterbrochen. Prüfe den Serverstand. Die Änderung wird nicht wiederholt." : "Aktion abgebrochen.";
        }
        catch (Exception error) when (error is MailboxChangedException or MailboxRequestException or TrashPurgeUnavailableException)
        {
            resultText = error.Message;
        }
        finally
        {
            try
            {
                if (refresh.Count > 0) await RefreshAfterMessageActionAsync(transport, refresh, token);
            }
            finally
            {
                _mailboxMutation = null;
                if (!_closing)
                {
                    if (reachedWriteStage)
                    {
                        RenderNavigation();
                        ApplyLiveRows();
                        _activity.Text = $"{confirmed:N0} von {total:N0} bestätigt · {missing:N0} fehlen · {uncertain:N0} unklar · {total - confirmed - missing - uncertain:N0} ohne bestätigte Bearbeitung. {resultText}";
                    }
                    else _activity.Text = resultText;
                    RefreshAvailability();
                }
            }
        }
    }

    private async Task RefreshAfterMessageActionAsync(ILiveMailboxActions transport, HashSet<MailboxIdentity> sources, CancellationToken token)
    {
        var loaded = sources.Where(source => _livePages.ContainsKey(new(source.AccountId, source.Path))).ToArray();
        foreach (var source in sources)
        {
            var key = new OfflineFolderScope(source.AccountId, source.Path);
            _unread[key] = null;
            _livePages.Remove(key);
        }
        if (!CanConnect || token.IsCancellationRequested) return;
        foreach (var group in sources.GroupBy(source => source.AccountId))
        {
            var account = _liveAccounts.FirstOrDefault(item => item.Id == group.Key && !item.Paused);
            if (account is null) continue;
            try
            {
                var counts = await transport.RefreshUnreadAsync(account, group.Select(source => source.Path).Distinct().ToArray(), token);
                foreach (var (path, count) in counts) _unread[new(account.Id, path)] = count;
                foreach (var source in loaded.Where(source => source.AccountId == account.Id))
                    await FetchFolderAsync(account, source.Path, older: false, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is MailboxRequestException or MailboxChangedException) { _liveErrors[account.Id] = error.Message; }
        }
    }

    private async Task<string?> ChooseMessageTargetAsync(MailboxFolder[] candidates, string? original)
    {
        if (candidates.Length == 0) return null;
        var dialog = CreateDialog("SaarOSS Mail · Zielordner", 490);
        var list = new ComboBox { ItemsSource = candidates.Select(folder => folder.Path).ToArray(), MinWidth = 250 };
        var preferred = Array.FindIndex(candidates, folder => folder.Path == original || original is null && folder.Role == MailboxRole.Inbox);
        list.SelectedIndex = preferred;
        Configure(list, "Zielordner", "Wähle den Zielordner im selben Konto. Ein bekannter ursprünglicher Ordner wird vorausgewählt.");
        var apply = Button("Ziel übernehmen", "Diesen Ordner für die anschließende Bestätigung übernehmen.", () =>
        {
            if (list.SelectedItem is string path) dialog.Close(path);
            return Task.CompletedTask;
        });
        apply.IsEnabled = list.SelectedIndex >= 0;
        list.SelectionChanged += (_, _) => apply.IsEnabled = list.SelectedIndex >= 0;
        dialog.Content = DialogContent(Text("Wohin sollen die Nachrichten verschoben werden?", wrap: true),
            list, Actions(Cancel(dialog), apply));
        return await dialog.ShowDialog<string?>(this);
    }

    private async Task<bool> ConfirmMessageActionAsync(MessageAction action, MailboxSnapshot[] snapshots,
        Dictionary<MailboxIdentity, MailboxTarget> targets, Func<MailboxIdentity, AccountConfig> account)
    {
        var permanent = action == MessageAction.EmptyTrash;
        var dialog = CreateDialog("SaarOSS Mail · " + ActionTitle(action), 540);
        var description = string.Join("\n", snapshots.Select(snapshot =>
            $"{account(snapshot.Mailbox).DisplayName} · {snapshot.Mailbox.Path} · {snapshot.Uids.Count:N0} Nachrichten" +
            (targets.TryGetValue(snapshot.Mailbox, out var target) ? $" → {target.Path}" : "")));
        var details = new ScrollViewer { MaxHeight = 175, Content = Text(description, wrap: true) };
        var controls = new List<Control>
        {
            Text($"{snapshots.Sum(snapshot => snapshot.Uids.Count):N0} Nachrichten sind betroffen.", weight: Avalonia.Media.FontWeight.Bold, wrap: true),
            details
        };
        var approve = Button(permanent ? "Endgültig löschen" : "Aktion bestätigen",
            permanent ? "Ausschließlich die erfassten Nachrichten dieses Papierkorbs endgültig löschen." : "Die angezeigte Aktion jetzt ausführen.",
            () => { dialog.Close(true); return Task.CompletedTask; });
        if (permanent)
        {
            controls.Add(Text("Diese Nachrichten werden endgültig gelöscht. Sie können aus dem Papierkorb nicht wiederhergestellt werden.", tone: "Attention", wrap: true));
            var acknowledgement = new CheckBox { Content = "Ich habe die endgültige Löschung verstanden." };
            Configure(acknowledgement, "Sicherheitsbestätigung", "Aktiviert die endgültige Löschung für den angezeigten Papierkorb.");
            approve.IsEnabled = false;
            acknowledgement.IsCheckedChanged += (_, _) => approve.IsEnabled = acknowledgement.IsChecked == true;
            controls.Add(acknowledgement);
        }
        var cancel = Cancel(dialog);
        cancel.IsDefault = true;
        controls.Add(Actions(cancel, approve));
        dialog.Content = DialogContent([.. controls]);
        return await dialog.ShowDialog<bool>(this);
    }
}
