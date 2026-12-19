// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed partial class AddressBookWindow : Window
{
    private sealed record Scope(string Name, string? Account, bool All = false) { public override string ToString() => Name; }
    private sealed record Facet(string Name, Guid? Group = null, string? Category = null, string Color = "")
    {
        public override string ToString() => Name;
    }

    private readonly AddressBookAccess _access = PlatformServices.AddressBook;
    private readonly IReadOnlyList<AccountConfig> _accounts;
    private readonly Func<MailContact[], bool>? _compose;
    private readonly bool _restricted;
    private readonly string? _senderAccount;
    private readonly ComboBox _scope = new() { MinWidth = 175, ToolTip = "Gemeinsame, kontobezogene oder alle Adressbücher anzeigen." };
    private readonly TextBox _search = new() { MinWidth = 160, MaxLength = 256, Padding = new(6, 3, 6, 3), ToolTip = "Nach Name, Firma, Kategorie oder E-Mail-Adresse suchen." };
    private readonly ListBox _groups = new() { MaxHeight = 120, ToolTip = "Auf eine Gruppe oder einen Verteiler einschränken." };
    private readonly ListBox _categories = new() { MaxHeight = 95, ToolTip = "Kontakte einer Kategorie anzeigen." };
    private readonly Expander _groupPane = new() { Header = "Gruppen und Verteiler", ToolTip = "Die eigenen Gruppen und Verteiler ein- oder ausklappen." };
    private readonly Expander _categoryPane = new() { Header = "Kategorien", ToolTip = "Kategorien ein- oder ausklappen." };
    private readonly CheckBox _favorites = new() { Content = "Nur Favoriten", Margin = new(0, 0, 0, 8), ToolTip = "Nur als Favorit markierte Kontakte anzeigen." };
    private readonly TextBlock _status = ComposeUi.Text("", 12);
    private readonly TextBlock _details = ComposeUi.Text("", 12);
    private readonly Image _photo = new() { Width = 62, Height = 62, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _initials = ComposeUi.Text("", 23, true);
    private readonly DataGrid _list = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Extended,
        EnableRowVirtualization = true, EnableColumnVirtualization = true, SelectionUnit = DataGridSelectionUnit.FullRow,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, ToolTip = "Kontakte mit Strg oder Umschalt mehrfach auswählen. Strg+A markiert die sichtbare Liste."
    };
    private readonly List<(Button Control, string Tooltip, Func<bool> Enabled, string Disabled)> _buttons = [];
    private AddressBookDocument _book = new();
    private ContactIndex _index = new([]);
    private bool _ready;
    private bool _saving;
    private bool _importing;
    private bool _refreshing;
    private bool _closing;
    private bool _allowClose;
    private MailContact[] Selected => _list.SelectedItems.Cast<MailContact>().ToArray();
    private Scope CurrentScope => _scope.SelectedItem as Scope ?? new("Gemeinsam", null);
    private Guid? GroupId => (_groups.SelectedItem as Facet)?.Group;

    internal AddressBookWindow(IReadOnlyList<AccountConfig> accounts, Func<MailContact[], bool>? compose, bool restricted = false,
        string? senderAccount = null, MailContact? create = null, Guid? open = null)
    {
        _accounts = accounts;
        _compose = compose;
        _restricted = restricted;
        _senderAccount = senderAccount;
        Title = "SaarOSS Adressbuch";
        MinWidth = 610;
        MinHeight = 415;
        Width = 980;
        Height = 670;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");

        var shell = new DockPanel { Margin = new(16) };
        var top = new StackPanel();
        top.Children.Add(ComposeUi.Text("SaarOSS Adressbuch", 23, true));
        top.Children.Add(ComposeUi.Text(restricted ? "Gemeinsame Kontakte und Kontakte des gewählten Absenderkontos" : "Gemeinsame und kontobezogene Kontakte auf diesem Gerät", 12));
        var lookup = new Grid { Margin = new(0, 5, 0, 5) };
        lookup.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        lookup.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        lookup.ColumnDefinitions.Add(new());
        lookup.Children.Add(_scope);
        var label = ComposeUi.Text("Kontakte suchen", 12, true);
        label.Margin = new(12, 0, 7, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        lookup.Children.Add(label);
        AutomationProperties.SetName(_scope, "Adressbuchbereich");
        AutomationProperties.SetName(_search, "Kontakte suchen");
        AutomationProperties.SetName(_list, "Kontaktliste");
        Grid.SetColumn(_search, 2);
        lookup.Children.Add(_search);
        top.Children.Add(lookup);
        var bar = new WrapPanel();
        top.Children.Add(bar);
        Add(bar, "Neu …", "Einen Kontakt im gewählten Adressbuch erstellen.", () => Edit(null), () => !_restricted || !CurrentScope.All);
        Add(bar, "Bearbeiten …", "Den ausgewählten Kontakt bearbeiten.", () => Edit(Selected.SingleOrDefault()), () => Selected.Length == 1);
        Add(bar, "Kopieren / verschieben …", "Die Auswahl nach Bestätigung in ein anderes Adressbuch übernehmen oder im selben Adressbuch duplizieren.",
            Transfer, () => Selected.Length > 0 && !_restricted);
        Add(bar, "Favorit umschalten", "Den Favoritenstatus eines oder mehrerer ausgewählter Kontakte ändern.", Favorite, () => Selected.Length > 0);
        Add(bar, "Entfernen …", "Markierte Kontakte nach Bestätigung aus dem lokalen Adressbuch entfernen.", Remove, () => Selected.Length > 0);
        Add(bar, restricted ? "Empfänger auswählen …" : "Nachricht verfassen …", "Adressen prüfen und nach Bestätigung zum Verfassen übernehmen.",
            () => Compose(Selected), () => _compose is not null && Selected.Any(contact => contact.Emails.Length > 0),
            _compose is null ? "Zum Verfassen braucht es ein aktives E-Mail-Konto." : "Wähle mindestens einen Kontakt mit E-Mail-Adresse aus.");
        Add(bar, "Alle sichtbaren auswählen", "Alle Kontakte des aktuellen Such- und Filterergebnisses markieren.", () => _list.SelectAll(), () => _list.Items.Count > 0);
        DockPanel.SetDock(top, Dock.Top);
        shell.Children.Add(top);

        var bottom = new StackPanel();
        var extra = new WrapPanel();
        bottom.Children.Add(extra);
        Add(extra, "Doppelte suchen …", "Ähnliche Einträge auch in anderen Adressbüchern nachsehen.", FindDuplicates, () => !_restricted && Selected.Length == 1);
        Add(extra, "Zusammenführen …", "Für zwei ausgewählte Kontakte im gleichen Adressbuch die zu übernehmenden Werte festlegen.", Merge,
            () => Selected is [var first, var second] && first.AccountId == second.AccountId);
        Add(extra, "Importieren …", "Eine lokale VCF- oder CSV-Datei in einer Vorschau prüfen.", Import, () => true, "Warte, bis das lokale Adressbuch geladen ist.");
        Add(extra, "Exportieren …", "Kontakte gemäß Auswahl, Gruppe oder Adressbuch in eine neue lokale Datei exportieren.", Export, () => ScopedContacts().Any(), "Im gewählten Adressbuch gibt es noch keine Kontakte zum Exportieren.");
        Add(extra, "OpenPGP-Schlüssel …", "Zum ausgewählten Kontakt gehörende öffentliche Schlüssel und Fingerabdrücke ansehen.",
            async () => await OpenPgpDesktop.OpenAsync(this, email: Selected is [var contact] ? string.Join(";", contact.Emails) : null),
            () => Selected is [{ Emails.Length: > 0 }], "Wähle einen Kontakt mit E-Mail-Adresse.");
        var close = ComposeUi.Button("Schließen", "Das Adressbuch schließen.", Close);
        close.IsCancel = true;
        extra.Children.Add(close);
        bottom.Children.Add(_status);
        DockPanel.SetDock(bottom, Dock.Bottom);
        shell.Children.Add(bottom);
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new() { Width = new(162), MinWidth = 120 });
        columns.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 240 });
        columns.ColumnDefinitions.Add(new() { Width = new(235), MinWidth = 150 });
        var nav = new StackPanel { Margin = new(0, 8, 8, 0) };
        nav.Children.Add(_favorites);
        var groupText = new FrameworkElementFactory(typeof(TextBlock));
        groupText.SetBinding(TextBlock.TextProperty, new Binding(nameof(Facet.Name)));
        groupText.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Facet.Color)));
        groupText.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        _groups.ItemTemplate = new DataTemplate { VisualTree = groupText };
        ScrollViewer.SetHorizontalScrollBarVisibility(_groups, ScrollBarVisibility.Disabled);
        _groupPane.Content = _groups;
        _categoryPane.Content = _categories;
        nav.Children.Add(_groupPane);
        nav.Children.Add(_categoryPane);
        Add(nav, "Gruppe anlegen …", "Eine Gruppe oder Verteilerliste im gewählten Adressbuch erstellen.", () => EditGroup(null), () => !CurrentScope.All, "Wähle zuerst ein konkretes Adressbuch für die Gruppe.");
        Add(nav, "Gruppe bearbeiten …", "Name, Farbe und Verwendung der ausgewählten Gruppe ändern.", () => EditGroup(GroupId), () => GroupId.HasValue, "Wähle eine Gruppe in der linken Leiste.");
        Add(nav, "Gruppe entfernen …", "Die Gruppenzuordnung entfernen. Die Kontakte werden behalten.", RemoveGroup, () => GroupId.HasValue, "Wähle eine Gruppe in der linken Leiste.");
        Add(nav, "Zur Gruppe hinzufügen", "Ausgewählte Kontakte aus dem Adressbuch der Gruppe zuordnen.", AssignGroup,
            () => Selected is [var item, ..] && Selected.All(contact => contact.AccountId == item.AccountId) && _book.Groups.Any(group => group.AccountId == item.AccountId));
        Add(nav, "Verteiler verwenden …", "Die Empfänger der gewählten Verteilerliste einzeln prüfen.", () =>
            Compose(ScopedContacts().Where(contact => contact.GroupIds.Contains(GroupId!.Value)).ToArray()),
            () => _compose is not null && CurrentGroup()?.Distribution == true && ScopedContacts().Any(contact =>
                contact.GroupIds.Contains(GroupId!.Value) && contact.Emails.Length > 0),
            _compose is null ? "Zum Verfassen braucht es ein aktives E-Mail-Konto." : "Wähle einen Verteiler mit mindestens einem Kontakt mit E-Mail-Adresse.");
        columns.Children.Add(new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        AddColumn("Name", nameof(MailContact.Name), 1.25);
        AddColumn("E-Mail-Adresse", nameof(MailContact.MainEmail), 1.35);
        AddColumn("Firma", nameof(MailContact.Company), 0.8);
        Grid.SetColumn(_list, 1);
        columns.Children.Add(_list);
        var info = new StackPanel { Margin = new(10, 4, 0, 0) };
        info.Children.Add(_photo);
        info.Children.Add(_initials);
        info.Children.Add(_details);
        var details = new ScrollViewer { Content = info, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(details, 2);
        columns.Children.Add(details);
        shell.Children.Add(columns);
        Content = shell;

        _scope.SelectionChanged += (_, _) => RefreshFacets();
        _favorites.Click += (_, _) => Refresh();
        _groups.SelectionChanged += (_, _) => Refresh();
        _categories.SelectionChanged += (_, _) => Refresh();
        var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        delay.Tick += (_, _) => { delay.Stop(); Refresh(); };
        _search.TextChanged += (_, _) => { delay.Stop(); delay.Start(); };
        _list.SelectionChanged += (_, _) => UpdateActions();
        _list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_list, source) is DataGridRow &&
                Selected is [var contact] && !_saving) Edit(contact);
        };
        var menu = new ContextMenu();
        _list.ContextMenu = menu;
        _list.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_list, source) is DataGridRow row && !row.IsSelected)
                _list.SelectedItem = row.Item;
        };
        _list.ContextMenuOpening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var button in bar.Children.OfType<Button>().Concat(extra.Children.OfType<Button>()).Where(button => button != close))
                menu.Items.Add(LocalContextMenu.Action((string)button.Content, (string)button.ToolTip,
                    () => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)), button.IsEnabled));
        };
        Closing += SaveView;
        Closed += (_, _) => delay.Stop();
        Loaded += async (_, _) =>
        {
            try
            {
                _book = await _access.ReadAsync();
                if (_closing || !IsVisible) return;
                _index = _access.Index;
                Width = Math.Min(_book.Preferences.Width, SystemParameters.WorkArea.Width);
                Height = Math.Min(_book.Preferences.Height, SystemParameters.WorkArea.Height);
                _groupPane.IsExpanded = _book.Preferences.GroupsExpanded;
                _categoryPane.IsExpanded = _book.Preferences.CategoriesExpanded;
                _ready = true;
                var scopes = Scopes().ToArray();
                _scope.ItemsSource = scopes;
                var linkedContact = create ?? _book.Contacts.FirstOrDefault(contact => contact.Id == open);
                var remembered = _book.Preferences.LastScope;
                var selectedScope = linkedContact is not null ? scopes.FirstOrDefault(scope => !scope.All && scope.Account == linkedContact.AccountId) :
                    !_restricted && remembered is not null ? scopes.FirstOrDefault(scope => scope.All ? remembered == AddressBookPreferences.AllBooks : (scope.Account ?? "") == remembered) : null;
                _scope.SelectedItem = selectedScope ?? (!_restricted && _accounts.Count == 0 && !_book.Contacts.Any(contact => contact.AccountId is not null)
                    ? scopes.First(scope => !scope.All && scope.Account is null) : scopes.First());
                if (open is { } id && _list.Items.Cast<MailContact>().FirstOrDefault(contact => contact.Id == id) is { } existing)
                { _list.SelectedItem = existing; _list.ScrollIntoView(existing); }
                if (create is not null) Edit(null, create);
                else _search.Focus();
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                _status.Text = "Das geschützte Adressbuch konnte nicht gelesen werden. Der vorhandene Datenbestand bleibt erhalten.";
                _details.Text = "Das Adressbuch ist gerade nicht verfügbar.";
            }
        };
        UpdateActions();
    }

    private IEnumerable<Scope> Scopes(bool destinations = false)
    {
        if (!destinations) yield return new(_restricted ? "Für dieses Konto verfügbar" : "Alle Adressbücher", null, true);
        yield return new("Gemeinsames Adressbuch", null);
        foreach (var account in _accounts.Where(account => !_restricted || account.Id == _senderAccount))
            yield return new($"{account.DisplayName} · {account.Email}".TrimStart(' ', '·'), account.Id);
        if (_restricted || destinations) yield break;
        foreach (var id in _book.Contacts.Select(contact => contact.AccountId).Concat(_book.Groups.Select(group => group.AccountId))
            .OfType<string>().Distinct().Where(id => !_accounts.Any(account => account.Id == id)))
            yield return new($"Ehemaliges Konto · {id[..Math.Min(8, id.Length)]}", id);
    }

    private string ScopeName(string? account) => Scopes().FirstOrDefault(scope => !scope.All && scope.Account == account)?.Name ?? "Ehemaliges Konto";

    private IEnumerable<MailContact> ScopedContacts() => _book.Contacts.Where(contact =>
        CurrentScope.All ? !_restricted || AddressBookRules.VisibleInAccount(contact.AccountId, _senderAccount) : contact.AccountId == CurrentScope.Account);

    private ContactGroup? CurrentGroup() => _book.Groups.FirstOrDefault(group => group.Id == GroupId);
    private void AddColumn(string caption, string property, double width) => _list.Columns.Add(new DataGridTextColumn
    {
        Header = caption, Binding = new Binding(property), Width = new DataGridLength(width, DataGridLengthUnitType.Star),
        ElementStyle = new Style(typeof(TextBlock))
        {
            Setters = { new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis),
                new Setter(FrameworkElement.ToolTipProperty, new Binding(property)), new Setter(FrameworkElement.MarginProperty, new Thickness(4, 3, 4, 3)) }
        }
    });

    private void Add(Panel bar, string text, string tooltip, Action action, Func<bool> enabled,
        string disabled = "Die Aktion ist für die aktuelle Auswahl nicht verfügbar. Prüfe die Anzahl der markierten Kontakte und das gewählte Adressbuch.")
    {
        var control = ComposeUi.Button(text, tooltip, action);
        control.Margin = new(0, 1, 4, 3);
        bar.Children.Add(control);
        _buttons.Add((control, tooltip, enabled, disabled));
    }

    private void RefreshFacets()
    {
        if (!_ready) return;
        var group = GroupId;
        var category = (_categories.SelectedItem as Facet)?.Category;
        _refreshing = true;
        var groups = new[] { new Facet("Alle Gruppen", Color: "Ink") }.Concat(_book.Groups.Where(group => CurrentScope.All || group.AccountId == CurrentScope.Account)
            .Where(group => !_restricted || AddressBookRules.VisibleInAccount(group.AccountId, _senderAccount))
            .OrderBy(group => group.Name).Select(group => new Facet(group.Name + (group.Distribution ? " (Verteiler)" : ""), group.Id, Color: group.Color.Length > 0 ? group.Color : "Ink"))).ToArray();
        _groups.ItemsSource = groups;
        _groups.SelectedItem = groups.FirstOrDefault(item => item.Group == group) ?? groups[0];
        var categories = new[] { new Facet("Alle Kategorien") }.Concat(ScopedContacts().SelectMany(contact => contact.Categories)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Order().Select(name => new Facet(name, Category: name))).ToArray();
        _categories.ItemsSource = categories;
        _categories.SelectedItem = categories.FirstOrDefault(item => item.Category == category) ?? categories[0];
        _refreshing = false;
        Refresh();
    }

    private void Refresh()
    {
        if (!_ready || _refreshing) return;
        var selected = Selected.Select(contact => contact.Id).ToHashSet();
        var result = _index.Search(_search.Text, null, allScopes: true, GroupId, (_categories.SelectedItem as Facet)?.Category, _favorites.IsChecked == true)
            .Where(contact => CurrentScope.All ? !_restricted || AddressBookRules.VisibleInAccount(contact.AccountId, _senderAccount) : contact.AccountId == CurrentScope.Account).ToArray();
        _refreshing = true;
        _list.ItemsSource = result;
        foreach (var contact in result.Where(contact => selected.Contains(contact.Id))) _list.SelectedItems.Add(contact);
        _refreshing = false;
        UpdateActions();
    }

    private void UpdateActions(bool updateCount = true)
    {
        if (_refreshing) return;
        var chosen = Selected;
        if (_ready && !_saving && !_importing && updateCount) _status.Text = $"{_list.Items.Count:N0} sichtbar · {chosen.Length:N0} ausgewählt";
        foreach (var (button, tooltip, enabled, disabled) in _buttons)
        {
            button.IsEnabled = _ready && !_saving && !_importing && enabled();
            button.ToolTip = button.IsEnabled ? tooltip : _saving || _importing ? "Warte, bis der laufende Vorgang abgeschlossen ist." :
                !_ready ? "Das Adressbuch ist noch nicht verfügbar." : disabled;
        }
        if (chosen is [var item])
        {
            _photo.Source = ContactPhotoAdapter.Display(item.Photo);
            _photo.Visibility = _photo.Source is null ? Visibility.Collapsed : Visibility.Visible;
            _initials.Text = _photo.Source is null ? string.Concat(item.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2).Select(part => StringInfoInitial(part))).ToUpperInvariant() : "";
            _details.Text = string.Join("\n", new[] { item.Name, ScopeName(item.AccountId), item.Favorite ? "★ Favorit" : "",
                item.Title, item.Company, item.Department, item.JobTitle, string.Join("\n", item.Emails.Select(email => email == item.MainEmail ? email + " (bevorzugt)" : email)),
                item.PrivatePhone, item.BusinessPhone, item.Mobile, string.Join("\n", item.PostalAddresses.Select(address => address.ToString())),
                item.Website, item.Birthday?.ToString("dd.MM.yyyy") ?? "", string.Join(", ", item.Categories), item.Notes,
                $"Erstellt: {item.Created.ToLocalTime():dd.MM.yyyy HH:mm}", $"Geändert: {item.Modified.ToLocalTime():dd.MM.yyyy HH:mm}" }.Where(text => text.Length > 0));
        }
        else
        {
            _photo.Source = null;
            _photo.Visibility = Visibility.Collapsed;
            _initials.Text = "";
            _details.Text = chosen.Length > 0 ? "Mehrere Kontakte ausgewählt." : !_ready ? "Das Adressbuch wird geladen." :
                _list.Items.Count > 0 ? "Wähle einen Kontakt, um die Angaben anzuzeigen." : ScopedContacts().Any() ?
                "Keine Kontakte passen zur Suche oder zu den gewählten Filtern." : !CurrentScope.All && CurrentScope.Account is null ?
                "Das gemeinsame Adressbuch ist leer. Lege einen Kontakt an oder importiere eine Datei. Dafür brauchst du kein E-Mail-Konto." :
                "In diesem Bereich gibt es noch keine Kontakte. Lege einen Kontakt an oder importiere eine Datei.";
        }
    }

    private static string StringInfoInitial(string value) => System.Globalization.StringInfo.GetNextTextElement(value);

    private async Task<bool> SaveAsync(AddressBookDocument update)
    {
        if (!_ready || _saving) return false;
        _saving = true;
        UpdateActions();
        string? error = null;
        try
        {
            _book = await _access.SaveAsync(update);
            _index = _access.Index;
            RefreshFacets();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { error = ex is InvalidDataException ? ex.Message : "Das Adressbuch konnte nicht gespeichert werden. Die letzte gespeicherte Fassung bleibt erhalten."; return false; }
        finally { _saving = false; UpdateActions(); if (error is not null) _status.Text = error; }
    }

    private async void SaveView(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_saving || _importing) { e.Cancel = true; return; }
        if (!_ready) return;
        var lastScope = _restricted ? _book.Preferences.LastScope : CurrentScope.All ? AddressBookPreferences.AllBooks : CurrentScope.Account ?? "";
        var preferences = new AddressBookPreferences(Math.Clamp(ActualWidth, 560, 4000), Math.Clamp(ActualHeight, 380, 3000), _groupPane.IsExpanded, _categoryPane.IsExpanded)
        { LastScope = lastScope };
        if (preferences == _book.Preferences) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        await SaveAsync(_book with { Preferences = preferences });
        _allowClose = true;
        Close();
    }

    private bool Confirm(string title, string words) =>
        MessageBox.Show(this, words, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Compose(MailContact[] contacts)
    {
        if (_compose?.Invoke(contacts) == true && _restricted) Close();
    }
}

