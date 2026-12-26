// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private DesktopAccountStore _mailStore = null!;
    private ICredentialStore _credentials = null!;
    private AccountChanges _accountChanges = null!;
    private IReadOnlyMailTransport _transport = null!;
    private readonly SessionTlsApprovals _certificateApprovals;
    private DesktopMailPreferences _mailPreferences = new();
    private AccountConfig[] _liveAccounts = [];
    private readonly Dictionary<string, MailboxFolder[]> _liveFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<OfflineFolderScope, int?> _unread = [];
    private readonly Dictionary<OfflineFolderScope, LiveFolderPage> _livePages = [];
    private readonly Dictionary<string, string> _liveErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastFetched = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastAttempt = new(StringComparer.Ordinal);
    private readonly HashSet<OfflineFolderScope> _liveFavorites = [];
    private readonly HashSet<string> _expandedLive = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _automaticFetch = new() { Interval = TimeSpan.FromSeconds(20) };
    private CancellationTokenSource _network = new();
    private CancellationTokenSource? _refresh;
    private TaskCompletionSource? _refreshFinished;
    private long _navigationRevision;
    private CancellationTokenSource? _liveReader;
    private Task _readOnSwitch = Task.CompletedTask;
    private OfflineFolderScope? _liveFolder;
    private SmartFolder _liveSmart = SmartFolder.BuiltIn[0];
    private string? _selectedAccountId;
    private MessageIdentity? _displayedLiveIdentity;
    private bool _restoringLiveRows;
    private bool _profileLoaded;
    private bool _changingAccounts;
    private bool _hasProfileFailure;
    private bool _networkAvailable = true;
    private Button _accountButton = null!, _networkButton = null!, _fetch = null!, _fetchAll = null!, _cancelFetch = null!, _searchButton = null!;
    private Expander _favoritesSection = null!, _smartSection = null!, _accountsSection = null!;

    private sealed record LiveFolderPage(MailboxIdentity Identity, MailSummary[] Rows, uint? OlderThan, LiveMailboxSupport? Actions,
        bool FromCache = false, OfflinePageCursor? CachedAfter = null, int? KnownUnread = null);

    private void InitializeLive(DesktopProfile profile, IReadOnlyMailTransport? transport)
    {
        _mailStore = new(profile);
        _credentials = DesktopSecrets.Passwords(profile);
        _accountChanges = new(_credentials, DesktopSecrets.Tokens(profile), journal: _mailStore);
        _transport = transport ?? new ReadOnlyMailTransport(_credentials, _certificateApprovals);
        if (transport is null)
        {
            _networkAvailable = NetworkInterface.GetIsNetworkAvailable();
            NetworkAvailabilityChangedEventHandler handler = (_, e) => Dispatcher.UIThread.Post(() =>
            {
                if (_closing) return;
                _networkAvailable = e.IsAvailable;
                ApplyNetworkPolicy();
            });
            NetworkChange.NetworkAvailabilityChanged += handler;
            Closed += (_, _) => NetworkChange.NetworkAvailabilityChanged -= handler;
        }
        OfflineNetwork.SetOffline(true);
        _automaticFetch.Tick += async (_, _) =>
        {
            RefreshConnectionBar();
            if (!CanConnect || _refresh is not null || _mailboxMutation is not null || _changingAccounts || OwnedWindows.Any()) return;
            var now = DateTimeOffset.UtcNow;
            var due = _liveAccounts.Where(account => AccountManagement.Due(account, DefaultRefreshMinutes, _lastAttempt.GetValueOrDefault(account.Id), now)).ToArray();
            if (due.Length > 0) await FetchAccountsAsync(due, automatic: true);
        };
    }

    internal static bool StartupEligible(DesktopMailPreferences preferences, AccountConfig account, int interval) =>
        preferences.FetchAtStartup && !preferences.Offline && !account.Paused &&
        AccountManagement.RefreshPeriod(account, interval) > 0;

    private async Task LoadLiveProfileAsync()
    {
        bool recovered = false;
        try
        {
            var loaded = await Task.Run(() => (_mailStore.LoadPreferences(), _mailStore.LoadAccounts()));
            if (_closing) return;
            (_mailPreferences, _liveAccounts) = loaded;
            _liveFavorites.UnionWith((_mailPreferences.Favorites ?? []).Where(key => key.AccountId is not null && key.Path is { Length: > 0 and <= 1024 }).Take(400));
            _expandedLive.UnionWith((_mailPreferences.ExpandedAccounts ?? []).Where(id => id is not null).Take(AccountManagement.Limit));
            _restoringSections = true;
            _favoritesSection.IsExpanded = _mailPreferences.FavoritesExpanded;
            _smartSection.IsExpanded = _mailPreferences.SmartExpanded;
            _accountsSection.IsExpanded = _mailPreferences.AccountsExpanded;
            _restoringSections = false;
            _selectedAccountId = _liveAccounts.FirstOrDefault(account => !account.Paused)?.Id;
            if (_mailPreferences.ExpandedAccounts is null && _selectedAccountId is { } initialAccount)
                _expandedLive.Add(initialAccount);
            foreach (var account in _liveAccounts)
                if (_mailPreferences.LastSuccessfulFetches?.TryGetValue(account.Id, out var saved) == true)
                    _lastFetched[account.Id] = saved;
            _profileLoaded = true;
            _lastAttempt.Clear();
            foreach (var account in _liveAccounts) _lastAttempt[account.Id] = DateTimeOffset.UtcNow;
            recovered = await RecoverAccountChangeAsync();
            await LoadCachedProfileAsync();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            _hasProfileFailure = true;
            _activity.Text = "Die getrennten Avalonia-Kontoeinstellungen konnten nicht gelesen werden. Konten bleiben gesperrt. Offline-Sicherungen lassen sich weiterhin öffnen.";
        }
        if (_closing) return;
        ApplyNetworkPolicy();
        _automaticFetch.Start();
        RenderNavigation();
        ApplyLiveRows();
        if (recovered && OperatingSystem.IsWindows() && CanConnect && !OwnedWindows.Any() &&
            !_changingAccounts && _refresh is null && _mailboxMutation is null)
        {
            var initial = _liveAccounts.Where(a => StartupEligible(_mailPreferences, a, DefaultRefreshMinutes)).ToArray();
            if (initial.Length > 0) await FetchAccountsAsync(initial, automatic: true);
        }
    }

    private async Task<bool> RecoverAccountChangeAsync()
    {
        try
        {
            await Task.Run(() => _accountChanges.RecoverAsync(() => Task.FromResult<IReadOnlyList<AccountConfig>>(_mailStore.LoadAccounts())));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            _activity.Text = "Ein unterbrochener Zugangsdatenwechsel wartet auf Prüfung. Prüfe den geschützten Schlüsselspeicher und starte die Anwendung erneut.";
            return false;
        }
    }

    private void AddLiveTools()
    {
        _accountButton = Button("Konten …", "E-Mail-Konten hinzufügen, ändern, pausieren oder prüfen.", ManageAccountsAsync);
        _accountButton.Classes.Add("primary");
        _networkButton = Button("Online gehen", "Manuellen Offline-Modus umschalten.", ToggleNetworkAsync);
        _fetch = Button("Abrufen", "Die Ordner des ausgewählten Kontos und seinen Posteingang lesend abrufen.", () =>
            FetchAccountsAsync(_liveAccounts.Where(account => account.Id == _selectedAccountId && !account.Paused).ToArray()));
        _fetchAll = Button("Alle Konten abrufen", "Alle aktiven Posteingänge und ihre Navigation lesend aktualisieren.", () =>
            FetchAccountsAsync(_liveAccounts.Where(account => !account.Paused).ToArray()));
        _cancelFetch = Button("Abruf abbrechen", "Laufende Mailserverabfragen und den Nachrichtenabruf abbrechen.", () =>
        {
            _refresh?.Cancel();
            _liveReader?.Cancel();
            return Task.CompletedTask;
        });
    }

    private bool CanChangeNetworkMode => _profileLoaded && !_hasProfileFailure && _archive is null && !_changingArchive && !_closing && !IsProgramLocked;
    private bool CanConnect => CanChangeNetworkMode && !_mailPreferences.Offline && _networkAvailable;

    private Task ToggleNetworkAsync()
    {
        TrySetOffline(!_mailPreferences.Offline);
        return Task.CompletedTask;
    }

    private bool TrySetOffline(bool offline)
    {
        if (!CanChangeNetworkMode) return false;
        if (_mailPreferences.Offline == offline) return true;
        _mailPreferences = _mailPreferences with { Offline = offline };
        ApplyNetworkPolicy();
        if (!_mailPreferences.Offline)
            foreach (var account in _liveAccounts) _lastAttempt[account.Id] = DateTimeOffset.UtcNow;
        TrySaveMailPreferences();
        _activity.Text = offline ? "Manuell offline. Neue Mailserververbindungen bleiben gesperrt." :
            !_networkAvailable ? "Online-Modus gewählt. Der Mailserverzugriff wartet auf eine verfügbare Netzwerkverbindung." :
            "Online-Modus. Wähle ein Konto oder starte einen lesenden Abruf.";
        ApplyLiveRows();
        return true;
    }

    private void ApplyNetworkPolicy()
    {
        OfflineNetwork.SetOffline(!CanConnect);
        if (!CanConnect)
        {
            _network.Cancel();
            _refresh?.Cancel();
            _liveReader?.Cancel();
        }
        else if (_network.IsCancellationRequested)
        {
            _network.Dispose();
            _network = new();
        }
        _connection.Text = _archive is not null ? "Offline-Ansicht · Nurtext geschützt" :
            !_networkAvailable && !_mailPreferences.Offline ? "Keine Netzwerkverbindung · Mailserverzugriff pausiert" :
            CanConnect ? "Online-Modus · TLS erforderlich" : "Manuell offline · kein Mailserverzugriff";
        RefreshAvailability();
    }

    private void RefreshLiveButtons()
    {
        if (_accountButton is null || _searchButton is null) return;
        RefreshConnectionBar();
        RefreshComposeActions();
        _accountButton.IsEnabled = _profileLoaded && !_hasProfileFailure && _mailboxMutation is null;
        _networkButton.IsEnabled = CanChangeNetworkMode;
        var networkLabel = _mailPreferences.Offline ? "Online gehen" : "Offline gehen";
        _networkButton.Content = networkLabel;
        Configure(_networkButton, networkLabel, _archive is not null ? "Schließe zuerst das Offline-Archiv." :
            _mailPreferences.Offline ? "Verschlüsselte Serververbindungen nach deiner Auswahl erlauben." : "Laufende Mailvorgänge abbrechen und weitere Verbindungen sperren.");
        _fetch.IsEnabled = CanConnect && !_changingAccounts && _refresh is null && _mailboxMutation is null && _liveAccounts.Any(account => account.Id == _selectedAccountId && !account.Paused);
        _fetchAll.IsEnabled = CanConnect && !_changingAccounts && _refresh is null && _mailboxMutation is null && _liveAccounts.Any(account => !account.Paused);
        var fetchReason = !_networkAvailable && !_mailPreferences.Offline && _archive is null ?
            "Das System meldet keine Netzwerkverbindung. Der Abruf ist vorübergehend gesperrt." :
            !CanConnect ? "Wechsle für einen Abruf in den Online-Modus und schließe eine geöffnete Offline-Ansicht." :
            "Wähle ein aktives Konto aus und warte auf einen laufenden Abruf.";
        ToolTip.SetTip(_fetch, _fetch.IsEnabled ? "Das aktive Konto lesend abrufen." : fetchReason);
        ToolTip.SetTip(_fetchAll, _fetchAll.IsEnabled ? "Alle aktiven Konten lesend abrufen." : fetchReason);
        _cancelFetch.IsEnabled = _refresh is not null || _liveReader is not null;
        ToolTip.SetTip(_cancelFetch, _cancelFetch.IsEnabled ? "Den laufenden Abruf abbrechen." : "Derzeit läuft kein Abruf.");
        if (_archive is not null)
        {
            ToolTip.SetTip(_first, _first.IsEnabled ? "Zur ersten Seite der lokalen Suche zurückkehren." : "Keine frühere Seite verfügbar.");
            ToolTip.SetTip(_next, _next.IsEnabled ? "Weitere lokale Nachrichten anzeigen." : "Keine weitere Seite verfügbar.");
            _favorite.IsVisible = true;
            _favorite.Content = "Favorit umschalten";
            ToolTip.SetTip(_favorite, _favorite.IsEnabled ? "Den Favoriten in dieser Sitzung umschalten." : "Wähle zuerst einen einzelnen Ordner.");
            _searchButton.IsEnabled = _search.IsEnabled;
            return;
        }
        var pages = LiveScope().Select(item => _livePages.GetValueOrDefault(item)).OfType<LiveFolderPage>().ToArray();
        _searchButton.IsEnabled = _search.IsEnabled = _filter.IsEnabled = pages.Length > 0;
        _favorite.IsEnabled = _liveFolder is { } folder && (_liveFavorites.Count < 400 || _liveFavorites.Contains(folder));
        _favorite.IsVisible = _liveFolder is not null;
        _favorite.Content = _liveFolder is { } current && _liveFavorites.Contains(current)
            ? "Aus Favoriten entfernen" : "Zu Favoriten hinzufügen";
        _next.IsEnabled = _refresh is null && _mailboxMutation is null && pages.Any(page =>
            page.CachedAfter.HasValue || CanConnect && page.OlderThan.HasValue);
        _first.IsEnabled = _refresh is null && _mailboxMutation is null && pages.Any(page => page.FromCache);
        ToolTip.SetTip(_first, "Die erste Seite ist nur beim Blättern in lokalen Kopien verfügbar.");
        ToolTip.SetTip(_favorite, _favorite.IsEnabled ? "Diesen Ordner zu den gespeicherten Favoriten hinzufügen oder entfernen." :
            "Wähle einen einzelnen Ordner. Es können höchstens 400 Favoriten gespeichert werden.");
        ToolTip.SetTip(_next, _next.IsEnabled ? "Ältere Nachrichten lesend nachladen." : "Es sind keine weiteren bestätigten Nachrichten verfügbar oder der Abruf ist gesperrt.");
    }

    private void RenderLiveNavigation()
    {
        _accounts.Children.Clear();
        _favorites.Children.Clear();
        _smart.Children.Clear();
        var orderedByAccount = _liveFolders.Keys.ToDictionary(id => id, OrderedFolders, StringComparer.Ordinal);
        foreach (var folder in SmartFolder.BuiltIn)
        {
            var smartButton = NavigationButton(folder.Title, folder.Scope + " Die Ansicht verwendet die bereits geladenen Übersichten.", _liveFolder is null && _liveSmart == folder,
                async () =>
                {
                    if (_liveSmart != folder || _liveFolder is not null) ResetLiveScope();
                    _liveSmart = folder;
                    _liveFolder = null;
                    var revision = _navigationRevision;
                    await LoadCachedScopeAsync();
                    if (revision != _navigationRevision || _closing) return;
                    RenderNavigation();
                    ApplyLiveRows();
                    if (CanConnect && folder.Kind == SmartFolderKind.Spam)
                        await FetchAccountsAsync(_liveAccounts.Where(account => !account.Paused).ToArray(), foldersOnly: true);
                    else if (CanConnect && folder.Kind == SmartFolderKind.Inbox && LiveScope().Count == 0)
                        await FetchAccountsAsync(_liveAccounts.Where(account => !account.Paused).ToArray());
                }, wrapLabel: true);
            StyleSmart(smartButton, folder, _liveFolder is null && _liveSmart == folder);
            SetActionContext(smartButton, smartButton);
            _smart.Children.Add(smartButton);
        }
        foreach (var favorite in _liveFavorites.OrderBy(f => _liveAccounts.FirstOrDefault(a => a.Id == f.AccountId)?.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Path, StringComparer.CurrentCultureIgnoreCase))
        {
            var account = _liveAccounts.FirstOrDefault(item => item.Id == favorite.AccountId);
            if (account is null) continue;
            var folder = orderedByAccount.TryGetValue(account.Id, out var known)
                ? known.FirstOrDefault(item => item.Folder.Path == favorite.Path)
                : new NavigationFolder(new(favorite.Path, MailboxRole.Custom, true, false), null, false);
            if (folder is not null) _favorites.Children.Add(LiveFolderButton(account, folder, withAccount: true));
        }
        if (_favorites.Children.Count == 0) _favorites.Children.Add(Text("Rechtsklick auf einen Ordner → Zu Favoriten hinzufügen", 12, "Muted", wrap: true));
        foreach (var account in _liveAccounts)
        {
            var navigation = new StackPanel { Spacing = 3 };
            if (orderedByAccount.TryGetValue(account.Id, out var folders))
            {
                foreach (var item in folders)
                {
                    var button = LiveFolderButton(account, item);
                    navigation.Children.Add(item.Role is null ? AddFolderDragHandle(button, new(account.Id, item.Folder.Path)) : button);
                }
            }
            else if (account.Paused) navigation.Children.Add(Text("Abruf pausiert", 12, "Muted"));
            else navigation.Children.Add(Button("Ordner abrufen", "Ordner und Posteingang dieses Kontos lesend laden.", () => OpenLiveAccountAsync(account)));
            if (_liveErrors.TryGetValue(account.Id, out var error))
            {
                navigation.Children.Add(Text(error, 11, "Attention", wrap: true));
                if (!account.Paused)
                    navigation.Children.Add(Button("Verbindungsdiagnose …",
                        "Den IMAP-Assistenten für dieses Konto öffnen. Die Verbindung wird erst auf Wunsch geprüft.",
                        () => ShowSecurityCenterForAsync(account.Id)));
            }
            var label = account.DisplayName + (account.Paused ? " · pausiert" : "");
            var section = Section(label, navigation);
            section.IsExpanded = _expandedLive.Contains(account.Id);
            ToolTip.SetTip(section, account.Email + (_lastFetched.TryGetValue(account.Id, out var fetched)
                ? $" · Letzter erfolgreicher Abruf {fetched.ToLocalTime():dd.MM.yyyy HH:mm}" : " · Noch kein Abruf in dieser Sitzung"));
            section.Expanded += (_, args) =>
            {
                if (!ReferenceEquals(args.Source, section)) return;
                _expandedLive.Add(account.Id);
                _selectedAccountId = account.Id;
                TrySaveMailPreferences();
                RefreshAvailability();
            };
            section.Collapsed += (_, args) =>
            {
                if (ReferenceEquals(args.Source, section) && _expandedLive.Remove(account.Id)) TrySaveMailPreferences();
            };
            var menu = new ContextMenu();
            menu.Items.Add(Menu("Kontoeigenschaften", "Serverdaten, Kontenfarbe und Abrufzeit anzeigen.", () => _ = EditAccountAsync(account)));
            menu.Items.Add(Menu("Konten verwalten", "Zentrale Kontenverwaltung öffnen.", () => _ = ManageAccountsAsync()));
            if (folders is not null) AddFolderOrderReset(menu, account.Id);
            var refresh = AsyncItem("Konto abrufen", "Ordner und Nachrichten dieses Kontos lesend aktualisieren.", () => FetchAccountsAsync([account]));
            menu.Items.Insert(0, refresh);
            menu.Opening += (_, _) =>
                refresh.IsVisible = CanConnect && !account.Paused && _refresh is null && _mailboxMutation is null && !_changingAccounts;
            SetContext(section, menu);
            _accounts.Children.Add(WithAccountColor(section, account));
        }
        if (_accounts.Children.Count == 0)
            _accounts.Children.Add(Text("Richte unter „Konten …“ ein Postfach ein.", 12, "Muted", wrap: true));
    }

    private Button LiveFolderButton(AccountConfig account, NavigationFolder folder, bool withAccount = false)
    {
        var path = folder.Folder.Path;
        var key = new OfflineFolderScope(account.Id, path);
        var name = LiveFolderTitle(folder);
        if (_unread.TryGetValue(key, out var unread) && unread is > 0) name += $" ({unread:N0})";
        if (withAccount) name += " · " + account.DisplayName;
        var active = _liveFolder == key;
        var button = NavigationButton(name, path + " · " + account.DisplayName, active, async () =>
        {
            if (_liveFolder != key) ResetLiveScope();
            _selectedAccountId = account.Id;
            _liveFolder = key;
            var revision = _navigationRevision;
            await LoadCachedScopeAsync();
            if (revision != _navigationRevision || _liveFolder != key || _closing) return;
            RenderNavigation();
            ApplyLiveRows();
            if (!CanConnect || account.Paused) return;
            // Die Navigation kann neuer sein als die lokale oder zuletzt angezeigte Seite.
            var page = _livePages.GetValueOrDefault(key);
            if (folder.Role == NavigationFolderRole.Spam ||
                page is not null && _unread.GetValueOrDefault(key) is int count && count != page.KnownUnread)
                await FetchAccountsAsync([account], foldersOnly: true);
            else if (page is null) await FetchAccountsAsync([account]);
        });
        var caption = LiveFolderTitle(folder) + (withAccount ? " · " + account.DisplayName : "");
        button.Content = FolderCaption(caption, active, folder.Role, unread);
        button.Tag = key;
        var menu = new ContextMenu();
        menu.Items.Add(Menu(_liveFavorites.Contains(key) ? "Aus Favoriten entfernen" : "Zu Favoriten hinzufügen",
            "Diesen Ordner in der gespeicherten Favoritenliste umschalten.", () => PinLive(key)));
        AddMessageActionMenu(menu, folderOnly: true, folder: key);
        if (!withAccount) AddFolderOrderMenu(menu, key, folder);
        var refresh = AsyncItem("Ordner abrufen", "Diesen Ordner öffnen und seine Nachrichten lesend aktualisieren.", async () =>
        {
            if (!CanConnect || account.Paused || _refresh is not null || _mailboxMutation is not null || _changingAccounts) return;
            if (_liveFolder != key) ResetLiveScope();
            _selectedAccountId = account.Id;
            _liveFolder = key;
            RenderNavigation();
            ApplyLiveRows();
            await FetchAccountsAsync([account]);
        });
        menu.Items.Insert(0, refresh);
        menu.Items.Insert(0, Menu("Ordner öffnen", "Diesen Ordner auswählen und die Nachrichten anzeigen.",
            () => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent))));
        menu.Opening += (_, _) =>
            refresh.IsVisible = CanConnect && !account.Paused && _refresh is null && _mailboxMutation is null && !_changingAccounts;
        SetContext(button, menu);
        return button;
    }

    private void PinLive(OfflineFolderScope key)
    {
        if (!_liveFavorites.Remove(key) && _liveFavorites.Count < 400) _liveFavorites.Add(key);
        TrySaveMailPreferences();
        RenderNavigation();
        RefreshLiveButtons();
    }

    private async Task OpenLiveAccountAsync(AccountConfig account)
    {
        if (!CanConnect || account.Paused)
        {
            _activity.Text = account.Paused ? "Aktiviere das pausierte Konto, um seine Ordner abzurufen." : "Wechsle zum Abrufen in den Online-Modus.";
            return;
        }
        _selectedAccountId = account.Id;
        _expandedLive.Add(account.Id);
        await FetchAccountsAsync([account]);
    }

    private void ResetLiveScope()
    {
        _navigationRevision++;
        _refresh?.Cancel();
        _liveReader?.Cancel();
        _selection.Clear();
        _lastOpened = _displayedLiveIdentity = null;
        _messages.SelectedItem = null;
        _search.Clear();
        ResetReader();
    }

    private HashSet<OfflineFolderScope> LiveScope()
    {
        if (_liveFolder is { } explicitFolder) return [explicitFolder];
        var active = _liveAccounts.Where(account => !account.Paused).Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        return _liveFolders.Where(pair => active.Contains(pair.Key)).SelectMany(pair => pair.Value
            .Where(folder => _liveSmart.IncludesFolder(folder, _liveSmart.BaseCriteria))
            .Select(folder => new OfflineFolderScope(pair.Key, folder.Path))).ToHashSet();
    }

    private void ApplyLiveRows()
    {
        if (_archive is not null || _changingArchive || _messages is null || _closing) return;
        var previous = (_messages.SelectedItem as OfflineMailHeader)?.Summary.Identity;
        var scope = LiveScope();
        var words = (_search.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(12).ToArray();
        var smart = _liveFolder is null ? _liveSmart.BaseCriteria : new SmartCriteria();
        var filter = _filter.SelectedIndex;
        var matching = scope.SelectMany(key => _livePages.GetValueOrDefault(key)?.Rows ?? [])
            .Where(row => smart.Matches(row) && (filter != 1 || !row.IsRead) && (filter != 4 || row.IsRead) && (filter != 2 || row.IsFlagged) &&
                (filter != 3 || row.HasAttachments) && words.All(word => row.Subject.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                    row.Sender.Contains(word, StringComparison.OrdinalIgnoreCase) || row.SenderAddress.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(row => row.Date).ThenBy(row => row.AccountId, StringComparer.Ordinal).ThenByDescending(row => row.Uid)
            .Take(1000).ToArray();
        _restoringLiveRows = true;
        try
        {
            _rows.Clear();
            var headers = matching.Select(row => new OfflineMailHeader(row, DateTimeOffset.MinValue, OfflineAvailability.HeadersOnly, []));
            foreach (var row in OrderForDisplay(headers)) _rows.Add(row);
            _selection.Reconcile(null, LoadedIds(), filtered: true);
            var selected = _rows.FirstOrDefault(row => row.Summary.Identity == previous);
            _messages.SelectedItem = selected;
            if (selected is null)
            {
                _liveReader?.Cancel();
                _displayedLiveIdentity = null;
                ResetReader(_liveAccounts.Length == 0 ? "Richte ein E-Mail-Konto ein oder öffne eine Offline-Sicherung." :
                    _rows.Count > 0 ? "Wähle eine Nachricht aus, um sie zu lesen." :
                    _liveErrors.Count > 0 ? "Abruf fehlgeschlagen. Details stehen links beim jeweiligen Konto." :
                    _liveAccounts.All(a => a.Paused) ? "Alle Konten sind pausiert." :
                    _livePages.Count == 0 && !CanConnect ? "Kein Abruf möglich. Prüfe den Online-Modus und die Netzwerkverbindung." :
                    _livePages.Count == 0 ? "Wähle „Abrufen“ oder aktiviere den Startabruf unter Extras → Nachrichtenoptionen." :
                    "Keine geladenen Nachrichten in dieser Ansicht.");
            }
            _folderTitle.Text = _liveFolder is { } folder
                ? (OrderedFolders(folder.AccountId).FirstOrDefault(item => item.Folder.Path == folder.Path) is { } selectedFolder
                    ? LiveFolderTitle(selectedFolder) : folder.Path)
                : _liveSmart.Title;
            if (_profileLoaded && _refresh is null && !_hasProfileFailure)
            {
                var sources = scope.Count(key => _livePages.ContainsKey(key));
                var issues = _liveErrors.Count;
                var withoutFolders = _liveFolder is null ? _liveAccounts.Count(account => !account.Paused && !_liveFolders.ContainsKey(account.Id)) : 0;
                _activity.Text = $"{_rows.Count:N0} angezeigt · {sources}/{scope.Count} bekannte Quellen geladen" +
                    (withoutFolders == 1 ? " · 1 Konto ohne abgerufene Ordner" : withoutFolders > 1 ? $" · {withoutFolders} Konten ohne abgerufene Ordner" : "") +
                    (issues > 0 ? $" · {issues} Kontoabrufe mit Fehlern" : "") +
                    (matching.Length == 1000 ? " · Anzeigegrenze von 1.000 erreicht" : "") +
                    (!CanConnect ? " · Offline" : "") +
                    (scope.Any(key => _livePages.GetValueOrDefault(key)?.FromCache == true) ? " · Lokale Kopien" : "") +
                    (_cacheNotice is null ? "" : " · " + _cacheNotice);
            }
        }
        finally { _restoringLiveRows = false; }
        ShowSelection();
        RefreshAvailability();
    }

    private async Task FetchAccountsAsync(AccountConfig[] accounts, bool automatic = false, bool foldersOnly = false)
    {
        if (!CanConnect || _changingAccounts || _mailboxMutation is not null || accounts.Length == 0) return;
        if (_refresh is not null)
        {
            if (automatic || !_refresh.IsCancellationRequested || _refreshFinished is not { } previous) return;
            var revision = _navigationRevision;
            await previous.Task;
            if (revision != _navigationRevision || !CanConnect || _changingAccounts || _refresh is not null || _mailboxMutation is not null) return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
        request.CancelAfter(TimeSpan.FromMinutes(2));
        _refresh = request;
        var finished = _refreshFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = request.Token;
        var folderAtStart = _liveFolder;
        var spamView = folderAtStart is null && _liveSmart.Kind == SmartFolderKind.Spam;
        var prompt = automatic ? null : CertificatePromptFor(this);
        RefreshAvailability();
        try
        {
            foreach (var account in accounts)
            {
                token.ThrowIfCancellationRequested();
                var previousCertificate = TlsSecurityStatusStore.Get(account.Id, "IMAP");
                if (!foldersOnly) _lastAttempt[account.Id] = DateTimeOffset.UtcNow;
                _activity.Text = "Ordner und Nachrichten werden lesend abgerufen · " + account.DisplayName;
                try
                {
                    var navigation = await _transport.NavigationAsync(account, token, prompt);
                    token.ThrowIfCancellationRequested();
                    _liveFolders[account.Id] = navigation.Folders;
                    foreach (var (path, count) in navigation.Unread) _unread[new(account.Id, path)] = count;
                    string? inboxPath = null;
                    if (!foldersOnly)
                    {
                        inboxPath = navigation.Folders.FirstOrDefault(item => item.Role == MailboxRole.Inbox && item.Selectable)?.Path
                            ?? throw new MailboxRequestException("Der Server meldet keinen auswählbaren Posteingang.");
                        await FetchFolderAsync(account, inboxPath, older: false, token, prompt);
                    }
                    if (folderAtStart is { } selected && selected.AccountId == account.Id && selected.Path != inboxPath &&
                        navigation.Folders.Any(item => item.Selectable && item.Path == selected.Path))
                        await FetchFolderAsync(account, selected.Path, older: false, token, prompt);
                    if (spamView)
                    {
                        foreach (var item in navigation.Folders.Where(item => item.Selectable && item.Role == MailboxRole.Spam))
                            await FetchFolderAsync(account, item.Path, older: false, token, prompt);
                    }
                    if (!foldersOnly) _lastFetched[account.Id] = DateTimeOffset.UtcNow;
                    _liveErrors.Remove(account.Id);
                }
                catch (MailboxRequestException error)
                {
                    if (token.IsCancellationRequested) continue;
                    var observed = TlsSecurityStatusStore.Get(account.Id, "IMAP");
                    _liveErrors[account.Id] = automatic && observed is { Accepted: false } &&
                        !ReferenceEquals(observed, previousCertificate) &&
                        observed.Port == account.ImapPort && observed.Encryption == account.ImapSecurity &&
                        string.Equals(observed.Host, AccountManagement.Host(account.ImapHost), StringComparison.OrdinalIgnoreCase) &&
                        SessionTlsApprovals.CanConfirm(observed)
                        ? "Automatischer Abruf gestoppt. Widerrufsstatus unbekannt. Details unter Sicherheit → Sicherheitszentrum → Zertifikatsprüfung. Für eine manuelle Prüfung „Abrufen“ wählen."
                        : error.Message;
                }
                catch (MailboxChangedException error) { if (!token.IsCancellationRequested) _liveErrors[account.Id] = error.Message; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_refresh, request))
            {
                _refresh = null;
                _refreshFinished = null;
                if (_archive is null && !_closing) { RenderNavigation(); ApplyLiveRows(); }
                if (token.IsCancellationRequested && CanConnect) _activity.Text += " · Abruf abgebrochen oder Zeitlimit erreicht";
                if (_archive is null && !_closing) TrySaveMailPreferences();
                if (!foldersOnly && !token.IsCancellationRequested && CanConnect) _ = ShowAutomaticRuleNoticesAsync();
            }
            finished.TrySetResult();
        }
    }

    private async Task FetchFolderAsync(AccountConfig account, string path, bool older, CancellationToken token,
        CertificateConsentPrompt? prompt = null)
    {
        var key = new OfflineFolderScope(account.Id, path);
        var previous = _livePages.GetValueOrDefault(key);
        if (older && previous?.OlderThan is null) return;
        ReadOnlyPage page;
        try { page = await _transport.PageAsync(account, path, older ? previous?.Identity : null, older ? previous?.OlderThan : null, token, prompt); }
        catch (MailboxChangedException)
        {
            _livePages.Remove(key);
            _selection.Clear();
            if (_displayedLiveIdentity?.Mailbox == previous?.Identity) ResetReader("Die Ordnerkennung hat sich geändert. Lade die Nachricht erneut.");
            throw;
        }
        token.ThrowIfCancellationRequested();
        var canonical = new OfflineFolderScope(page.Mailbox.AccountId, page.Mailbox.Path);
        await SaveLivePageCopiesAsync(account, page, older ? previous?.OlderThan : null, token, prompt);
        token.ThrowIfCancellationRequested();
        if (previous is not null && previous.Identity != page.Mailbox && _displayedLiveIdentity?.Mailbox == previous.Identity)
        {
            _liveReader?.Cancel();
            _displayedLiveIdentity = null;
            ResetReader("Die Ordnerkennung hat sich geändert. Wähle eine Nachricht erneut aus.");
        }
        if (_livePages.Count >= 128 && !_livePages.ContainsKey(canonical)) _livePages.Remove(_livePages.Keys.First());
        var combined = older && previous is not null ? previous.Rows.Concat(page.Rows).DistinctBy(row => row.Identity).ToArray() : page.Rows;
        // Nur eine vollständige, frisch geladene Übersicht kann einen älteren STATUS-Wert ersetzen.
        // Bei Teilseiten können ungelesene Nachrichten außerhalb der sichtbaren Zeilen liegen.
        var unread = !older && page.OlderThan is null && page.Rows.All(row => row.OverviewConfirmed == true)
            ? page.Rows.Count(row => !row.IsRead)
            : page.Unread ?? _unread.GetValueOrDefault(canonical);
        _livePages[canonical] = new(page.Mailbox, combined.Take(500).ToArray(), combined.Length >= 500 ? null : page.OlderThan,
            page.Actions, KnownUnread: unread);
        _unread[canonical] = unread;
    }

    private async Task MoreLiveAsync()
    {
        if (_refresh is not null || _mailboxMutation is not null) return;
        if (await LoadMoreCachedAsync() || !CanConnect) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
        request.CancelAfter(TimeSpan.FromMinutes(2));
        _refresh = request;
        var finished = _refreshFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = request.Token;
        var scope = LiveScope();
        RefreshAvailability();
        try
        {
            foreach (var key in scope.Where(key => _livePages.GetValueOrDefault(key)?.OlderThan is not null))
            {
                token.ThrowIfCancellationRequested();
                var account = _liveAccounts.FirstOrDefault(item => item.Id == key.AccountId && !item.Paused);
                if (account is null) continue;
                _activity.Text = "Ältere Nachrichten werden lesend geladen · " + account.DisplayName;
                try { await FetchFolderAsync(account, key.Path, older: true, token, CertificatePromptFor(this)); }
                catch (Exception error) when (error is MailboxChangedException or MailboxRequestException)
                { _liveErrors[account.Id] = error.Message; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_refresh, request))
            {
                _refresh = null;
                _refreshFinished = null;
                ApplyLiveRows();
                RenderNavigation();
            }
            finished.TrySetResult();
        }
    }

    private async Task ShowLiveMessageAsync(OfflineMailHeader? row)
    {
        if (_restoringLiveRows || _changingArchive) return;
        var markPrevious = row is not null && _composeSource is { Header: var previous } &&
            previous.Identity == _displayedLiveIdentity && previous.Identity != row.Summary.Identity &&
            _mailPreferences.MarkReadOnSwitch && CanConnect && !_closing && _selection.Count == 0 &&
            _readerPanel.IsEffectivelyVisible && _layout.ReaderPosition != "Hidden" && IsActive && !OwnedWindows.Any()
            ? previous.Identity : (MessageIdentity?)null;

        var display = LoadLiveMessageAsync(row);
        if (markPrevious is { } identity)
        {
            var pending = _readOnSwitch.IsCompleted ? Task.CompletedTask : _readOnSwitch;
            var mark = _readOnSwitch = MarkReadOnSwitchAsync(pending, identity, _navigationRevision, _network.Token);
            await Task.WhenAll(display, mark);
        }
        else await display;
    }

    private async Task MarkReadOnSwitchAsync(Task pending, MessageIdentity identity, long revision, CancellationToken network)
    {
        await pending;
        if (_closing || revision != _navigationRevision || network.IsCancellationRequested ||
            !_mailPreferences.MarkReadOnSwitch || _selection.Count != 0) return;
        var row = _rows.FirstOrDefault(candidate => candidate.Summary.Identity == identity);
        if (row is { Summary.IsRead: false }) await RunMessageActionAsync(MessageAction.Read, row, readOnSwitch: true);
    }

    private async Task LoadLiveMessageAsync(OfflineMailHeader? row)
    {
        _liveReader?.Cancel();
        _displayedLiveIdentity = null;
        _composeSource = null;
        if (row is null) { ResetReader(); return; }
        var item = row.Summary;
        _lastOpened = _displayedLiveIdentity = item.Identity;
        PresentHeader(item);
        _body.Text = "";
        _evidence.Text = "";
        _safety.Text = "Schutzakte · Noch nicht geprüft";
        var account = _liveAccounts.FirstOrDefault(value => value.Id == item.AccountId);
        using var request = new CancellationTokenSource();
        _liveReader = request;
        RefreshAvailability();
        var token = request.Token;
        _body.Text = "Nachrichteninhalt wird lesend geladen …";
        try
        {
            var cached = account is null ? null : await ReadCachedBodyAsync(account, item.Identity, token);
            token.ThrowIfCancellationRequested();
            var content = cached?.Body;
            var protectedCopy = cached?.Availability == OfflineAvailability.OpenPgp;
            if (content is null && !protectedCopy && CanConnect && account is { Paused: false })
                content = await _transport.ReadAsync(account, item.Identity, token, CertificatePromptFor(this));
            var contactIndex = await LoadContactIndexAsync();
            var fallback = protectedCopy
                ? "Diese Nachricht verwendet OpenPGP. Wähle in der Schutzakte „OpenPGP prüfen oder entschlüsseln“."
                : "Für diese Nachricht ist kein lesbarer Offline-Inhalt gespeichert.";
            var report = await Task.Run(() => DescribeContent(item, content, false, contactIndex, fallback), token);
            token.ThrowIfCancellationRequested();
            _contactEvidence = content?.SafetyHeaders;
            _readerSecurity = report;
            _body.Text = ReadableMessageText(report);
            _body.CaretIndex = 0;
            _evidence.Text = report.Details;
            _safety.Text = report.Summary;
            if (content?.SafeText is { WasLoaded: true } safe && content.CipherMime is null && item.OpenPgpMimeEncrypted != true)
                _composeSource = (item, safe, content.SafetyHeaders);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(_liveReader, request) && _displayedLiveIdentity == item.Identity && _archive is null)
                _body.Text = "Der Nachrichtenabruf wurde abgebrochen.";
        }
        catch (Exception error) when (error is MailboxChangedException or MailboxRequestException)
        {
            if (!token.IsCancellationRequested) _body.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_liveReader, request)) _liveReader = null;
            RefreshAvailability();
        }
    }

    private void TrySaveMailPreferences()
    {
        if (!_profileLoaded || _hasProfileFailure) return;
        _mailPreferences = _mailPreferences with
        {
            Favorites = [.. _liveFavorites], ExpandedAccounts = [.. _expandedLive],
            FavoritesExpanded = _favoritesSection.IsExpanded, SmartExpanded = _smartSection.IsExpanded,
            AccountsExpanded = _accountsSection.IsExpanded, LastSuccessfulFetches = new(_lastFetched, StringComparer.Ordinal)
        };
        try { _mailStore.SavePreferences(_mailPreferences); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _activity.Text = "Die persönlichen Avalonia-Einstellungen konnten nicht gespeichert werden."; }
    }
}
