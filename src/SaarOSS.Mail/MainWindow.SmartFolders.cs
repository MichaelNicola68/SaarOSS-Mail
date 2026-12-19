// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.ComponentModel;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly SmartMailboxIndex _smartIndex = new();
    private SmartMailboxIndex? _smartServerIndex;
    private readonly Dictionary<string, MailboxFolder[]> _smartCatalog = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _smartAccountNotes = new(StringComparer.Ordinal);
    private readonly Dictionary<SmartSourceKey, string> _smartSourceNotes = [];
    private readonly SemaphoreSlim _smartReadGate = new(1, 1);
    private SmartFolder? _smartFolder;
    private SmartCriteria _smartExtra = new();
    private SmartSource[] _smartSources = [];
    private Dictionary<SmartSourceKey, SmartSource> _smartByKey = [];
    private CancellationTokenSource? _smartLoad;
    private bool _changingSmartNavigation;
    private string _smartScopeHint = "";
    private SmartMailboxIndex ActiveSmartIndex => _smartServerIndex ?? _smartIndex;
    private bool InSmartFolder => _smartFolder is not null;

    private void ReloadSmartNavigation(Guid? selectId = null)
    {
        _changingSmartNavigation = true;
        try
        {
            SmartFolderList.ItemsSource = SmartFolder.BuiltIn.Concat(_mailPreferences.SmartFolders.Where(item => item.IsValid()).Select(SmartFolder.Custom)).ToArray();
            SmartFolderList.SelectedItem = SmartFolderList.Items.OfType<SmartFolder>().FirstOrDefault(item =>
                selectId is not null ? item.Definition?.Id == selectId :
                _smartFolder is { } current && item.Kind == current.Kind && item.Definition?.Id == current.Definition?.Id);
            SmartFolderPanel.Visibility = _mailPreferences.ShowSmartFolders ? Visibility.Visible : Visibility.Collapsed;
            SmartFolderPanel.IsExpanded = _mailPreferences.SmartFoldersExpanded;
            AccountNavigationPanel.IsExpanded = _mailPreferences.AccountsExpanded;
            SmartFoldersVisibilityItem.IsChecked = _mailPreferences.ShowSmartFolders;
        }
        finally { _changingSmartNavigation = false; }
    }

    private async void SmartFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _changingSmartNavigation || SmartFolderList.SelectedItem is not SmartFolder folder) return;
        if (_mailboxWork is not null) { ReloadSmartNavigation(); return; }
        await OpenSmartFolderAsync(folder, load: true);
    }

    private Task OpenSmartFolderAsync(SmartFolder folder, bool load)
    {
        if (_mailboxWork is not null || IsProgramLocked) return Task.CompletedTask;
        _navigationLoad?.Cancel();
        _smartLoad?.Cancel();
        _messageRequest++;
        _smartFolder = folder;
        _smartExtra = new();
        _smartServerIndex = null;
        _smartSourceNotes.Clear();
        _smartAccountNotes.Clear();
        _smartScopeHint = "";
        _selectedAccount = null;
        foreach (var item in _accountNavigationItems) item.IsActive = false;
        FavoritesListBox.SelectedItem = null;
        ResetMailboxView();
        ResetReader();
        ShowSmartControls();
        var view = CollectionViewSource.GetDefaultView(MessageList.ItemsSource);
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(nameof(MailSummary.Date), ListSortDirection.Descending));
        foreach (var column in MessageList.Columns)
            column.SortDirection = column.SortMemberPath == nameof(MailSummary.Date) ? ListSortDirection.Descending : null;
        SetSmartSources(BuildSmartSources(folder, server: false));
        ApplySmartRows();
        return load ? RefreshSmartAsync() : Task.CompletedTask;
    }

    private void LeaveSmartFolder()
    {
        if (!InSmartFolder) return;
        _smartLoad?.Cancel();
        _messageRequest++;
        _smartFolder = null;
        _smartServerIndex = null;
        SetSmartSources([]);
        _changingSmartNavigation = true;
        SmartFolderList.SelectedItem = null;
        _changingSmartNavigation = false;
        SmartTools.Visibility = SmartScopeLabel.Visibility = Visibility.Collapsed;
        ApplyColumnVisibility(AppearanceTheme.Current);
        MessagesTitle.Text = "Nachrichten";
        ResetMailboxView();
        ResetReader();
    }

    private void ShowSmartControls()
    {
        NoAccountState.Visibility = Visibility.Collapsed;
        SetAccountControlsEnabled(true);
        SmartTools.Visibility = SmartScopeLabel.Visibility = Visibility.Visible;
        ApplyColumnVisibility(AppearanceTheme.Current);
        MessagesTitle.Text = _smartFolder?.Title ?? "Nachrichten";
        LastRefreshLabel.Text = "Geladene Übersichten";
        UpdateConnectionCaption();
        InfoBanner.Text = "Smart-Ordner führen Nachrichtenübersichten zusammen. Der Nachrichteninhalt wird erst beim Öffnen abgerufen.";
    }

    private AccountConfig? SourceAccount(MailSummary item) => InSmartFolder || _offlineLookup
        ? _accounts.FirstOrDefault(account => !account.Paused && account.Id == item.AccountId)
        : _selectedAccount is { } account && item.AccountId == account.Id && item.FolderPath == _currentFolder ? account : null;

    private bool IsValidSmartRow(MailSummary message) => ActiveSmartIndex.Owns(message.Identity) &&
        _smartByKey.TryGetValue(new(message.AccountId, message.FolderPath), out var source) && !source.Account.Paused;

    private void ApplySmartRows()
    {
        if (_smartFolder is not { } folder) return;
        var keys = VisibleSmartSources(folder).Select(source => source.Key).ToArray();
        var rows = ActiveSmartIndex.Rows(keys, folder.BaseCriteria, _smartExtra);
        foreach (var row in rows)
            if (_smartByKey.TryGetValue(new(row.AccountId, row.FolderPath), out var origin))
            { row.AccountName = origin.Account.DisplayName; row.AccountColor = origin.Account.Color; }
        _messages.ReplaceWith(rows);
        ApplyListFilter();
        LoadOlderButton.Visibility = _smartServerIndex is null && keys.Any(key => _smartIndex.Get(key)?.HasOlder == true)
            ? Visibility.Visible : Visibility.Collapsed;
        LoadOlderButton.IsEnabled = _smartLoad is null && _smartIndex.Count < SmartMailboxIndex.MaximumMessages;
        UpdateSmartScope();
    }

    private IEnumerable<SmartSource> VisibleSmartSources(SmartFolder folder) => _smartSources.Where(source =>
        _smartExtra.IncludesAccount(source.Key.AccountId) && folder.IncludesFolder(source.Folder, _smartExtra));

    private void UpdateSmartScope()
    {
        if (_smartFolder is not { } folder) return;
        var visibleScope = VisibleSmartSources(folder).ToArray();
        var accounts = SmartAccounts(folder, server: true).ToArray();
        var ready = visibleScope.Count(source => ActiveSmartIndex.Get(source.Key) is not null && !_smartSourceNotes.ContainsKey(source.Key));
        var mode = _smartServerIndex is null ? "Lokal · nur geladene Übersichten" : "Begrenzte Suche auf den Mailservern";
        var truncated = visibleScope.Count(source => ActiveSmartIndex.Get(source.Key) is { } state && (state.HasOlder || state.MayBeIncomplete));
        SmartScopeLabel.Text = $"{mode} · {ready:N0}/{visibleScope.Length:N0} Ordner · {truncated:N0} mit weiteren ungeprüften Nachrichten";
        var lines = accounts.Select(account => _smartAccountNotes.TryGetValue(account.Id, out var note) ? $"{account.DisplayName} · {note}" :
            visibleScope.Any(source => source.Key.AccountId == account.Id) ? $"{account.DisplayName} · {visibleScope.Count(source => source.Key.AccountId == account.Id)} Ordner" :
            $"{account.DisplayName} · kein bestätigter Ordner im Suchumfang.");
        var details = visibleScope.Select(source =>
        {
            var state = ActiveSmartIndex.Get(source.Key);
            var note = _smartSourceNotes.GetValueOrDefault(source.Key) ?? (state is null ? "Nicht durchsucht" :
                $"{state.Count:N0} Übersichten" + (state.HasOlder || state.MayBeIncomplete ? " · weitere Nachrichten ungeprüft" : ""));
            return $"{source.Account.DisplayName} / {source.Key.Path} · {note}";
        });
        var included = accounts.Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        var omitted = _accounts.Where(account => !included.Contains(account.Id)).Select(account =>
            $"{account.DisplayName} · {(account.Paused ? "pausiert" : "ausgefiltert")}").ToArray();
        var extra = _smartServerIndex is not null ? $"Je Ordner höchstens {MailService.SearchWindow:N0} jüngste Nachrichten geprüft, je höchstens {MailService.SearchResultsPerFolder:N0} Trefferübersichten geladen. Anhänge werden lokal nach diesen Übersichten gefiltert." :
            "Suche und Filter berücksichtigen ausschließlich geladene Übersichten. Inhalte und Anhänge werden nicht heruntergeladen.";
        SmartScopeLabel.ToolTip = $"{folder.Scope}\n{extra}\n{omitted.Length:N0} Konten nicht durchsucht.\n{_smartScopeHint}\n" +
            string.Join("\n", lines.Concat(omitted).Concat(details));
        SmartLocalResultsButton.Visibility = _smartServerIndex is null ? Visibility.Collapsed : Visibility.Visible;
        SmartServerSearchButton.IsEnabled = accounts.Length > 0 && _smartLoad is null && _mailboxWork is null;
    }

    private async void SmartSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_mailboxWork is not null) return;
        var editor = new SmartFolderEditor(_accounts.ToArray(), _smartCatalog.Values.SelectMany(items => items).Where(item => item.Selectable)
            .Select(item => item.Path), filter: InSmartFolder ? _smartExtra : new(), searchOnly: true) { Owner = this, Icon = Icon };
        if (editor.ShowDialog() != true || editor.Filter is not { } criteria) return;
        if (!InSmartFolder)
        {
            await OpenSmartFolderAsync(SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.All), load: false);
            ReloadSmartNavigation();
        }
        _smartExtra = criteria;
        SmartLocalResults_Click(this, new RoutedEventArgs());
    }

    private async void SmartServerSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_smartFolder is not { } folder || _mailboxWork is not null || _smartLoad is not null) return;
        var names = SmartAccounts(folder, server: true).Select(account => account.DisplayName).ToArray();
        var description = $"Suchbegriffe gehen ausschließlich an deine ausgewählten Mailserver. Je Ordner werden höchstens {MailService.SearchWindow:N0} jüngste Nachrichten berücksichtigt. Die Suche lädt keine Anhänge oder Nachrichteninhalte.";
        var field = new TextBox { Text = string.Join("\n", names), IsReadOnly = true, MaxHeight = 150,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
        if (names.Length == 0 || CreateMailboxDialog("Auf Mailservern suchen", description, field,
                "Sucht auf den Mailservern dieser Konten.", () => true, "Serversuche starten", defaultAccept: false).ShowDialog() != true) return;
        ClearMailboxSelection();
        await RefreshSmartAsync(serverSearch: true);
    }

    private void SmartLocalResults_Click(object sender, RoutedEventArgs e)
    {
        _smartLoad?.Cancel();
        _smartServerIndex = null;
        if (_smartFolder is { } folder) SetSmartSources(BuildSmartSources(folder, server: false));
        _smartSourceNotes.Clear();
        ClearMailboxSelection();
        ApplySmartRows();
    }

    private void CancelSmartLoad_Click(object sender, RoutedEventArgs e)
    {
        _navigationLoad?.Cancel();
        _smartLoad?.Cancel();
        _refreshCancellation?.Cancel();
        CancelSmartLoadButton.IsEnabled = false;
    }

    private async void SmartFoldersVisibility_Click(object sender, RoutedEventArgs e)
    {
        _mailPreferences = _mailPreferences with { ShowSmartFolders = SmartFoldersVisibilityItem.IsChecked };
        ReloadSmartNavigation();
        await SaveFavoritesAsync();
    }

    private async void SmartFolderPanel_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _changingSmartNavigation) return;
        _mailPreferences = _mailPreferences with { SmartFoldersExpanded = SmartFolderPanel.IsExpanded };
        await SaveFavoritesAsync();
    }

    private async void AccountNavigationPanel_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _changingSmartNavigation) return;
        _mailPreferences = _mailPreferences with { AccountsExpanded = AccountNavigationPanel.IsExpanded };
        await SaveFavoritesAsync();
    }

    private async void AddSmartFolder_Click(object sender, RoutedEventArgs e) => await EditSmartDefinitionAsync(null);

    private async Task EditSmartDefinitionAsync(SmartFolderDefinition? existing)
    {
        if (_mailboxWork is not null) return;
        if (existing is null && _mailPreferences.SmartFolders.Length >= SmartFolderDefinition.Limit)
        { SetStatus("Das Limit für eigene Smart-Ordner ist erreicht.", false); return; }
        var editor = new SmartFolderEditor(_accounts.ToArray(), _smartCatalog.Values.SelectMany(items => items).Where(item => item.Selectable)
            .Select(item => item.Path), existing) { Owner = this, Icon = Icon };
        if (editor.ShowDialog() != true || editor.Definition is not { } definition) return;
        var items = _mailPreferences.SmartFolders;
        var next = existing is null ? items.Append(definition).ToArray() : items.Select(item => item.Id == existing.Id ? definition : item).ToArray();
        if (!await SaveSmartDefinitionsAsync(next)) return;
        ReloadSmartNavigation(definition.Id);
        await OpenSmartFolderAsync(SmartFolder.Custom(definition), load: true);
    }

    private async Task<bool> SaveSmartDefinitionsAsync(SmartFolderDefinition[] next)
    {
        if (next.Select(item => item.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() != next.Length ||
            next.Any(item => SmartFolder.BuiltIn.Any(folder => StringComparer.CurrentCultureIgnoreCase.Equals(item.Name, folder.Title))))
        {
            SetStatus("Dieser Smart-Ordnername ist bereits vergeben.", false);
            return false;
        }
        var updated = _mailPreferences with { SmartFolders = next };
        try
        {
            await _mailPreferencesStore.SaveAsync(updated);
            _mailPreferences = updated;
            return true;
        }
        catch (Exception) { SetStatus("Smart-Ordner konnten nicht gespeichert werden. Die bisherige Definition bleibt erhalten.", false); return false; }
    }

    private void SmartFolderMenu_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement item || item.DataContext is not SmartFolder folder) return;
        var menu = BuildContext(item);
        Menu(menu, "Öffnen", "Virtuellen Ordner öffnen und Nachrichtenübersichten laden.", async () =>
        {
            await OpenSmartFolderAsync(folder, load: true);
            ReloadSmartNavigation();
        }, _mailboxWork is null);
        Menu(menu, "Smart-Ordner erstellen …", "Eine neue lokale Filterdefinition einrichten.", async () => await EditSmartDefinitionAsync(null), _mailboxWork is null);
        Menu(menu, "Regel-Zentrum für diesen Smart-Ordner …", "Geladene Nachrichten dieser virtuellen Ansicht im Regel-Zentrum prüfen.", async () =>
        {
            if (!ReferenceEquals(_smartFolder, folder)) await OpenSmartFolderAsync(folder, load: true);
            if (ReferenceEquals(_smartFolder, folder)) await OpenRulesAsync(this);
        }, _mailboxWork is null);
        if (folder.Definition is not { } definition) return;
        Menu(menu, "Bearbeiten oder umbenennen …", "Name oder Filter des virtuellen Ordners ändern.", async () => await EditSmartDefinitionAsync(definition), _mailboxWork is null);
        Menu(menu, "Smart-Ordner entfernen …", "Nur die lokale Definition entfernen.", async () =>
        {
            var confirmation = ComposeUi.Text("Echte Nachrichten und Serverordner bleiben erhalten.", 13);
            if (CreateMailboxDialog("Smart-Ordner entfernen", $"Die Definition „{definition.Name}“ lokal entfernen?", confirmation,
                    "Nur die lokale Definition entfernen.", () => true, "Definition entfernen", defaultAccept: false).ShowDialog() != true) return;
            if (!await SaveSmartDefinitionsAsync(_mailPreferences.SmartFolders.Where(item => item.Id != definition.Id).ToArray())) return;
            if (_smartFolder?.Definition?.Id == definition.Id) await OpenSmartFolderAsync(SmartFolder.BuiltIn[0], load: false);
            ReloadSmartNavigation();
            SetStatus("Lokale Smart-Ordnerdefinition entfernt.", true);
        }, _mailboxWork is null);
    }

    private void AccountColumnVisibility_Click(object sender, RoutedEventArgs e)
    {
        var visibility = new Dictionary<MessageColumn, bool>(_uiLayoutSettings.Appearance.Visibility);
        visibility.Remove(MessageColumn.Account);
        var appearance = _uiLayoutSettings.Appearance with { Visibility = visibility };
        _uiLayoutSettings = _uiLayoutSettings with { ShowAccountColumn = AccountColumnVisibilityItem.IsChecked, Appearance = appearance };
        ApplyColumnVisibility(appearance);
        ScheduleUiLayoutSave();
    }
}

