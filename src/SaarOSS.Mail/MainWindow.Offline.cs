// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Windows;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private bool _readingOffline;
    private bool _offlineLookup;
    private OfflinePageCursor? _offlineCursor;
    private const string OfflineActionHint = "Diese Ansicht zeigt lokale Kopien. Für Serveränderungen öffne den Ordner online und rufe ihn erneut ab.";

    private void OfflineCenter_Click(object sender, RoutedEventArgs e) => OpenOfflineCenter(this);

    internal void OpenOfflineCenter(Window owner, OfflineFolder? scope = null, bool cleanup = false)
    {
        if (IsProgramLocked) return;
        var known = _accountNavigationItems.SelectMany(item => item.Folders.Where(folder => folder.Selectable)
            .Select(folder => new OfflineFolder(item.Account.Id, folder.Path, folder.Role))).ToArray();
        new OfflineCenterWindow(_accounts.ToArray(), known, _mailPreferences.OfflineStorage ?? new(), _mail,
            SetOfflineModeAsync, async limits =>
            {
                var preferences = _mailPreferences with { OfflineStorage = limits };
                await _mailPreferencesStore.SaveAsync(preferences);
                _mailPreferences = preferences;
            }, ShowOfflineSearchResults, scope, cleanup, status => { _offlineActivity = status; UpdateConnectionCaption(); }) { Owner = owner, Icon = Icon }.ShowDialog();
    }

    private async void ToggleOffline_Click(object sender, RoutedEventArgs e)
    {
        try { await SetOfflineModeAsync(!OfflineNetwork.IsOffline); }
        catch (Exception error) { SetStatus("Der Offline-Modus konnte nicht umgestellt werden. " + UserMessageFormatter.ToGerman(error), false); }
    }

    private async Task SetOfflineModeAsync(bool value)
    {
        if (IsProgramLocked || _mailboxWork is not null)
            throw new InvalidOperationException("Warte, bis die laufende Serveraktion abgeschlossen ist.");
        if (OfflineNetwork.IsOffline == value) return;
        var preferences = _mailPreferences with { ManuallyOffline = value };
        // Beim Einschalten keine weiteren Netzwerkoperationen zulassen, während die Einstellung gespeichert wird.
        if (value) OfflineNetwork.SetOffline(true);
        _navigationLoad?.Cancel();
        _refreshCancellation?.Cancel();
        _smartLoad?.Cancel();
        _readerLoad?.Cancel();
        _messageRequest++;
        try { await _mailPreferencesStore.SaveAsync(preferences); }
        catch
        {
            OfflineNetwork.SetOffline(_mailPreferences.ManuallyOffline);
            UpdateOfflineModeButton();
            throw;
        }
        _mailPreferences = preferences;
        OfflineNetwork.SetOffline(value);
        _inboxBaseline.Clear();
        UpdateOfflineModeButton();
        _offlineLookup = false;
        ConfigureAutoRefresh(preferences.AutoRefreshMinutes);
        ResetMailboxView();
        if (InSmartFolder) await RefreshSmartAsync();
        else if (_selectedAccount is not null) await LoadFoldersAndMessagesAsync();
        else if (value) ShowOfflineStatus();
    }

    private void UpdateOfflineModeButton()
    {
        OfflineModeButton.Content = OfflineNetwork.IsOffline ? "Online gehen" : "Offline gehen";
        OfflineModeButton.ToolTip = OfflineNetwork.IsOffline
            ? "Netzwerkzugriffe wieder erlauben. Offline-Entwürfe bleiben Entwürfe."
            : "Abrufe abbrechen und SaarOSS Mail manuell offline schalten.";
        UpdateConnectionCaption();
    }

    private void ShowOfflineStatus()
    {
        UpdateConnectionCaption();
        InfoBanner.Text = "Lokale Nachrichtenkopien können veraltet sein. Serveraktionen sind in dieser Ansicht gesperrt.";
        InfoIcon.Text = "ⓘ";
        SetAccountControlsEnabled(_selectedAccount is not null || InSmartFolder || _offlineLookup);
    }

    private async Task<bool> LoadOfflineFoldersAsync(AccountConfig account, bool allowEmpty, CancellationToken token)
    {
        var rows = await Task.Run(OfflineDesktop.Store.Folders, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(account, _selectedAccount)) return false;
        var list = rows.Where(folder => folder.AccountId == account.Id).ToArray();
        if (!allowEmpty && list.Length == 0) return false;
        if (FindNavigationItem(account) is { } navigation)
        {
            _loadingAccountFolders = true;
            try
            {
                foreach (var item in list.Where(item => !navigation.Folders.Any(known => known.Path == item.Path)))
                    navigation.Folders.Add(new FolderNavigationItem(item.Path, item.Role));
                if (!navigation.Folders.Any(folder => folder.Selectable && folder.Path == _currentFolder) && list.Length > 0)
                    _currentFolder = list[0].Path;
                navigation.SelectedFolder = _currentFolder;
                RefreshFavoriteNavigationItems();
            }
            finally { _loadingAccountFolders = false; }
        }
        return await LoadOfflineRowsAsync(account, _currentFolder, append: false, token);
    }

    private async Task<bool> LoadOfflineRowsAsync(AccountConfig account, string path, bool append, CancellationToken token)
    {
        var request = ++_messageRequest;
        var after = append ? _offlineCursor : null;
        var (folder, page) = await Task.Run(() =>
        {
            var stored = OfflineDesktop.Store.Folders().FirstOrDefault(item => item.AccountId == account.Id && item.Path == path);
            return (stored, OfflineDesktop.Store.ReadPage(account.Id, path, after, 40, token));
        }, token);
        token.ThrowIfCancellationRequested();
        if (request != _messageRequest || !ReferenceEquals(account, _selectedAccount) || _currentFolder != path) return false;
        if (folder is null && page.Messages.Length == 0 && !OfflineNetwork.IsOffline) return false;
        _offlineLookup = false;
        _readingOffline = true;
        _mailboxActionSupport = null;
        _mailboxValidity = folder?.UidValidity ?? 0;
        if (page.Messages.LastOrDefault() is { Summary: var lastRow }) _offlineCursor = OfflinePageCursor.From(lastRow);
        _nextMessageOffset = (append ? _nextMessageOffset : 0) + page.Messages.Length;
        DisplayOfflineRows(page.Messages, append);
        LastRefreshLabel.Text = folder?.LastComplete is { } last ? $"Bestätigter Abgleich · {last.ToLocalTime():g}" : "Kein vollständiger Abgleich bestätigt";
        _offlineLastConfirmed = folder?.LastComplete;
        _hasOlderMessages = page.Messages.Length != 0 && _nextMessageOffset < page.TotalMatches;
        LoadOlderButton.Visibility = _hasOlderMessages ? Visibility.Visible : Visibility.Collapsed;
        LoadOlderButton.IsEnabled = _hasOlderMessages;
        SetStatus(page.TotalMatches == 0 ? "Für diesen Ordner sind keine lokalen Nachrichten verfügbar."
            : $"{_messages.Count:N0} {(_messages.Count == 1 ? "lokale Übersicht" : "lokale Übersichten")} geladen · " +
                $"{page.TotalMatches:N0} {(page.TotalMatches == 1 ? "gespeicherte Kopie" : "gespeicherte Kopien")} im Ordner", false);
        return true;
    }

    private async Task LoadOfflineSmartAsync(SmartFolder model, CancellationToken token = default)
    {
        var filters = model.BaseCriteria;
        var accounts = SmartAccounts(model, false).Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        var rows = await Task.Run(() =>
        {
            var scopes = OfflineDesktop.Store.Folders().Where(folder => accounts.Contains(folder.AccountId) &&
                model.IncludesFolder(new MailboxFolder(folder.Path, folder.Role, Selectable: true, AllowsChildren: false), filters)).ToArray();
            return scopes.SelectMany(scope => OfflineDesktop.Store.Search(new(filters.Text, scope.AccountId, scope.Path,
                    Read: filters.Read == SmartReadStatus.Any ? null : filters.Read == SmartReadStatus.Read,
                    Flagged: filters.Flagged ? true : null, Attachments: filters.Attachments ? true : null), token).Messages)
                .Where(row => (filters with { Text = "" }).Matches(row.Summary)).OrderByDescending(row => row.Summary.Date).Take(200).ToArray();
        }, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_smartFolder, model) || !OfflineNetwork.IsOffline) return;
        _readingOffline = true;
        _offlineLookup = false;
        DisplayOfflineRows(rows, append: false);
        SmartServerSearchButton.IsEnabled = false;
        LoadOlderButton.Visibility = Visibility.Collapsed;
        SmartScopeLabel.Text = "Offline · bis zu 200 gespeicherte Treffer · weitere Servernachrichten nicht durchsucht";
    }

    private void ShowOfflineSearchResults(OfflineSearchResult result)
    {
        if (IsProgramLocked) return;
        _navigationLoad?.Cancel();
        _smartLoad?.Cancel();
        _messageRequest++;
        _offlineLookup = true;
        _readingOffline = true;
        _messageFilter = MessageFilter.All;
        SearchBox.Clear();
        DisplayOfflineRows(result.Messages.Where(row => _accounts.Any(account => account.Id == row.Summary.AccountId)), false);
        MessagesTitle.Text = "Lokale Suchergebnisse";
        _hasOlderMessages = false;
        LoadOlderButton.Visibility = Visibility.Collapsed;
        LastRefreshLabel.Text = $"{result.TotalMatches:N0} lokale Treffer · {result.Examined:N0} Übersichten geprüft";
        InfoBanner.Text = $"{result.HeadersOnly:N0} nur als Übersicht · {result.OpenPgpNotSearched:N0} OpenPGP-Inhalte nicht durchsucht. Servernachrichten außerhalb des Offline-Speichers wurden nicht geprüft.";
    }

    private void DisplayOfflineRows(IEnumerable<OfflineMailHeader> rows, bool append)
    {
        ResetReader();
        if (!append) _messages.Clear();
        var known = _messages.Select(item => item.Identity).ToHashSet();
        foreach (var row in rows.Where(row => known.Add(row.Summary.Identity)))
        {
            row.Summary.OfflineLabel = (row.Availability switch
            {
                OfflineAvailability.Content => "Lokal · Nurtext verfügbar",
                OfflineAvailability.OpenPgp => "Lokal · OpenPGP",
                _ => "Lokal · nur Übersicht"
            }) + $" · gespeichert {row.StoredAt.ToLocalTime():g}" + (row.Stale ? " · möglicherweise veraltet" : "");
            _messages.Add(row.Summary);
        }
        ApplyListFilter();
        ShowOfflineStatus();
    }

    private static async Task<(SafeMessageContent Content, MessageSafetyReport? Report)> ReadOfflineAsync(MailSummary item, CancellationToken token)
    {
        return await Task.Run(() =>
        {
            var cached = OfflineDesktop.Store.Body(item.Identity);
            if (cached?.CipherMime is { } cipher)
            {
                try { return (MailService.ReadStoredOpenPgp(cached, null, null, token), cached.SafetyHeaders); }
                finally { CryptographicOperations.ZeroMemory(cipher); }
            }
            return (cached?.SafeText ?? new SafeMessageContent("Für diese Nachricht wurde nur die Übersicht lokal gespeichert.", false),
                cached?.SafetyHeaders);
        }, token);
    }
}
