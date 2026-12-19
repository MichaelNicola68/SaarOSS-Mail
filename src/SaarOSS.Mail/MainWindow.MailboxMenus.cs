// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private void NavigationMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement view || _mailboxWork is not null) { e.Handled = true; return; }
        e.Handled = true;
        var menu = BuildContext(view);
        switch (view.DataContext)
        {
            case FavoriteNavigationItem favorite:
                PopulateFolderMenu(menu, favorite.Account, favorite.Account.Folders.FirstOrDefault(folder => folder.Path == favorite.FolderPath)
                    ?? new FolderNavigationItem(favorite.FolderPath, MailboxRole.Protected), true);
                break;
            case FolderNavigationItem folder when view.Tag is AccountNavigationItem navigation:
                PopulateFolderMenu(menu, navigation, folder, false);
                break;
            case AccountNavigationItem account when view is System.Windows.Controls.Primitives.ToggleButton:
                PopulateAccountMenu(menu, account);
                break;
        }
        e.Handled = menu.Items.Count == 0;
    }

    private void PopulateFolderMenu(ContextMenu menu, AccountNavigationItem navigation, FolderNavigationItem folder, bool favorite)
    {
        var account = navigation.Account;
        var path = folder.Path;
        var active = _selectedAccount?.Id == account.Id && _currentFolder == path;
        var isFavorite = favorite || _mailPreferences.FavoriteFolders.Any(item => item.AccountId == account.Id && item.FolderPath == path);
        if (account.Paused)
        {
            Menu(menu, "Ordner aktualisieren", "Aktiviere das pausierte Konto, bevor du den Ordner abrufst.", () => { }, enabled: false);
            if (isFavorite) Menu(menu, "Aus Favoriten entfernen", "Diesen Eintrag lokal aus der Favoritenliste entfernen.",
                async () => await ChangeMailboxFavoriteAsync(account, path, add: false));
            return;
        }
        if (folder.Selectable)
        {
            var scope = new OfflineFolder(account.Id, path, folder.Role);
            Menu(menu, "Offline verfügbar machen …", "Diesen Ordner im Offline-Zentrum zur geschützten Synchronisierung auswählen.",
                () => OpenOfflineCenter(this, scope));
            Menu(menu, "Lokale Kopien entfernen …", "Nur die lokalen Kopien verwalten. Dieser Vorgang sendet keinen IMAP-Befehl.",
                () => OpenOfflineCenter(this, scope, cleanup: true));
        }
        Menu(menu, folder.Role == MailboxRole.Trash ? "Papierkorb aktualisieren" : "Ordner aktualisieren", "Ordner auswählen und die Nachrichtenübersicht neu abrufen.",
            async () => await OpenMailboxAsync(navigation, path, refreshFolders: !active));
        Menu(menu, "Ordnereigenschaften …", "Serverordner, Typ, Nachrichtenanzahl und Kennung ansehen.",
            async () => await InspectFolderAsync(account, path));
        Menu(menu, isFavorite ? "Aus Favoriten entfernen" : "Zu Favoriten hinzufügen",
            "Die lokale Favoritenliste ändern.", async () => await ChangeMailboxFavoriteAsync(account, path, !isFavorite));
        if (OfflineNetwork.IsOffline || _readingOffline) return;
        menu.Items.Add(new Separator());
        if (folder.AllowsChildren) Menu(menu, "Unterordner erstellen …", "Einen Namen für einen neuen Unterordner dieses Serverordners eingeben.",
            async () => await ChangeFolderNameAsync(navigation, folder, rename: false));
        if (folder is { Role: MailboxRole.Custom, Selectable: true })
            Menu(menu, "Ordner umbenennen …", "Einen benutzerdefinierten Serverordner umbenennen. Enthaltene Systemordner sind geschützt.",
                async () => await ChangeFolderNameAsync(navigation, folder, rename: true));
        if (!folder.Selectable) return;
        Menu(menu, folder.Role == MailboxRole.Trash ? "Alle Nachrichten im Papierkorb auswählen …" : "Alle Nachrichten im Ordner auswählen …",
            "Den gesamten Ordner einschließlich ungeladener Nachrichten erfassen. Suche oder Filter zuerst zurücksetzen.",
            async () =>
            {
                if (!active) await OpenMailboxAsync(navigation, path, refreshFolders: true);
                if (_selectedAccount?.Id == account.Id && _currentFolder == path) await SelectWholeMailboxAsync(account, path);
            }, enabled: !HasListFilter);
        if (folder.Role == MailboxRole.Trash)
        {
            var selection = active && CurrentActionTarget().Count > 0;
            var restore = !selection ? "Öffne den Papierkorb und wähle Nachrichten zum Wiederherstellen aus." :
                ServerActionRestriction(MailboxAction.Move, new(null, MailboxRole.Trash, Restore: true));
            Menu(menu, "Ausgewählte Nachrichten wiederherstellen …", restore ?? "Eine oder mehrere ausgewählte Nachrichten wiederherstellen.",
                async () => await RunSelectedMailboxBatchAsync("Wiederherstellen", MailboxAction.Move, new(null, MailboxRole.Trash, Restore: true)),
                enabled: restore is null);
            AddTrashActions(menu, account, path, selection);
        }
        AddFolderAction("Alle Nachrichten als gelesen markieren", MailboxAction.Read);
        AddFolderAction("Alle Nachrichten als ungelesen markieren", MailboxAction.Unread);
        if (folder.Role is MailboxRole.Spam or MailboxRole.Custom)
            AddFolderAction(folder.Role == MailboxRole.Spam ? "Spamordner leeren" : "Ordner leeren", MailboxAction.Move,
                "Alle erfassten Nachrichten nach Bestätigung in den vom Server erkannten Papierkorb verschieben.",
                new(null, MailboxRole.Trash), folder.Role);

        void AddFolderAction(string title, MailboxAction action,
            string tip = "Alle Nachrichten des Ordners einschließlich ungeladener Nachrichten vor der Bestätigung erfassen.",
            BatchDestination? target = null, MailboxRole? expected = null)
        {
            var restriction = active ? ServerActionRestriction(action, target) : null;
            Menu(menu, title + " …", restriction ?? tip, async () =>
                await RunMailboxBatchAsync(account, path, title, action, target, "Gesamter Ordner einschließlich ungeladener Nachrichten",
                    token => _mailboxActions.SnapshotMailboxAsync(account, path, token), expected), enabled: restriction is null);
        }
    }

    private void AddTrashActions(ContextMenu menu, AccountConfig account, string path, bool selection, MessageIdentity? contextual = null)
    {
        var blocked = TrashActionRestriction(account, path);
        var selectedBlocked = blocked ?? (selection ? null : "Wähle mindestens eine Nachricht im Papierkorb aus.");
        Menu(menu, "Ausgewählte Nachrichten endgültig löschen …",
            selectedBlocked ?? "Nur die ausgewählten Nachrichten nach ausdrücklicher Bestätigung endgültig löschen.",
            async () => await RunTrashPurgeAsync(account, path, entire: false, contextual), enabled: selectedBlocked is null);
        Menu(menu, "Papierkorb leeren …", blocked ?? "Alle Nachrichten einschließlich ungeladener Nachrichten erfassen und anschließend bestätigen.",
            async () => await RunTrashPurgeAsync(account, path, entire: true), enabled: blocked is null);
    }

    private async Task OpenMailboxAsync(AccountNavigationItem navigation, string path, bool refreshFolders)
    {
        if (navigation.Account.Paused)
        {
            SetStatus("Dieses Konto ist pausiert. Du kannst es in der Kontenverwaltung wieder aktivieren.", false);
            return;
        }
        if (_refreshInProgress)
        {
            SetStatus("Ein Nachrichtenabruf läuft. Warte auf den Abschluss oder brich ihn ab.", false);
            return;
        }
        LeaveSmartFolder();
        if (_selectedAccount?.Id != navigation.Account.Id || _currentFolder != path)
            ResetMailboxView();
        var wasLoading = _loadingAccountFolders;
        _loadingAccountFolders = true;
        try
        {
            _selectedAccount = navigation.Account;
            _currentFolder = path;
            if (FavoritesListBox.SelectedItem is FavoriteNavigationItem favorite &&
                (favorite.Account.Account.Id != navigation.Account.Id || favorite.FolderPath != path)) FavoritesListBox.SelectedItem = null;
            foreach (var item in _accountNavigationItems) item.IsActive = ReferenceEquals(item, navigation);
            navigation.SelectedFolder = path;
            navigation.IsExpanded = true;
        }
        finally { _loadingAccountFolders = wasLoading; }
        try
        {
            await LoadFoldersAndMessagesAsync(refreshFolders);
        }
        catch (Exception error) { ReportMailboxError(error); }
    }

    private async Task ChangeMailboxFavoriteAsync(AccountConfig account, string path, bool add)
    {
        var list = _mailPreferences.FavoriteFolders.Where(item => item.AccountId != account.Id || item.FolderPath != path).ToList();
        if (add) list.Add(new(account.Id, path));
        _mailPreferences = _mailPreferences with { FavoriteFolders = list.ToArray() };
        await SaveFavoritesAsync();
        RefreshFavoriteNavigationItems();
        SetStatus(add ? "Ordner zu den Favoriten hinzugefügt." : "Ordner aus den Favoriten entfernt.", true);
    }

    private async Task InspectFolderAsync(AccountConfig account, string path)
    {
        if (_mailboxWork is not null) return;
        using var cancel = BeginMailboxWork();
        try
        {
            var details = await _mail.InspectMailboxAsync(account, path, cancel.Token);
            var role = new FolderNavigationItem(path, details.Folder.Role).RoleLabel;
            MessageBox.Show(this, $"Konto: {account.Email}\nServerordner: {path}\nTyp: {role}\n" +
                $"Nachrichten: {(details.Messages < 0 ? "Unbekannt" : details.Messages.ToString("N0"))}\n" +
                $"Ungelesen: {(details.Unread < 0 ? "Unbekannt" : details.Unread.ToString("N0"))}\n" +
                $"UIDVALIDITY: {(details.Validity == 0 ? "Unbekannt" : details.Validity.ToString())}",
                "Ordnereigenschaften", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { SetStatus("Ordnerprüfung abgebrochen.", false); }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }

    private async Task ChangeFolderNameAsync(AccountNavigationItem navigation, FolderNavigationItem folder, bool rename)
    {
        if (_mailboxWork is not null) return;
        var account = navigation.Account;
        var input = new TextBox { MaxLength = 120, Margin = new Thickness(0, 7, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(input, "Name des Ordners");
        var title = rename ? "Ordner umbenennen" : "Unterordner erstellen";
        var dialog = CreateMailboxDialog(title, $"Konto: {account.Email}\nServerordner: {folder.Path}\nNeuer Name",
            input, title + " und die Serveränderung bestätigen.", () => !string.IsNullOrWhiteSpace(input.Text));
        if (dialog.ShowDialog() != true) return;
        using var cancel = BeginMailboxWork();
        try
        {
            var changed = await _mail.ChangeMailboxAsync(account, folder.Path, input.Text.Trim(), rename, cancel.Token);
            if (rename)
            {
                var prefix = folder.Path + changed.Separator;
                _mailPreferences = _mailPreferences with { FavoriteFolders = _mailPreferences.FavoriteFolders.Select(item =>
                    item.AccountId == account.Id && (item.FolderPath == folder.Path ||
                        changed.Separator != '\0' && item.FolderPath.StartsWith(prefix, StringComparison.Ordinal))
                        ? item with { FolderPath = changed.Path + item.FolderPath[folder.Path.Length..] } : item).Distinct().ToArray() };
                await SaveFavoritesAsync();
            }
            await OpenMailboxAsync(navigation, rename ? changed.Path : folder.Path, refreshFolders: true);
            SetStatus($"Serverordner bestätigt: {changed.Path}", true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            SetStatus("Abgebrochen. Bitte die Ordnerliste abrufen, um den Serverzustand zu prüfen.", false);
        }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }

    private void ReaderMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement control) return;
        var menu = BuildContext(control);
        if (ReferenceEquals(control, ReaderBody))
        {
            menu.Items.Add(new MenuItem { Header = "Kopieren", Command = ApplicationCommands.Copy, CommandTarget = ReaderBody,
                InputGestureText = "Strg+C", ToolTip = "Den markierten Nurtext kopieren." });
            menu.Items.Add(new MenuItem { Header = "Alles markieren", Command = ApplicationCommands.SelectAll, CommandTarget = ReaderBody,
                InputGestureText = "Strg+A", ToolTip = "Den gesamten Nurtext markieren." });
            if (_latestMessageSecurityAnalysis is not null)
                Menu(menu, "Link-Wächter öffnen", "Internetadressen lokal untersuchen.", () => LinkWatcher_Click(control, new RoutedEventArgs()));
        }
        if (_selectedMessage is { HasAttachments: true })
            Menu(menu, "Anhang-Wächter öffnen", "Dateiinformationen ansehen und einzelne Anhänge kontrolliert speichern.",
                () => AttachmentWatcher_Click(control, new RoutedEventArgs()));
        e.Handled = menu.Items.Count == 0;
    }
}
