// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only
// This program is distributed under the GNU GPL version 3. See the repository LICENSE file.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using MailKit;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Navigation;
using System.Windows.Media.Imaging;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow : Window
{
    private readonly AccountStore _accountStore = new();
    private readonly SaarOSS.Mail.Services.MailService _mail = new();
    private readonly IMailboxReader _mailboxReader;
    private readonly IMailboxActionTransport _mailboxActions;
    private readonly IMailboxTrashTransport _mailboxTrash;
    private readonly Func<AccountConfig, bool, AccountLogin?, CancellationToken, bool, Task<ConnectionCheck>> _accountEndpointCheck;
    private readonly UpdateService _updateService = new();
    private readonly NavigationStateStore _navigationStateStore = new();
    private readonly MailPreferencesStore _mailPreferencesStore = new();
    private readonly UiLayoutSettingsStore _uiLayoutSettingsStore = new();
    private readonly OutgoingDraftStore _outgoingDraftStore = new();
    private readonly DiagnosticLog _diagnostics = App.Diagnostics;
    private readonly ObservableCollection<AccountConfig> _accounts = new();
    private readonly ObservableCollection<AccountNavigationItem> _accountNavigationItems = new();
    private readonly ObservableCollection<FavoriteNavigationItem> _favoriteNavigationItems = new();
    private readonly ReplaceableCollection<MailSummary> _messages = new();
    private readonly ReplaceableCollection<MailSummary> _visibleMessages = new();
    private readonly System.Windows.Threading.DispatcherTimer _autoRefreshTimer = new();
    private readonly System.Windows.Threading.DispatcherTimer _saveUiSettingsTimer = new();
    private MailPreferences _mailPreferences = new();
    private UiLayoutSettings _uiLayoutSettings = new();
    private AccountConfig? _selectedAccount;
    private MailSummary? _selectedMessage;
    private string _currentFolder = "INBOX";
    private bool _ready;
    private bool _loadingAccountFolders;
    private int _messageRequest;
    private bool _hasOlderMessages;
    private MessageFilter _messageFilter;
    private bool _uiSettingsLoaded;
    private bool _allowWindowClose;
    private bool _savingOnClose;
    private string _loadedBody = "";
    private MessageSecurityAnalysis? _latestMessageSecurityAnalysis;
    private CancellationTokenSource? _readerLoad;
    private PhishingAssessment _phishingAssessment = PhishingAssessment.NotChecked;
    private const string NoTechnicalAnalysis = "Für die ausgewählte Nachricht liegen keine technischen Einzelheiten vor.";
    private string _technicalAnalysis = NoTechnicalAnalysis;

    private enum MessageFilter { All, Unread, Important, WithAttachment }

    public MainWindow() : this(null, null) { }

    internal MainWindow(IMailboxReader? mailboxReader, IMailboxActionTransport? mailboxActions)
        : this(mailboxReader, mailboxActions, null) { }

    internal MainWindow(IMailboxReader? mailboxReader, IMailboxActionTransport? mailboxActions,
        Func<AccountConfig, bool, AccountLogin?, CancellationToken, bool, Task<ConnectionCheck>>? accountEndpointCheck, AccountChanges? accountChanges = null)
    {
        _accountEndpointCheck = accountEndpointCheck ?? _mail.CheckAccountEndpointAsync;
        if (accountChanges is not null) _accountChanges = accountChanges;
        _mailboxReader = mailboxReader ?? _mail;
        _mailboxActions = mailboxActions ?? _mail;
        _mailboxTrash = mailboxActions as IMailboxTrashTransport ?? _mail;
        InitializeComponent();
        ReaderBody.ContextMenu = new ContextMenu();
        UpdateMailboxSelection();
        InitializeProgramLock();
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "saaross-mail.ico");
            if (File.Exists(iconPath))
            {
                using var iconStream = File.OpenRead(iconPath);
                Icon = BitmapFrame.Create(iconStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
        }
        catch (Exception exception)
        {
            _diagnostics.Warning("Programmsymbol", "Das SaarOSS-Mail-Symbol konnte nicht geladen werden: " + exception.GetType().Name);
        }
        AccountNavigationList.ItemsSource = _accountNavigationItems;
        FavoritesListBox.ItemsSource = _favoriteNavigationItems;
        MessageList.ItemsSource = _visibleMessages;
        _autoRefreshTimer.Tick += async (_, _) => await RefreshAllCoreAsync(automatic: true);
        _saveUiSettingsTimer.Interval = TimeSpan.FromMilliseconds(450);
        _saveUiSettingsTimer.Tick += async (_, _) =>
        {
            _saveUiSettingsTimer.Stop();
            await SaveUiLayoutSettingsAsync();
        };
        var productVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3)
            ?? "unbekannt";
        VersionLabel.Text = "Version " + productVersion;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _mailPreferences = await _mailPreferencesStore.LoadAsync();
            FavoritesPanel.IsExpanded = _mailPreferences.FavoritesExpanded;
            OfflineNetwork.SetOffline(_mailPreferences.ManuallyOffline);
            UpdateOfflineModeButton();
            ReloadSmartNavigation();
            _uiLayoutSettings = await _uiLayoutSettingsStore.LoadAsync();
            ProtectionFileExpander.IsExpanded = _uiLayoutSettings.ProtectionFileExpanded;
            ApplySavedWindowSizeAndPosition();
            ApplyLayoutSettings();
            ApplyStoredColumnLayout();
            ApplyAppearance(_uiLayoutSettings.Appearance);
            UpdateViewMenuChecks();
            _uiSettingsLoaded = true;
            try { await _accountChanges.RecoverAsync(async () => await _accountStore.LoadAsync()); }
            catch (Exception) { _diagnostics.Warning("Kontenverwaltung", "Eine unterbrochene Zugangsänderung konnte nicht automatisch geprüft werden."); }
            var stored = await _accountStore.LoadAsync();
            var expandedIds = await _navigationStateStore.LoadExpandedAccountsAsync();
            try
            {
                foreach (var time in await _accountStore.LoadFetchTimesAsync()) _lastFetched[time.Key] = time.Value;
            }
            catch (Exception) { _diagnostics.Warning("Kontenverwaltung", "Gespeicherte Abrufzeiten konnten nicht gelesen werden."); }
            foreach (var account in stored)
            {
                _accounts.Add(account);
                _lastAttempt.TryAdd(account.Id, DateTimeOffset.UtcNow);
            }
            foreach (var account in stored)
                _accountNavigationItems.Add(new AccountNavigationItem(account) { IsExpanded = expandedIds.Contains(account.Id) });
            RefreshFavoriteNavigationItems();
            ConfigureAutoRefresh(_mailPreferences.AutoRefreshMinutes);
            var active = _accountNavigationItems.FirstOrDefault(item => !item.Account.Paused && item.IsExpanded)
                ?? _accountNavigationItems.FirstOrDefault(item => !item.Account.Paused);
            if (active is not null)
            {
                _ready = false;
                if (expandedIds.Count == 0) active.IsExpanded = true;
                active.IsActive = true;
                _selectedAccount = active.Account;
                _currentFolder = active.SelectedFolder ?? "INBOX";
                _ready = true;
                await LoadFoldersAndMessagesAsync();
            }
            else
            {
                _ready = true;
                ShowNoAccountState();
                if (_accounts.Count > 0) InfoBanner.Text = "Alle Konten sind pausiert. In der Kontenverwaltung kannst du sie wieder aktivieren.";
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Programmstart/Konten laden", ex);
            _ready = true;
            ShowNoAccountState();
            SetStatus("Die lokale Kontodatei konnte nicht gelesen werden.\n\n" + UserMessageFormatter.ToGerman(ex), false);
        }
    }

    private void ShowNoAccountState()
    {
        _navigationLoad?.Cancel();
        LeaveSmartFolder();
        _selectedAccount = null;
        _selectedMessage = null;
        _currentFolder = "INBOX";
        ResetMailboxView();
        NoAccountState.Visibility = Visibility.Visible;
        SetAccountControlsEnabled(false);
        ModeLabel.Text = "Sicherheitszentrum";
        UpdateConnectionCaption();
        CountLabel.Text = "0 Nachrichten";
        InfoBanner.Text = "Noch kein E-Mail-Konto verbunden. Füge ein Konto hinzu, um echte Nachrichten abzurufen.";
        ResetReader();
        AnalysisStatus.Text = "Wartet auf Konto";
        InfoIcon.Text = "ⓘ";
        InfoIcon.Foreground = AppearanceTheme.Brush("Info");
        SettingsButton.IsEnabled = true;
        SearchPlaceholder.Visibility = Visibility.Visible;
        AnalysisText.Text = "SaarOSS Mail ruft keine E-Mails ohne deine eingerichteten Zugangsdaten ab.";
    }

    private void SetAccountControlsEnabled(bool enabled)
    {
        RefreshButton.IsEnabled = enabled;
        RefreshAllButton.IsEnabled = !OfflineNetwork.IsOffline && !_refreshInProgress && _accounts.Any(account => !account.Paused);
        SettingsButton.IsEnabled = true;
        SearchBox.IsEnabled = enabled;
        AllFilterButton.IsEnabled = enabled;
        UnreadFilterButton.IsEnabled = enabled;
        ImportantFilterButton.IsEnabled = enabled;
        AttachmentFilterButton.IsEnabled = enabled;
        UpdateMailboxSelection();
    }

    private CancellationTokenSource? _navigationLoad;

    private async Task LoadFoldersAndMessagesAsync(bool refreshFolders = true)
    {
        if (_selectedAccount is not { Paused: false } account)
        {
            ShowNoAccountState();
            return;
        }
        NoAccountState.Visibility = Visibility.Collapsed;
        SetAccountControlsEnabled(true);
        _navigationLoad?.Cancel();
        using var request = new CancellationTokenSource();
        _navigationLoad = request;
        UpdateReaderIdle();
        UpdateConnectionCaption();
        FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Visible;
        CancelSmartLoadButton.IsEnabled = true;
        try
        {
            if (OfflineNetwork.IsOffline)
            {
                await LoadOfflineFoldersAsync(account, allowEmpty: true, request.Token);
                return;
            }
            if (!refreshFolders)
            {
                await LoadMessagesAsync(token: request.Token);
                return;
            }
            SetStatus("Verbinde verschlüsselt …", true);
            var (folders, unreadCounts) = await _mailboxReader.ReadNavigationAsync(account, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, _selectedAccount)) return;
            _connectionUnavailable = false;
            _smartCatalog[account.Id] = folders;
            var navigationItem = FindNavigationItem(account);
            if (navigationItem is null) return;
            navigationItem.SetConnectionIssue("");
            _loadingAccountFolders = true;
            navigationItem.Folders.Clear();
            var ordered = folders.OrderBy(folder => folder.Role == MailboxRole.Inbox ? 0 : 1).ThenBy(folder => folder.Path, StringComparer.CurrentCultureIgnoreCase);
            foreach (var folder in ordered)
                navigationItem.Folders.Add(new FolderNavigationItem(folder.Path, folder.Role, folder.Selectable, folder.AllowsChildren)
                    { UnreadCount = unreadCounts.GetValueOrDefault(folder.Path) });
            if (navigationItem.Folders.Count == 0) navigationItem.Folders.Add(new FolderNavigationItem("INBOX", MailboxRole.Inbox));
            if (!navigationItem.Folders.Any(folder => folder.Selectable && folder.Path == _currentFolder))
            {
                ResetMailboxView();
                _currentFolder = navigationItem.Folders.FirstOrDefault(folder => folder.Selectable)?.Path ?? "INBOX";
            }
            navigationItem.SelectedFolder = _currentFolder;
            _loadingAccountFolders = false;
            RefreshFavoriteNavigationItems();
            await LoadMessagesAsync(token: request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(account, _selectedAccount)) return;
            ModeLabel.Text = "Sicherheitszentrum";
            InfoBanner.Text = "IMAP-Verbindung verschlüsselt. Nachrichtenübersicht im Nur-Lese-Modus; Inhalte werden erst nach Auswahl als bestätigter Nurtext abgerufen.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (ReferenceEquals(_navigationLoad, request) && ReferenceEquals(account, _selectedAccount) && !_savingOnClose)
                SetStatus("Abruf abgebrochen. Bereits geladene Nachrichten bleiben erhalten.", false);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_navigationLoad, request) || !ReferenceEquals(account, _selectedAccount) || request.IsCancellationRequested) return;
            _connectionUnavailable = true;
            if (!refreshFolders) { ReportMailboxError(ex); return; }
            _diagnostics.Error("IMAP-Ordnerabruf", ex);
            try
            {
                if (await LoadOfflineFoldersAsync(account, allowEmpty: false, request.Token)) return;
            }
            catch (Exception error)
            { _diagnostics.Warning("Offline-Speicher", "Lokale Kopien konnten nach dem Verbindungsfehler nicht gelesen werden. " + error.GetType().Name); }
            FindNavigationItem(account)?.SetConnectionIssue(UserMessageFormatter.ToGerman(ex));
            SetStatus("Verbindung oder Abruf fehlgeschlagen.\n\n" + UserMessageFormatter.ToGerman(ex), false);
            InfoBanner.Text = "Keine Nachrichtendaten wurden verändert. Prüfe Zugangsdaten, Serverprofil und die Internetverbindung.";
            _loadingAccountFolders = false;
            ResetMailboxView();
        }
        finally
        {
            if (ReferenceEquals(_navigationLoad, request))
            {
                _navigationLoad = null;
                UpdateReaderIdle();
                UpdateConnectionCaption();
                if (_smartLoad is null && !_refreshInProgress) FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task LoadMessagesAsync(bool appendOlder = false, CancellationToken token = default)
    {
        if (_selectedAccount is not { Paused: false } account) return;
        var path = _currentFolder;
        if (OfflineNetwork.IsOffline || appendOlder && _readingOffline)
        {
            await LoadOfflineRowsAsync(account, path, appendOlder, token);
            return;
        }
        var request = ++_messageRequest;
        FetchProgress.Visibility = Visibility.Visible;
        LastRefreshLabel.Text = "Abruf läuft …";
        SetStatus(appendOlder ? "Lade ältere Nachrichtenübersichten …" : "Lese Nachrichtenübersicht …", true);
        try
        {
            var skipNewest = appendOlder ? _nextMessageOffset : 0;
            var retain = !appendOlder && ActiveMailbox is MailboxIdentity identity
                ? _messages.Where(item => item.Identity.Mailbox == identity).Select(item => item.Uid).ToArray() : [];
            var page = await _mailboxReader.LoadSummariesAsync(account, path, skipNewest, 20, token,
                retainedValidity: _mailboxValidity, retainedUids: retain);
            token.ThrowIfCancellationRequested();
            if (request != _messageRequest || !ReferenceEquals(account, _selectedAccount) || path != _currentFolder) return;
            if (_readingOffline) ResetMailboxView();
            if (_offlineLookup) MessagesTitle.Text = "Nachrichten";
            _readingOffline = _offlineLookup = false;
            if (_mailboxValidity != 0 && page.UidValidity != _mailboxValidity)
            {
                ResetMailboxView();
                if (appendOlder) { await LoadMessagesAsync(token: token); return; }
            }
            RememberOrdinaryPage(account, path, page, appendOlder);
            _mailboxValidity = page.UidValidity;
            _connectionUnavailable = false;
            _nextMessageOffset = page.NextOffset;
            if (!appendOlder || page.ActionSupport is not null) _mailboxActionSupport = page.ActionSupport;
            if (page.ActionSupport is not null) _trashRestrictions.Remove((account.Id, path));
            if (!appendOlder) _messages.Clear();
            var loaded = _messages.Select(item => item.Identity).ToHashSet();
            foreach (var item in page.Messages.Where(item => IsSelectableMessage(item) && loaded.Add(item.Identity)))
                _messages.Add(item);
            _hasOlderMessages = page.HasOlderMessages;
            LoadOlderButton.IsEnabled = _hasOlderMessages;
            LoadOlderButton.Visibility = _hasOlderMessages ? Visibility.Visible : Visibility.Collapsed;
            ApplyListFilter();
            MarkFetchSuccess(account);
            LastRefreshLabel.Text = "Zuletzt erfolgreich: " + LastFetchLabel(account);
            if (!_refreshInProgress)
            {
                if (!appendOlder && (page.ActualRole == MailboxRole.Inbox || path == "INBOX")) ObserveInbox(account, path, page);
                await PersistFetchTimesAsync();
            }
            SetStatus($"{_messages.Count} Nachrichtenübersichten geladen · wähle eine Nachricht, um ihren Nurtext zu öffnen", true);
        }
        catch (MailboxChangedException) when (request == _messageRequest && ReferenceEquals(account, _selectedAccount) && path == _currentFolder)
        {
            ResetMailboxView();
            throw;
        }
        finally
        {
            if (request == _messageRequest) FetchProgress.Visibility = Visibility.Collapsed;
        }
    }

    private async void LoadOlder_Click(object sender, RoutedEventArgs e)
    {
        if (InSmartFolder) { await RefreshSmartAsync(older: true); return; }
        if (_refreshInProgress || _navigationLoad is not null) return;
        using var request = new CancellationTokenSource();
        BeginFetch(request);
        try { await LoadMessagesAsync(appendOlder: true, token: request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { SetStatus("Nachladen abgebrochen.", false); }
        catch (Exception ex) { _diagnostics.Error("Ältere Nachrichten laden", ex); SetStatus(UserMessageFormatter.ToGerman(ex), false); }
        finally { EndFetch(); }
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e) => await RefreshAllCoreAsync();

    private async Task RefreshAllCoreAsync(bool automatic = false)
    {
        if (OfflineNetwork.IsOffline) return;
        if (_rulesWindowOpen || _refreshInProgress || _navigationLoad is not null || _smartLoad is not null || _mailboxWork is not null || _accountsDialogOpen ||
            _accountEdits.CurrentCount == 0 || !_ready || IsProgramLocked) return;
        var now = DateTimeOffset.UtcNow;
        var targets = _accounts.Where(account => !account.Paused && (!automatic ||
            AccountManagement.Due(account, _mailPreferences.AutoRefreshMinutes, _lastAttempt.GetValueOrDefault(account.Id), now))).ToArray();
        if (targets.Length == 0) return;
        using var request = new CancellationTokenSource();
        var token = request.Token;
        BeginFetch(request);
        var succeeded = 0;
        var attempted = 0;
        var failed = 0;
        var newMail = 0;
        try
        {
            foreach (var account in targets)
            {
                if (token.IsCancellationRequested) break;
                if (!_accounts.Contains(account) || account.Paused) continue;
                attempted++;
                _lastAttempt[account.Id] = DateTimeOffset.UtcNow;
                SetStatus($"Abruf {attempted:N0} von {targets.Length:N0} · {account.DisplayName} …", true);
                try
                {
                    if (_selectedAccount?.Id == account.Id && _currentFolder == "INBOX")
                    {
                        await LoadMessagesAsync(token: token);
                        newMail += ObserveInbox(account, _currentFolder, _mailboxValidity, _messages);
                    }
                    else
                    {
                        if (!_smartCatalog.ContainsKey(account.Id))
                            _smartCatalog[account.Id] = await _mailboxReader.ListMailboxesAsync(account, token);
                        var inbox = KnownSmartFolders(account.Id).FirstOrDefault(mailbox => mailbox.Role == MailboxRole.Inbox && mailbox.Selectable) ??
                            throw new MailboxRequestException("Der Server meldet keinen auswählbaren Posteingang.");
                        var key = new SmartSourceKey(account.Id, inbox.Path);
                        var previous = _smartIndex.Get(key);
                        var page = await _mailboxReader.LoadSummariesAsync(account, inbox.Path, 0, SmartMailboxIndex.PageSize, token,
                            retainedValidity: previous?.Validity ?? 0, retainedUids: _smartIndex.Retained(key));
                        token.ThrowIfCancellationRequested();
                        RememberOrdinaryPage(account, inbox.Path, page, older: false);
                        if (_smartServerIndex?.Get(key) is { } searched && searched.Validity != page.UidValidity) _smartServerIndex.Remove(key);
                        _smartAccountNotes.Remove(account.Id);
                        _smartSourceNotes.Remove(key);
                        newMail += ObserveInbox(account, inbox.Path, page);
                    }
                    MarkFetchSuccess(account);
                    succeeded++;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    failed++;
                    var detail = error is MailboxRequestException ? error.Message : UserMessageFormatter.ToGerman(error);
                    FindNavigationItem(account)?.SetConnectionIssue(detail);
                    if (InSmartFolder) _smartAccountNotes[account.Id] = "Posteingang nicht erneut bestätigt. " + detail;
                    _diagnostics.Error("Kontenabruf", error);
                }
            }

            var notice = newMail > 0 ? $" Neue Nachrichten in {newMail} Konto/Konten." : "";
            var aborted = token.IsCancellationRequested ? " Abgebrochen. Bereits geladene Nachrichten bleiben erhalten." : "";
            _connectionUnavailable = failed > 0;
            SetStatus($"Abruf: {succeeded} erfolgreich, {Math.Max(0, failed)} fehlgeschlagen.{aborted}{notice}", failed == 0 && !token.IsCancellationRequested);
            await PersistFetchTimesAsync();
            if (_smartFolder is { } folder)
            {
                SetSmartSources(BuildSmartSources(folder, server: _smartServerIndex is not null));
                ApplySmartRows();
            }
        }
        finally { EndFetch(); }
    }

    private CancellationTokenSource? _refreshCancellation;

    private void BeginFetch(CancellationTokenSource request)
    {
        _refreshCancellation = request;
        _refreshInProgress = true;
        FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Visible;
        CancelSmartLoadButton.IsEnabled = true;
        RefreshAllButton.IsEnabled = false;
        UpdateConnectionCaption();
    }

    private void EndFetch()
    {
        _refreshCancellation = null;
        _refreshInProgress = false;
        RefreshAllButton.IsEnabled = !OfflineNetwork.IsOffline && _accounts.Any(account => !account.Paused);
        FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Collapsed;
        UpdateConnectionCaption();
        UpdateReaderIdle();
    }

    private void ConfigureAutoRefresh(int minutes)
    {
        _autoRefreshTimer.Stop();
        if (OfflineNetwork.IsOffline) return;
        if (!_accounts.Any(account => AccountManagement.RefreshPeriod(account, minutes) > 0)) return;
        _autoRefreshTimer.Interval = TimeSpan.FromSeconds(20);
        _autoRefreshTimer.Start();
    }

    private async void AccountToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _loadingAccountFolders) return;
        if (sender is not ToggleButton toggle || toggle.DataContext is not AccountNavigationItem item) return;
        if (!item.IsExpanded)
        {
            await SaveNavigationStateAsync();
            return;
        }
        await OpenMailboxAsync(item, item.SelectedFolder ?? "INBOX", refreshFolders: true);
        await SaveNavigationStateAsync();
    }

    private async void AccountFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingAccountFolders || sender is not ListBox list ||
            list.Tag is not AccountNavigationItem item || list.SelectedItem is not FolderNavigationItem { Selectable: true } folder ||
            ReferenceEquals(item.Account, _selectedAccount) && folder.Path == _currentFolder) return;
        await OpenMailboxAsync(item, folder.Path, refreshFolders: false);
    }

    private async void Favorite_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RemoveFavoriteButton.IsEnabled = FavoritesListBox.SelectedItem is FavoriteNavigationItem;
        if (!_ready || FavoritesListBox.SelectedItem is not FavoriteNavigationItem favorite) return;
        try
        {
            await OpenMailboxAsync(favorite.Account, favorite.FolderPath, refreshFolders: true);
            await SaveNavigationStateAsync();
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Favoritenordner öffnen", ex);
            SetStatus("Der Favoritenordner konnte nicht geöffnet werden.\n\n" + UserMessageFormatter.ToGerman(ex), false);
        }
    }

    private async void AddFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is null || string.IsNullOrWhiteSpace(_currentFolder)) return;
        var existing = _mailPreferences.FavoriteFolders.ToList();
        if (existing.Any(item => item.AccountId == _selectedAccount.Id && item.FolderPath.Equals(_currentFolder, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("Dieser Ordner ist bereits in den Favoriten.", true);
            return;
        }
        existing.Add(new FavoriteFolderReference(_selectedAccount.Id, _currentFolder));
        _mailPreferences = _mailPreferences with { FavoriteFolders = existing.ToArray() };
        await SaveFavoritesAsync();
        RefreshFavoriteNavigationItems();
        SetStatus("Ordner zu den Favoriten hinzugefügt.", true);
    }

    private async void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (FavoritesListBox.SelectedItem is not FavoriteNavigationItem selected) return;
        _mailPreferences = _mailPreferences with
        {
            FavoriteFolders = _mailPreferences.FavoriteFolders.Where(item =>
                !(item.AccountId == selected.Account.Account.Id && item.FolderPath.Equals(selected.FolderPath, StringComparison.OrdinalIgnoreCase))).ToArray()
        };
        await SaveFavoritesAsync();
        RefreshFavoriteNavigationItems();
        SetStatus("Favorit entfernt. Der Ordner und seine Nachrichten wurden nicht verändert.", true);
    }

    private async Task SaveFavoritesAsync()
    {
        try { await _mailPreferencesStore.SaveAsync(_mailPreferences); }
        catch (Exception ex) { _diagnostics.Warning("Favoriten speichern", UserMessageFormatter.ToGerman(ex)); }
    }

    private void RefreshFavoriteNavigationItems()
    {
        _favoriteNavigationItems.Clear();
        foreach (var favorite in _mailPreferences.FavoriteFolders)
        {
            var account = _accountNavigationItems.FirstOrDefault(item => item.Account.Id == favorite.AccountId);
            if (account is not null) _favoriteNavigationItems.Add(new FavoriteNavigationItem(account, favorite.FolderPath));
        }
        FavoriteEmptyLabel.Visibility = _favoriteNavigationItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoveFavoriteButton.IsEnabled = false;
    }

    private void UpdateFolderUnreadCount(string accountId, string folderPath, int? unreadCount)
    {
        var folder = _accountNavigationItems.FirstOrDefault(item => item.Account.Id == accountId)?.Folders.FirstOrDefault(item =>
            item.Path.Equals(folderPath, StringComparison.OrdinalIgnoreCase));
        if (folder is not null) folder.UnreadCount = unreadCount;
    }

    private AccountNavigationItem? FindNavigationItem(AccountConfig account) =>
        _accountNavigationItems.FirstOrDefault(item => ReferenceEquals(item.Account, account));

    private async Task SaveNavigationStateAsync()
    {
        try
        {
            await _navigationStateStore.SaveExpandedAccountsAsync(
                _accountNavigationItems.Where(item => item.IsExpanded).Select(item => item.Account.Id));
        }
        catch (Exception ex) { _diagnostics.Warning("Konten-Navigationszustand", UserMessageFormatter.ToGerman(ex)); }
    }

    private async Task OpenMessageReaderAsync(MailSummary item, Func<CancellationToken, Task<SafeMessageContent>>? unlock = null)
    {
        if (!IsSelectableMessage(item) || !_visibleMessages.Contains(item)) return;
        if (unlock is null && _selectedMessage?.Identity == item.Identity && _loadedBody.Length > 0) return;
        MessageList.SelectedItem = item;
        _readerLoad?.Cancel();
        _loadedBody = "";
        SetOpenPgpReader(null, null);
        _latestMessageSecurityAnalysis = null;
        _contactFindings = [];
        SetPhishingStatus(PhishingAssessment.NotChecked, "Lokale Prüfung läuft …");
        _selectedMessage = item;
        UpdateMailboxSelection();
        ReaderSubject.Text = item.Subject;
        ReaderFrom.Text = $"Von: {item.Sender}" + (string.IsNullOrWhiteSpace(item.SenderAddress) ? "" : $"  <{item.SenderAddress}>");
        ReaderRecipients.Text = "An: " + item.Recipients;
        var account = SourceAccount(item);
        ReaderDate.Text = item.DateLabel + $"  ·  {item.SizeLabel}" +
            (InSmartFolder ? $"  ·  {account?.DisplayName ?? item.AccountName} / {item.FolderPath}" : "");
        var attachmentNames = item.AttachmentNames;
        if (_readingOffline) ReaderDate.Text += "  ·  " + item.OfflineLabel;
        AttachmentSummary.Text = attachmentNames.Length == 1
            ? $"Anhang: {attachmentNames[0]}"
            : $"Anhänge ({attachmentNames.Length}): {attachmentNames.FirstOrDefault()}";
        AttachmentSummary.ToolTip = item.HasAttachments
            ? string.Join(Environment.NewLine, attachmentNames.Take(8))
              + (attachmentNames.Length > 8 ? "\nWeitere Dateien im Anhang-Wächter anzeigen." : "")
            : null;
        AttachmentPanel.Visibility = item.HasAttachments ? Visibility.Visible : Visibility.Collapsed;
        _technicalAnalysis = "Die technischen Einzelheiten werden geladen …";
        ReaderBody.Text = "Sicherer Inhalt wird geladen …";
        AnalysisText.Text = "Die Nachricht wird lokal geprüft.";
        if (account is null)
        {
            ReaderBody.Text = "Die Nachricht gehört nicht mehr zum aktiven Konto oder Ordner. Bitte die Nachrichtenübersicht neu laden.";
            SetPhishingStatus(new PhishingAssessment(PhishingStatus.Incomplete, [], ["Die Nachricht passt nicht mehr zum gewählten Konto oder Ordner."]));
            return;
        }
        using var load = new CancellationTokenSource();
        _readerLoad = load;
        try
        {
            SafeMessageContent safeContent;
            MessageSafetyReport? cachedReport = null;
            var local = _readingOffline || OfflineNetwork.IsOffline;
            try
            {
                if (unlock is not null) safeContent = await unlock(load.Token);
                else if (local) (safeContent, cachedReport) = await ReadOfflineAsync(item, load.Token);
                else safeContent = await _mailboxReader.LoadSafePlainTextAsync(account, item.FolderPath, item.Uid, load.Token, item.UidValidity);
            }
            catch (InvalidDataException error) when (unlock is not null && !load.IsCancellationRequested)
            {
                safeContent = new SafeMessageContent(error.Message, false)
                { OpenPgp = new(true, false, OpenPgpSignatureStatus.Unsupported), OpenPgpAttachments = [] };
            }
            catch (Exception) when (!load.IsCancellationRequested)
            {
                _diagnostics.Warning("Nachrichteninhalt", "Der Nurtext konnte nicht geladen werden.");
                safeContent = new SafeMessageContent(local ? "Der Nachrichteninhalt ist offline nicht verfügbar oder konnte nicht gelesen werden." :
                    "Der sichere Nurtext konnte nicht geladen werden. Prüfe die Verbindung und rufe die Nachricht erneut ab.", false)
                { OpenPgp = unlock is null ? null : new(true, false, OpenPgpSignatureStatus.Unsupported), OpenPgpAttachments = unlock is null ? null : [] };
            }
            load.Token.ThrowIfCancellationRequested();
            _loadedBody = safeContent.Text;
            SetOpenPgpReader(safeContent.OpenPgp, safeContent.OpenPgpAttachments);
            var actualAttachments = safeContent.OpenPgpAttachments ?? item.Attachments;
            if (safeContent.OpenPgpAttachments is not null)
            {
                attachmentNames = actualAttachments.Select(entry => AttachmentSafetyAnalyzer.SanitizeFileName(entry.OriginalFileName)).ToArray();
                AttachmentSummary.Text = $"Anhänge ({attachmentNames.Length}) · {attachmentNames.FirstOrDefault()}";
                AttachmentSummary.ToolTip = string.Join("\n", attachmentNames.Take(8));
                AttachmentPanel.Visibility = attachmentNames.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateMailboxSelection();
            }
            ReaderBody.Text = _loadedBody;
            ReaderBody.ScrollToHome();
            MessageSafetyReport? report = cachedReport;
            try { if (!local) report = await _mailboxReader.AnalyzeHeadersAsync(account, item.FolderPath, item.Uid, load.Token, item.UidValidity); }
            catch (Exception) when (!load.IsCancellationRequested)
            {
                _diagnostics.Warning("Phishing-Schutz", "Der Nachrichtenkopf konnte nicht geladen werden.");
            }
            var safety = await Task.Run(() => LocalMessageSecurityAnalyzer.Analyze(report,
                safeContent.WasLoaded ? safeContent.Text : "", attachmentNames, safeContent.HtmlConvertedToText,
                safeContent.PreservedLinks, safeContent.WasLoaded && !safeContent.Limited, item.Subject, actualAttachments, load.Token), load.Token);
            load.Token.ThrowIfCancellationRequested();
            _latestMessageSecurityAnalysis = safety;
            AnalysisText.Text = $"Absender: {safety.ActualFromAddress} · Antwortadresse: {safety.ReplyToAddress}" +
                (safety.ReplyToDiffers ? " · Achtung: Antwortadresse abweichend." : "") +
                $" · {safety.VisibleUrls.Length} sichtbare Internetadresse(n) · {safety.AttachmentCount} Anhang/Anhänge. Links bleiben inaktiv; Dateien werden nicht geladen.";
            var preserved = safety.OriginalHtmlLinks.Length == 0 ? "Keine HTML-Linkziele extrahiert." : $"{safety.OriginalHtmlLinks.Length} ursprüngliche HTML-Linkziel(e) erhalten; vollständige Ziele im Link-Wächter anzeigen.";
            _technicalAnalysis = $"Nachrichtenkennung: {item.Uid}\nSPF: {safety.SpfClaim}\nDKIM: {safety.DkimClaim}\nDMARC: {safety.DmarcClaim}\nQuelle: {safety.AuthenticationHeaderSource}\nLokale Linkhinweise: {(safety.SuspiciousUrlNotes.Length == 0 ? "Keine lokalen Auffälligkeitsmuster erkannt (kein Sicherheitsnachweis)." : string.Join("\n", safety.SuspiciousUrlNotes.Take(20)))}\nUrsprüngliche HTML-Linkziele: {preserved}";
            var contacts = await AnalyzeMessageContactsAsync(item, safety, report is not null);
            load.Token.ThrowIfCancellationRequested();
            _contactFindings = contacts;
            var contactWarnings = contacts.Where(finding => finding.AttentionRequired).ToArray();
            if (contacts.Length > 0) AnalysisText.Text += "\nKontakt-Wächter · " + (contactWarnings.FirstOrDefault() ?? contacts[0]).Label;
            SetPhishingStatus(contactWarnings.Length == 0 ? safety.Phishing : safety.Phishing with
            {
                Status = safety.Phishing.Status is PhishingStatus.Severe or PhishingStatus.Multiple ? safety.Phishing.Status : PhishingStatus.Attention,
                Findings = [.. safety.Phishing.Findings, .. contactWarnings.Select(finding =>
                    new PhishingFinding("Kontakt-Wächter · " + finding.Label, finding.Detail, finding.Advice, ContactWatcher.Limits))]
            });
            if (_ruleEvidence.Count >= 90) _ruleEvidence.Remove(_ruleEvidence.Keys.First());
            _ruleEvidence[item.Identity] = (safeContent.OpenPgp?.Decrypted == true ? safeContent with
                { Text = "", WasLoaded = false, PreservedLinks = null, OpenPgpAttachments = null } : safeContent, _phishingAssessment.Status);
            if (!local && safeContent.WasLoaded && _mailPreferences.MarkReadAfterDisplay && !item.IsRead && _mailboxWork is null &&
                (InSmartFolder ? SmartActionRestrictionForRows(MailboxAction.Read, null, [item]) : ServerActionRestriction(MailboxAction.Read)) is null)
                await SetMessageReadStatusAsync(item, true, showStatus: false);
        }
        catch (Exception) when (load.IsCancellationRequested) { }
        catch (Exception)
        {
            _diagnostics.Warning("Phishing-Schutz", "Die lokale Prüfung konnte nicht abgeschlossen werden.");
            _technicalAnalysis = "Die technischen Einzelheiten konnten nicht geladen werden.";
            SetPhishingStatus(new PhishingAssessment(PhishingStatus.Incomplete, [], ["Die lokale Prüfung konnte nicht abgeschlossen werden."]));
        }
        finally { if (ReferenceEquals(_readerLoad, load)) _readerLoad = null; }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyListFilter();
    }
    private void AllFilter_Click(object sender, RoutedEventArgs e) { _messageFilter = MessageFilter.All; ApplyListFilter(); }
    private void UnreadFilter_Click(object sender, RoutedEventArgs e) { _messageFilter = MessageFilter.Unread; ApplyListFilter(); }
    private void ImportantFilter_Click(object sender, RoutedEventArgs e) { _messageFilter = MessageFilter.Important; ApplyListFilter(); }
    private void AttachmentFilter_Click(object sender, RoutedEventArgs e) { _messageFilter = MessageFilter.WithAttachment; ApplyListFilter(); }
    private void ApplyListFilter()
    {
        var query = SearchBox?.Text?.Trim() ?? "";
        var matches = _messages.Where(m =>
                     IsSelectableMessage(m) &&
                     (_messageFilter != MessageFilter.Unread || !m.IsRead) &&
                     (_messageFilter != MessageFilter.Important || m.IsFlagged) &&
                     (_messageFilter != MessageFilter.WithAttachment || m.HasAttachments) &&
                     (query.Length == 0 || m.Sender.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.SenderAddress.Contains(query, StringComparison.OrdinalIgnoreCase) || m.Recipients.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        m.Subject.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        _batchSelection.Reconcile(ActiveMailbox, matches.Select(item => item.Identity), HasListFilter);
        var currentReader = _selectedMessage?.Identity;
        if (InSmartFolder) _visibleMessages.ReplaceWith(matches);
        else if (matches.Length >= _visibleMessages.Count && _visibleMessages.SequenceEqual(matches.Take(_visibleMessages.Count)))
        {
            foreach (var item in matches.Skip(_visibleMessages.Count)) _visibleMessages.Add(item);
        }
        else
        {
            _visibleMessages.Clear();
            foreach (var item in matches) _visibleMessages.Add(item);
        }
        if (currentReader.HasValue && matches.FirstOrDefault(item => item.Identity == currentReader.Value) is { } retained)
        {
            _selectedMessage = retained;
            MessageList.SelectedItem = retained;
        }
        else if (currentReader.HasValue) ResetReader();
        else UpdateReaderIdle();
        if (CountLabel is not null) CountLabel.Text = $"{_visibleMessages.Count} Nachrichten";
        UpdateMailboxSelection();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (InSmartFolder) { await RefreshSmartAsync(); return; }
        if (_selectedAccount is null) { ShowNoAccountState(); return; }
        if (_refreshInProgress || _navigationLoad is not null || _smartLoad is not null) return;
        using var request = new CancellationTokenSource();
        BeginFetch(request);
        try { await LoadMessagesAsync(token: request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { SetStatus("Abruf abgebrochen. Bereits geladene Nachrichten bleiben erhalten.", false); }
        catch (Exception ex) { _diagnostics.Error("Nachrichtenabruf", ex); SetStatus("Abruf fehlgeschlagen: " + UserMessageFormatter.ToGerman(ex), false); }
        finally { EndFetch(); }
    }

    private async Task SetMessageReadStatusAsync(MailSummary item, bool isRead, bool showStatus = true)
    {
        var account = _accounts.FirstOrDefault(candidate => candidate.Id == item.AccountId);
        if (account is null) return;
        try
        {
            var snapshot = MailboxSnapshot.FromSelection(account.Id, item.FolderPath, [item]);
            var result = await _mailboxActions.ExecuteMailboxBatchAsync(account, snapshot, isRead ? MailboxAction.Read : MailboxAction.Unread);
            if (!result.Complete) throw new InvalidOperationException("Der Gelesen-Status wurde nicht eindeutig bestätigt.");
            var unreadBefore = _accountNavigationItems.FirstOrDefault(navigation => navigation.Account.Id == account.Id)?.Folders
                .FirstOrDefault(folder => folder.Path.Equals(item.FolderPath, StringComparison.OrdinalIgnoreCase))?.UnreadCount;
            item.IsRead = isRead;
            if (_messages.FirstOrDefault(message => message.Identity == item.Identity) is { } current) current.IsRead = isRead;
            try
            {
                UpdateFolderUnreadCount(account.Id, item.FolderPath, await _mailboxActions.GetUnreadCountAsync(account, item.FolderPath));
            }
            catch
            {
                if (unreadBefore is int knownCount)
                    UpdateFolderUnreadCount(account.Id, item.FolderPath, Math.Max(0, knownCount + (isRead ? -1 : 1)));
            }
            if (InSmartFolder) ApplySmartRows();
            else if (_messageFilter == MessageFilter.Unread && _visibleMessages.Contains(item)) ApplyListFilter();
            if (showStatus) SetStatus("Gelesen-Status mit dem Mailserver abgeglichen und bestätigt.", true);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Lesestatus ändern", ex);
            if (showStatus) SetStatus("Der Gelesen-Status konnte nicht eindeutig bestätigt werden. Bitte erneut abrufen.\n\n" + UserMessageFormatter.ToGerman(ex), false);
            else SetStatus("Der Inhalt wurde angezeigt, aber der automatische Gelesen-Status konnte nicht bestätigt werden.\n\n" + UserMessageFormatter.ToGerman(ex), false);
        }
    }

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        if (SingleActionMessage() is { } item)
            await RunSelectedMailboxBatchAsync(item.IsRead ? "Als ungelesen markieren" : "Als gelesen markieren",
                item.IsRead ? MailboxAction.Unread : MailboxAction.Read);
        else SelectionMenu_Click(sender, e);
    }

    private async void Flag_Click(object sender, RoutedEventArgs e)
    {
        if (SingleActionMessage() is { } item)
            await RunSelectedMailboxBatchAsync(item.IsFlagged ? "Kennzeichnung entfernen" : "Kennzeichnen",
                item.IsFlagged ? MailboxAction.Unflag : MailboxAction.Flag);
        else SelectionMenu_Click(sender, e);
    }

    private async void Archive_Click(object sender, RoutedEventArgs e) =>
        await RunSelectedMailboxBatchAsync("Archivieren", MailboxAction.Move, new(null, MailboxRole.Archive));
    private async void Trash_Click(object sender, RoutedEventArgs e) =>
        await RunSelectedMailboxBatchAsync("In den Papierkorb verschieben", MailboxAction.Move, new(null, MailboxRole.Trash));

    private void Compose_Click(object sender, RoutedEventArgs e) => OpenCompose();
    private void Reply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedMessage(out var item)) return;
        var recipient = item.SenderAddress;
        var subject = item.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? item.Subject : "Re: " + item.Subject;
        var quoted = string.Join("\n", _loadedBody.Replace("\r", "").Split('\n').Select(line => "> " + line));
        OpenCompose(recipient, subject, "\n\n--- Ursprüngliche Nachricht (sicherer Nurtext) ---\n" + quoted, item.AccountId, CompositionKind.Reply);
    }

    private void ReplyAll_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedMessage(out var item)) return;
        var own = _accounts.Select(account => account.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recipients = item.Recipients.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Prepend(item.SenderAddress)
            .Select(AddressBookRules.CanonicalEmail).OfType<string>().Where(address => !own.Contains(address))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var subject = item.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? item.Subject : "Re: " + item.Subject;
        var quoted = string.Join("\n", _loadedBody.Replace("\r", "").Split('\n').Select(line => "> " + line));
        OpenCompose(string.Join("; ", recipients), subject, "\n\n--- Ursprüngliche Nachricht (sicherer Nurtext) ---\n" + quoted, item.AccountId, CompositionKind.Reply);
    }
    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetSelectedMessage(out var item)) return;
        var subject = item.Subject.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? item.Subject : "Fwd: " + item.Subject;
        var forwarded = $"\n\n--- Weitergeleitete Nachricht (Nurtext) ---\nVon: {item.Sender}\nBetreff: {item.Subject}\n\n{_loadedBody}";
        OpenCompose("", subject, forwarded, item.AccountId, CompositionKind.Forward);
    }

    private void OpenCompose(string? recipient = null, string? subject = null, string? body = null, string? originalAccountId = null,
        CompositionKind kind = CompositionKind.New)
    {
        var isNew = recipient is null && subject is null && body is null;
        var preferred = isNew ? AccountManagement.DefaultSender(_accounts) : null;
        var accountId = originalAccountId ?? (preferred ?? _selectedAccount)?.Id ?? "";
        var draft = new OutgoingDraft
        {
            AccountId = accountId, ExpectedAccountId = accountId, Kind = kind,
            To = recipient ?? "", Subject = subject ?? "", Body = body ?? "",
            OpenPgp = !isNew && _readerOpenPgp is { Decrypted: true } ? OpenPgpMode.Encrypt : OpenPgpMode.None
        };
        new ComposeWindow(_accounts.Where(account => !account.Paused).ToArray(), draft, _outgoingDraftStore, _mail) { Owner = this, Icon = Icon }.ShowDialog();
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_accountsDialogOpen) return;
        _accountsDialogOpen = true;
        try { await ExecuteAccountCommandAsync(this, AccountCommand.Add, null); }
        catch (Exception error)
        {
            _diagnostics.Error("Kontenverwaltung", error);
            MessageBox.Show(this, UserMessageFormatter.ToGerman(error), "Konto konnte nicht gespeichert werden", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _accountsDialogOpen = false; }
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var settings = new SettingsWindow(_mailPreferences, OpenPrivacyCenter, OpenAppearance,
            owner => new SignatureManagerWindow(_outgoingDraftStore, _accounts, _selectedAccount?.Id) { Owner = owner, Icon = Icon }.ShowDialog(),
            owner => OpenRulesAsync(owner)) { Owner = this };
        if (settings.ShowDialog() != true) return;

        _mailPreferences = _mailPreferences with
        {
            AutoRefreshMinutes = settings.AutoRefreshMinutes,
            MarkReadAfterDisplay = settings.MarkReadAfterDisplay
        };
        ConfigureAutoRefresh(_mailPreferences.AutoRefreshMinutes);
        try { await _mailPreferencesStore.SaveAsync(_mailPreferences); }
        catch (Exception ex) { _diagnostics.Warning("Einstellungen speichern", UserMessageFormatter.ToGerman(ex)); }

        if (settings.OpenAccountManagementRequested)
            await ManageAccountSettingsAsync();
    }

    private void View_Click(object sender, RoutedEventArgs e)
    {
        if (ViewButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = ViewButton;
        menu.IsOpen = true;
    }

    private void ReaderPosition_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string position }) return;
        _uiLayoutSettings = _uiLayoutSettings with { ReaderPosition = position };
        ApplyLayoutSettings();
        UpdateViewMenuChecks();
        ScheduleUiLayoutSave();
    }

    private void ViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string mode }) return;
        _uiLayoutSettings = _uiLayoutSettings with { ViewMode = mode };
        ApplyViewMode();
        UpdateViewMenuChecks();
        ScheduleUiLayoutSave();
    }

    private void UpdateViewMenuChecks()
    {
        if (ViewButton.ContextMenu is not { } menu) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsChecked = item.Tag?.ToString() switch
            {
                "Right" or "Bottom" or "Hidden" => item.Tag.ToString() == _uiLayoutSettings.ReaderPosition,
                "Normal" or "Compact" or "Table" => item.Tag.ToString() == _uiLayoutSettings.ViewMode,
                _ => false
            };
        }
    }

    private void ApplySavedWindowSizeAndPosition()
    {
        var (workWidth, workHeight) = AppearanceTheme.AvailableSize(this);
        MinWidth = Math.Min(1200, workWidth);
        MinHeight = Math.Min(700, workHeight);
        Width = Math.Clamp(_uiLayoutSettings.WindowWidth, MinWidth, Math.Max(MinWidth, workWidth));
        Height = Math.Clamp(_uiLayoutSettings.WindowHeight, MinHeight, Math.Max(MinHeight, workHeight));
        if (_uiLayoutSettings.WindowLeft is not double savedLeft || _uiLayoutSettings.WindowTop is not double savedTop
            || !double.IsFinite(savedLeft) || !double.IsFinite(savedTop)) return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        var minLeft = SystemParameters.VirtualScreenLeft;
        var minTop = SystemParameters.VirtualScreenTop;
        var maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - Width);
        var maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - Height);
        Left = Math.Clamp(savedLeft, minLeft, maxLeft);
        Top = Math.Clamp(savedTop, minTop, maxTop);
    }

    private void ApplyLayoutSettings()
    {
        NavigationColumn.Width = new GridLength(Math.Clamp(_uiLayoutSettings.NavigationWidth, NavigationColumn.MinWidth, NavigationColumn.MaxWidth));
        ContentLayoutGrid.ColumnDefinitions.Clear();
        ContentLayoutGrid.RowDefinitions.Clear();
        ReaderPanel.Visibility = _uiLayoutSettings.ReaderPosition == "Hidden" ? Visibility.Collapsed : Visibility.Visible;
        var readerBelow = _uiLayoutSettings.ReaderPosition == "Bottom";
        Grid.SetRow(ReaderSafety, readerBelow ? 0 : 1);
        Grid.SetColumn(ReaderSafety, readerBelow ? 1 : 0);
        ReaderSafety.MaxWidth = readerBelow ? 320 : double.PositiveInfinity;
        ReaderSafety.Margin = readerBelow ? new Thickness(10, 0, 0, 0) : new Thickness(0);
        DockPanel.SetDock(ProtectionActions, readerBelow ? Dock.Right : Dock.Bottom);

        if (_uiLayoutSettings.ReaderPosition == "Right")
        {
            ContentLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_uiLayoutSettings.RightListRatio, GridUnitType.Star), MinWidth = 275 });
            ContentLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            ContentLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_uiLayoutSettings.RightReaderRatio, GridUnitType.Star), MinWidth = 220 });
            ContentLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(MessagePanel, 0); Grid.SetColumn(MessagePanel, 0);
            Grid.SetRow(ReaderPanel, 0); Grid.SetColumn(ReaderPanel, 2);
            Grid.SetRow(ContentSplitter, 0); Grid.SetColumn(ContentSplitter, 1);
            Grid.SetColumnSpan(ContentSplitter, 1); ContentSplitter.Width = 6; ContentSplitter.Height = double.NaN;
            ContentSplitter.ResizeDirection = GridResizeDirection.Columns; ContentSplitter.Cursor = System.Windows.Input.Cursors.SizeWE;
            ContentSplitter.ToolTip = "Breite der Nachrichtenliste und des Lesebereichs ändern.";
            ContentSplitter.Visibility = Visibility.Visible;
        }
        else if (_uiLayoutSettings.ReaderPosition == "Bottom")
        {
            ContentLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ContentLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_uiLayoutSettings.BottomListRatio, GridUnitType.Star), MinHeight = 140 });
            ContentLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
            ContentLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_uiLayoutSettings.BottomReaderRatio, GridUnitType.Star), MinHeight = 228 });
            Grid.SetRow(MessagePanel, 0); Grid.SetColumn(MessagePanel, 0);
            Grid.SetRow(ReaderPanel, 2); Grid.SetColumn(ReaderPanel, 0);
            Grid.SetRow(ContentSplitter, 1); Grid.SetColumn(ContentSplitter, 0);
            Grid.SetColumnSpan(ContentSplitter, 1); ContentSplitter.Width = double.NaN; ContentSplitter.Height = 6;
            ContentSplitter.ResizeDirection = GridResizeDirection.Rows; ContentSplitter.Cursor = System.Windows.Input.Cursors.SizeNS;
            ContentSplitter.ToolTip = "Höhe der Nachrichtenliste und des Lesebereichs ändern.";
            ContentSplitter.Visibility = Visibility.Visible;
        }
        else
        {
            ContentLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ContentLayoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(MessagePanel, 0); Grid.SetColumn(MessagePanel, 0);
            Grid.SetRow(ReaderPanel, 0); Grid.SetColumn(ReaderPanel, 0);
            Grid.SetRow(ContentSplitter, 0); Grid.SetColumn(ContentSplitter, 0);
            ContentSplitter.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyViewMode() => ApplyListDensity(_uiLayoutSettings.Appearance);

    private void PaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e) => ScheduleUiLayoutSave();
    private void NavigationPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) ScheduleUiLayoutSave();
    }
    private void MessageList_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e) => ScheduleUiLayoutSave();
    private void MessageList_ColumnReordered(object sender, DataGridColumnEventArgs e) => ScheduleUiLayoutSave();
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => ScheduleUiLayoutSave();
    private void Window_LocationChanged(object? sender, EventArgs e) => ScheduleUiLayoutSave();

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_mailboxWork is not null)
        {
            e.Cancel = true;
            CancelMailboxAction_Click(this, new RoutedEventArgs());
            return;
        }
        _navigationLoad?.Cancel();
        _refreshCancellation?.Cancel();
        _smartLoad?.Cancel();
        _readerLoad?.Cancel();
        if (_profileRestoreQueued || IsProgramLocked || _allowWindowClose || !_uiSettingsLoaded) return;
        e.Cancel = true;
        if (_savingOnClose) return;
        _savingOnClose = true;
        _saveUiSettingsTimer.Stop();
        try { await SaveUiLayoutSettingsAsync(); }
        finally
        {
            _allowWindowClose = true;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ScheduleUiLayoutSave()
    {
        if (!_uiSettingsLoaded) return;
        _saveUiSettingsTimer.Stop();
        _saveUiSettingsTimer.Start();
    }

    private async Task SaveUiLayoutSettingsAsync()
    {
        if (!_uiSettingsLoaded || _appearancePreview) return;
        var updated = _uiLayoutSettings with
        {
            NavigationWidth = Math.Clamp(NavigationColumn.ActualWidth, NavigationColumn.MinWidth, NavigationColumn.MaxWidth),
            WindowWidth = WindowState == WindowState.Normal ? ActualWidth : _uiLayoutSettings.WindowWidth,
            WindowHeight = WindowState == WindowState.Normal ? ActualHeight : _uiLayoutSettings.WindowHeight,
            WindowLeft = WindowState == WindowState.Normal ? Left : _uiLayoutSettings.WindowLeft,
            WindowTop = WindowState == WindowState.Normal ? Top : _uiLayoutSettings.WindowTop,
            TableColumns = CaptureColumnLayout(),
            ProtectionFileExpanded = ProtectionFileExpander.IsExpanded
        };

        if (_uiLayoutSettings.ReaderPosition == "Right" && ContentLayoutGrid.ColumnDefinitions.Count == 3)
        {
            updated = updated with
            {
                RightListRatio = Math.Max(ContentLayoutGrid.ColumnDefinitions[0].ActualWidth, 1),
                RightReaderRatio = Math.Max(ContentLayoutGrid.ColumnDefinitions[2].ActualWidth, 1)
            };
        }
        else if (_uiLayoutSettings.ReaderPosition == "Bottom" && ContentLayoutGrid.RowDefinitions.Count == 3)
        {
            updated = updated with
            {
                BottomListRatio = Math.Max(ContentLayoutGrid.RowDefinitions[0].ActualHeight, 1),
                BottomReaderRatio = Math.Max(ContentLayoutGrid.RowDefinitions[2].ActualHeight, 1)
            };
        }

        _uiLayoutSettings = updated.Normalize();
        try { await _uiLayoutSettingsStore.SaveAsync(_uiLayoutSettings); }
        catch (Exception ex) { _diagnostics.Warning("Ansichtseinstellungen speichern", UserMessageFormatter.ToGerman(ex)); }
    }

    private async void SecurityCenter_Click(object sender, RoutedEventArgs e)
    {
        string feed = "";
        try { feed = await _updateService.LoadFeedUrlAsync(); }
        catch (Exception exception) { _diagnostics.Warning("Sicherheitszentrum/Updateadresse", UserMessageFormatter.ToGerman(exception)); }
        var keyPresent = File.Exists(Path.Combine(AppContext.BaseDirectory, "UpdatePublicKey.pem"));
        SecurityCenterWindow? center = null;
        var diagnosticAccount = ActionReader is { } current ? SourceAccount(current) : _selectedAccount;
        center = new SecurityCenterWindow(diagnosticAccount, _latestMessageSecurityAnalysis, _phishingAssessment, feed, keyPresent, _mail, _diagnostics,
            () => UpdateCenter_Click(this, new RoutedEventArgs()), () => OpenLinkWatcher(center), () => OpenAttachmentWatcher(center),
            () => OpenPhishingProtection(center), OpenPrivacyCenter, diagnosticAccount is { } connected ? LastFetchLabel(connected) : "Noch nicht bestätigt", OpenContactWatcher) { Owner = this };
        center.ShowDialog();
    }

    private void OpenPrivacyCenter(Window owner)
    {
        var privacy = new PrivacyCenterWindow(PrivacyInventory.ProfileDirectory, _accounts.Count, _mailPreferences, _userVerification, SaveIdleLockAsync)
        {
            Owner = owner,
            Icon = Icon
        };
        privacy.ShowDialog();
        if (privacy.RestoreQueued)
        {
            _profileRestoreQueued = true;
            _autoRefreshTimer.Stop();
            _saveUiSettingsTimer.Stop();
            Application.Current.Shutdown();
        }
    }

    private void ToolbarPrivacy_Click(object sender, RoutedEventArgs e) => OpenPrivacyCenter(this);

    private void LinkWatcher_Click(object sender, RoutedEventArgs e) => OpenLinkWatcher();

    private void OpenLinkWatcher(Window? owner = null)
    {
        var watcher = new LinkWatcherWindow(_latestMessageSecurityAnalysis) { Owner = owner ?? this };
        watcher.ShowDialog();
    }

    private void AttachmentWatcher_Click(object sender, RoutedEventArgs e) => OpenAttachmentWatcher();

    private void OpenAttachmentWatcher(Window? owner = null)
    {
        if (!HasReaderAttachments || ActionReader is not { } message || SourceAccount(message) is not { } account)
        {
            MessageBox.Show(owner ?? this, "Wähle zuerst eine Nachricht mit mindestens einem Anhang aus.", "SaarOSS Anhang-Wächter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var watcher = new AttachmentWatcherWindow(account, message, _mail, _readerOpenPgpAttachments,
            _readerOpenPgp is { Encrypted: true }, _readingOffline || OfflineNetwork.IsOffline,
            (_readingOffline || OfflineNetwork.IsOffline) && _readerOpenPgp is null ? OfflineDesktop.Store.Header(message.Identity)?.AvailableAttachments : null)
        { Owner = owner ?? this };
        watcher.ShowDialog();
    }

    private void ProtectionFileExpander_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiSettingsLoaded) return;
        _uiLayoutSettings = _uiLayoutSettings with { ProtectionFileExpanded = ProtectionFileExpander.IsExpanded };
        ScheduleUiLayoutSave();
    }

    private void PhishingProtection_Click(object sender, RoutedEventArgs e) => OpenPhishingProtection();

    private void OpenPhishingProtection(Window? owner = null)
    {
        new PhishingProtectionWindow(_phishingAssessment, AnalysisText.Text + "\n\n" + _technicalAnalysis, OpenLinkWatcher, OpenAttachmentWatcher, OpenContactWatcher)
        {
            Owner = owner ?? this,
            Icon = Icon
        }.ShowDialog();
    }

    private void SetPhishingStatus(PhishingAssessment assessment, string? hint = null)
    {
        _phishingAssessment = assessment;
        var foreground = PhishingProtectionWindow.ForegroundFor(assessment);
        SafetyHeadline.Text = $"{assessment.Symbol}  {assessment.Label}";
        SafetyHeadline.Foreground = foreground;
        SafetyDetails.Text = hint ?? (assessment.Status == PhishingStatus.NotChecked
            ? "Nurtextanzeige · keine externen Inhalte" : "Lokale Hinweise und Empfehlungen öffnen");
        SafetyDetails.Foreground = foreground;
        ReaderSafety.Background = PhishingProtectionWindow.BackgroundFor(assessment);
        AnalysisStatus.Text = assessment.Limitations.Length == 0 ? "" : "Prüfgrenzen";
        ProtectionCompactSummary.Text = SafetyHeadline.Text;
        if (_readerOpenPgp is { } pgp) ProtectionCompactSummary.Text += " · " + OpenPgpStatusText(pgp);
        ProtectionCompactSummary.Foreground = foreground;
    }

    private bool TryGetSelectedMessage(out MailSummary item)
    {
        if (ActionReader is { } selected)
        {
            item = selected;
            return true;
        }
        item = null!;
        MessageBox.Show("Bitte zuerst eine Nachricht auswählen.", "Keine Nachricht ausgewählt", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    private void ResetReader()
    {
        _readerLoad?.Cancel();
        _selectedMessage = null; _loadedBody = "";
        if (ReaderSubject is null) return;
        SetOpenPgpReader(null, null);
        ReaderFrom.Text = ""; ReaderRecipients.Text = ""; ReaderDate.Text = "";
        UpdateReaderIdle();
        AttachmentSummary.Text = ""; AttachmentSummary.ToolTip = null; AttachmentPanel.Visibility = Visibility.Collapsed;
        _latestMessageSecurityAnalysis = null;
        AnalysisText.Text = "Absender, Antwortadresse und Angaben zur Absenderauthentifizierung vorsichtig einordnen. Technische Hinweise beweisen nicht, von wem eine Nachricht stammt.";
        _technicalAnalysis = NoTechnicalAnalysis;
        SetPhishingStatus(PhishingAssessment.NotChecked);
        UpdateMailboxSelection();
    }

    private void UpdateCenter_Click(object sender, RoutedEventArgs e)
    {
        var center = new UpdateCenterWindow(_updateService, _diagnostics) { Owner = this };
        center.ShowDialog();
        if (center.InstallStarted) Close();
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var productVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3)
            ?? "unbekannt";
        MessageBox.Show(
            $"SaarOSS Mail {productVersion}\n\n" +
            "Projektinitiator und Projektleitung: Michael Nicola\n" +
            "KI-Programmierassistenz: ChatGPT (OpenAI)\n" +
            "Projektseite: https://saaross.de\n\n" +
            "Freie Software unter GNU GPL Version 3.0 (GPL-3.0-only).\n" +
            "Der vollständige Lizenztext liegt in der Datei LICENSE.\n\n" +
            "Dies ist eine Entwicklungsfassung. Nicht alle in der Projektdokumentation geplanten Funktionen sind bereits umgesetzt oder abschließend getestet.",
            "Über SaarOSS Mail", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Website_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            if (e.Uri.Scheme is not ("https" or "http"))
                throw new InvalidOperationException("Aus Sicherheitsgründen werden nur HTTP- und HTTPS-Links geöffnet.");
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Website-Link öffnen", ex);
            MessageBox.Show("Der Link konnte nicht geöffnet werden.\n\n" + UserMessageFormatter.ToGerman(ex), "Link öffnen", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        e.Handled = true;
    }

    private void SetStatus(string text, bool ok)
    {
        InfoBanner.Text = text;
        UpdateConnectionCaption();
    }
}
