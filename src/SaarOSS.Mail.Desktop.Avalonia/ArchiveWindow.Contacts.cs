// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private AddressBookAccess _contacts = null!;

    private void AddContactTools()
    {
        _contacts = new(new ProtectedContactStore(Path.Combine(_profile.Data, "adressbuch"), ComposeProtection.ForContacts(_profile)));
        _from.Focusable = _to.Focusable = true;
        SetContext(_from, ReaderContacts(false));
        SetContext(_to, ReaderContacts(true));
    }

    private async Task OpenContactsAsync(Window owner, MailContact? preset = null, Guid? selected = null)
    {
        try { await new ContactBookWindow(this, await _contacts.ReadAsync()).ShowAsync(owner, preset, selected); }
        catch (Exception error) when (ComposeProblem(error))
        { await ComposeMessageAsync(owner, "Adressbuch", "Das geschützte Adressbuch ist derzeit nicht verfügbar. Prüfe den lokalen Speicher und die Schlüsselverwaltung."); }
    }

    private sealed record ContactScope(string? Account, string Label, bool All = false)
    {
        public string Key => All ? AddressBookPreferences.AllBooks : Account ?? "";
        public override string ToString() => Label;
    }

    private sealed record ContactFilter<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private ContactScope[] ContactScopes() => [new(null, "Gemeinsames Adressbuch"),
        .. _liveAccounts.Select(account => new ContactScope(account.Id, account.DisplayName + " · " + account.Email))];

    private string ContactScopeName(string? account) => ContactScopes().FirstOrDefault(scope => scope.Account == account)?.Label ?? "Nicht zugeordnetes Konto";

    private static CheckBox ContactCheck(string label, string help, bool initial = false)
    {
        var box = new CheckBox { Content = label, IsChecked = initial };
        Configure(box, label, help);
        return box;
    }

    private sealed partial class ContactBookWindow
    {
        private const double DefaultNavigationWidth = 240;
        private const double MinimumNavigationWidth = 155;
        private const double MaximumNavigationWidth = 330;
        private readonly ArchiveWindow _host;
        private readonly Window _window;
        private readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple };
        private readonly TextBox _search = new() { PlaceholderText = "Nach Name, Firma oder Adresse suchen", MaxLength = 256 };
        private readonly ComboBox _scope = new();
        private readonly ListBox _groups = new(), _categories = new();
        private readonly CheckBox _favorite = ContactCheck("Nur Favoriten", "Nur als Favorit gekennzeichnete Kontakte anzeigen.");
        private readonly TextBlock _info = Text("", 12, "Info", wrap: true);
        private readonly TextBlock _selectionCount = Text("", 12, "Muted", wrap: true);
        private readonly TextBlock _empty = Text("In dieser Ansicht sind keine Kontakte vorhanden.", 13, "Muted", wrap: true);
        private readonly StackPanel _details = new() { Spacing = 5 };
        private readonly Expander _groupsPanel, _categoriesPanel;
        private readonly Grid _contactArea;
        private double _navigationWidth;
        private bool _navigationCollapsed;
        private readonly List<(Control Control, Func<bool> Available, string Label, string Help)> _actions = [];
        private AddressBookDocument _book;
        private ContactIndex _index;
        private MailContact[] _visibleContacts = [];
        private HashSet<Guid> _visibleIds = [];
        private Guid? _selectionAnchor;
        private Bitmap? _photo;
        private bool _refreshing, _busy, _changingSelection;

        private ContactScope Scope => (ContactScope?)_scope.SelectedItem ?? new(null, "Gemeinsames Adressbuch");
        private MailContact[] Selected { get; set; } = [];
        private string? Target => Scope.Account;
        private ContactGroup? GroupSelection => (_groups.SelectedItem as ContactFilter<ContactGroup?>)?.Value;

        internal ContactBookWindow(ArchiveWindow host, AddressBookDocument book)
        {
            _host = host;
            _book = book;
            _index = host._contacts.Index;
            _window = host.ComposeDialog("SaarOSS Mail · Adressbuch", book.Preferences.Width, book.Preferences.Height);
            _window.MinWidth = 650;
            _window.MinHeight = 440;
            Configure(_search, "Kontakte durchsuchen", "Lokal nach Name, Firma oder E-Mail-Adresse filtern.");
            Configure(_scope, "Adressbuch wählen", "Gemeinsame und kontobezogene Adressbücher getrennt anzeigen.");
            Configure(_list, "Kontaktliste", "Strg-Klick, Umschalt-Klick, Strg+A oder Kontrollkästchen zur Mehrfachauswahl verwenden.");
            Configure(_groups, "Gruppen filtern", "Kontaktgruppe oder Verteiler zur Anzeige auswählen.");
            Configure(_categories, "Kategorien filtern", "Kontakte nach Kategorie filtern.");
            Configure(_selectionCount, "Kontaktauswahl", "Anzahl sichtbarer und ausgewählter Kontakte.");
            ContactScope[] scopes = [new(null, "Alle Adressbücher", All: true), .. host.ContactScopes()];
            _scope.ItemsSource = scopes;
            var scopeTemplate = new FuncDataTemplate<ContactScope>((item, _) => NavigationLabel(item?.Label ?? ""));
            _scope.ItemTemplate = _scope.SelectionBoxItemTemplate = scopeTemplate;
            _scope.HorizontalAlignment = HorizontalAlignment.Stretch;
            _scope.SelectedItem = scopes.FirstOrDefault(item => item.Key == book.Preferences.LastScope) ?? scopes[1];
            _groupsPanel = Section("Gruppen und Verteiler", _groups);
            _groupsPanel.IsExpanded = book.Preferences.GroupsExpanded;
            _categoriesPanel = Section("Kategorien", _categories);
            _categoriesPanel.IsExpanded = book.Preferences.CategoriesExpanded;
            _groupsPanel.Header = NavigationLabel("Gruppen und Verteiler");
            _categoriesPanel.Header = NavigationLabel("Kategorien");
            ToolTip.SetTip(_groupsPanel, "Gruppen und Verteiler");
            ToolTip.SetTip(_categoriesPanel, "Kategorien");
            _groups.ItemTemplate = new FuncDataTemplate<ContactFilter<ContactGroup?>>((item, _) => NavigationLabel(item?.Label ?? ""));
            _categories.ItemTemplate = new FuncDataTemplate<ContactFilter<string?>>((item, _) => NavigationLabel(item?.Label ?? ""));
            foreach (var filter in new[] { _groups, _categories })
            {
                filter.MaxHeight = 90;
                ScrollViewer.SetHorizontalScrollBarVisibility(filter, ScrollBarVisibility.Disabled);
            }
            _list.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
            {
                Setters = { new Setter(ListBoxItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
            });
            _list.ItemTemplate = new FuncDataTemplate<MailContact>((item, _) =>
            {
                if (item is null) return new Border();
                var check = ContactCheck("Kontakt markieren", "Diesen Kontakt für Mehrfachaktionen markieren.");
                check.Content = null;
                check.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(ListBoxItem.IsSelected))
                { RelativeSource = new(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) }, Mode = BindingMode.OneWay });
                check.Click += (_, e) =>
                {
                    if (!_visibleIds.Contains(item.Id)) return;
                    SelectContact(item, KeyModifiers.Control);
                    e.Handled = true;
                };
                var label = new StackPanel { Children = { Text((item.Favorite ? "★ " : "") + item.Name), Text(item.MainEmail, 11, "Muted") } };
                ToolTip.SetTip(label, item.Name + Environment.NewLine + item.MainEmail);
                var row = new Grid { Background = Brushes.Transparent, ColumnDefinitions = new("Auto,*"), Children = { check, label } };
                Grid.SetColumn(label, 1);
                return row;
            });
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            _list.SelectionChanged += (_, _) => { if (!_changingSelection) SelectionUpdated(); };
            _list.AddHandler(InputElement.PointerPressedEvent, ContactPointerPressed, RoutingStrategies.Tunnel);
            _list.AddHandler(InputElement.KeyDownEvent, ContactKeyDown, RoutingStrategies.Tunnel);
            _list.DoubleTapped += async (_, _) => { if (Selected is [var item]) await ContactOperationAsync(() => EditAsync(item)); };
            _search.TextChanged += (_, _) => Filter();
            _scope.SelectionChanged += (_, _) => RefreshFilters();
            _groups.SelectionChanged += (_, _) => Filter();
            _categories.SelectionChanged += (_, _) => Filter();
            _favorite.IsCheckedChanged += (_, _) => Filter();

            var commands = ComposeBar(
                Command("Neuer Kontakt …", "Einen Kontakt lokal anlegen.", () => EditAsync()),
                Command("Importieren …", "CSV- oder vCard-Datei mit Vorschau importieren.", ImportAsync),
                Command("Gruppe anlegen …", "Eine Kontaktgruppe im Zieladressbuch anlegen.", () => EditGroupAsync(null)),
                Command("Bearbeiten …", "Den ausgewählten Kontakt bearbeiten.", () => EditAsync(Selected.Single()), () => Selected.Length == 1),
                Command("Exportieren …", "Kontakte, Gruppen und Adressbücher exportieren.", ExportAsync, () => _book.Contacts.Length > 0),
                Command("Sicherung …", "Kontakte verschlüsselt sichern oder wiederherstellen.", BackupAsync));
            SetContext(_list, new ContextMenu { Items =
            {
                Context("Bearbeiten …", () => EditAsync(Selected.Single()), () => Selected.Length == 1),
                Context("Kopieren …", () => TransferAsync(false)), Context("Verschieben …", () => TransferAsync(true)),
                Context("Entfernen …", RemoveAsync), Context("Favoriten ändern", FavoriteAsync),
                Context("Gruppe zuordnen …", AssignGroupAsync, () => Selected.Length > 0 &&
                    Selected.All(item => item.AccountId == Selected[0].AccountId) && _book.Groups.Any(group => group.AccountId == Selected[0].AccountId)),
                Context("Dubletten suchen …", FindDuplicatesAsync, () => Selected.Length == 1),
                Context("Zusammenführen …", () => MergeAsync(Selected[0], Selected[1]),
                    () => Selected is [var first, var second] && first.AccountId == second.AccountId),
                Context("Auswahl exportieren …", ExportAsync)
            } });
            SetContext(_groups, new ContextMenu { Items =
            {
                Context("Gruppe bearbeiten …", () => EditGroupAsync(GroupSelection), () => GroupSelection is not null),
                Context("Gruppe entfernen …", RemoveGroupAsync, () => GroupSelection is not null)
            } });
            SelectContextRow(_groups);
            var navigation = new StackPanel { Spacing = 6, Children = { Text("Adressbücher", 14), _scope, _favorite, _groupsPanel, _categoriesPanel } };
            var left = Panel(navigation);
            left.SizeChanged += (_, args) =>
            {
                var height = Math.Clamp((args.NewSize.Height - 220) / 2, 50, 180);
                _groups.MaxHeight = _categories.MaxHeight = height;
            };
            var leftSplit = Splitter(GridResizeDirection.Columns, "Breite der Adressbuchnavigation ändern.");
            _empty.Margin = new Thickness(10);
            _empty.VerticalAlignment = VerticalAlignment.Center;
            _empty.HorizontalAlignment = HorizontalAlignment.Center;
            _empty.IsHitTestVisible = false;
            var contactList = new Grid { Children = { _list, _empty } };
            _contactArea = new Grid { ColumnDefinitions = new("240,5,1.15*,5,*"), Children = { left, leftSplit,
                Panel(StackGrid("Auto,*,Auto", _search, contactList, _selectionCount)), Splitter(GridResizeDirection.Columns, "Breite von Kontaktliste und Details ändern."),
                Panel(ComposeScroll(_details)) } };
            _navigationWidth = book.Preferences.NavigationWidth > 0 ?
                Math.Clamp(book.Preferences.NavigationWidth, MinimumNavigationWidth, MaximumNavigationWidth) : DefaultNavigationWidth;
            _navigationCollapsed = book.Preferences.NavigationCollapsed;
            _contactArea.ColumnDefinitions[4].Width = new GridLength(book.Preferences.DetailRatio > 0 ? Math.Clamp(book.Preferences.DetailRatio, .4, 3) : 1, GridUnitType.Star);
            for (var index = 1; index < _contactArea.Children.Count; index++) Grid.SetColumn(_contactArea.Children[index], index);
            void SetNavigation()
            {
                left.IsVisible = leftSplit.IsVisible = !_navigationCollapsed;
                var column = _contactArea.ColumnDefinitions[0];
                column.MinWidth = _navigationCollapsed ? 0 : MinimumNavigationWidth;
                column.MaxWidth = _navigationCollapsed ? 0 : MaximumNavigationWidth;
                column.Width = new GridLength(_navigationCollapsed ? 0 : _navigationWidth);
                _contactArea.ColumnDefinitions[1].Width = new GridLength(_navigationCollapsed ? 0 : 5);
            }
            SetNavigation();
            var fold = Button("Navigation ein-/ausblenden", "Adressbücher und Filter ein- oder ausblenden.", () => Run(() =>
            {
                if (!_navigationCollapsed)
                    _navigationWidth = Math.Clamp(_contactArea.ColumnDefinitions[0].ActualWidth, MinimumNavigationWidth, MaximumNavigationWidth);
                _navigationCollapsed = !_navigationCollapsed;
                SetNavigation();
            }));
            _window.Content = StackGrid("Auto,*,Auto", commands, _contactArea, ComposeBar(fold, _info, CloseDialog(_window)));
            ((Control)_window.Content).Margin = new Thickness(12);
            _window.Closing += (_, e) => { if (_busy) e.Cancel = true; };
            RefreshFilters();
        }

        internal async Task ShowAsync(Window owner, MailContact? preset, Guid? selected)
        {
            if (selected is { } id && _book.Contacts.SingleOrDefault(item => item.Id == id) is { } contact)
            {
                var scopes = (ContactScope[])_scope.ItemsSource!;
                _scope.SelectedItem = scopes.FirstOrDefault(scope => scope.Account == contact.AccountId && !scope.All) ?? scopes[0];
                _list.SelectedItem = contact;
            }
            if (preset is not null) _window.Opened += async (_, _) => await ContactOperationAsync(() => EditAsync(preset: preset));
            try
            {
                await _window.ShowDialog(owner);
                var view = new AddressBookPreferences(Math.Clamp(_window.Width, 560, 4000), Math.Clamp(_window.Height, 380, 3000),
                    _groupsPanel.IsExpanded, _categoriesPanel.IsExpanded)
                {
                    LastScope = Scope.Key, NavigationCollapsed = _navigationCollapsed,
                    NavigationWidth = _navigationCollapsed ? _navigationWidth :
                        Math.Clamp(_contactArea.ColumnDefinitions[0].ActualWidth, MinimumNavigationWidth, MaximumNavigationWidth),
                    DetailRatio = Math.Clamp(_contactArea.ColumnDefinitions[4].ActualWidth /
                        Math.Max(1, _contactArea.ColumnDefinitions[2].ActualWidth), .4, 3)
                };
                if (!_busy && view != _book.Preferences) await _host._contacts.SaveAsync(_book with { Preferences = view });
            }
            finally { _photo?.Dispose(); }
        }

        private Button Command(string label, string help, Func<Task> command, Func<bool>? available = null)
        {
            var button = Button(label, help, () => ContactOperationAsync(command));
            _actions.Add((button, available ?? (() => true), label, help));
            return button;
        }

        private MenuItem Context(string label, Func<Task> command, Func<bool>? available = null)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await ContactOperationAsync(command);
            _actions.Add((item, available ?? (() => Selected.Length > 0), label, "Aktion auf die sichtbare Auswahl anwenden."));
            return item;
        }

        private async Task ContactOperationAsync(Func<Task> operation)
        {
            if (_busy) return;
            _busy = true;
            RefreshActions();
            try { await operation(); }
            catch (Exception error) when (ComposeProblem(error))
            {
                _info.Text = error is InvalidDataException ? error.Message :
                    "Die Aktion konnte nicht abgeschlossen werden. Prüfe Datei, Speicher und Schlüsselverwaltung.";
            }
            finally { _busy = false; RefreshActions(); }
        }

        private void RefreshActions()
        {
            foreach (var (control, condition, label, help) in _actions)
            {
                control.IsEnabled = !_busy && condition();
                Configure(control, label, control.IsEnabled ? help : _busy ? "Warte, bis die laufende Aktion abgeschlossen ist." :
                    "Wähle passende Kontakte oder eine Gruppe aus.");
            }
        }

        private void RefreshFilters()
        {
            if (_refreshing) return;
            var groupId = GroupSelection?.Id;
            var category = (_categories.SelectedItem as ContactFilter<string?>)?.Value;
            _refreshing = true;
            var groups = _book.Groups.Where(group => Scope.All || group.AccountId == Target).OrderBy(group => group.Name)
                .Select(group => new ContactFilter<ContactGroup?>(group, group.Name + (group.Distribution ? " · Verteiler" : ""))).Prepend(new(null, "Alle Gruppen")).ToArray();
            _groups.ItemsSource = groups;
            _groups.SelectedItem = groups.FirstOrDefault(item => item.Value?.Id == groupId) ?? groups[0];
            var categories = _book.Contacts.Where(item => Scope.All || item.AccountId == Target).SelectMany(item => item.Categories)
                .Distinct(StringComparer.CurrentCultureIgnoreCase).Order().Select(name => new ContactFilter<string?>(name, name))
                .Prepend(new(null, "Alle Kategorien")).ToArray();
            _categories.ItemsSource = categories;
            _categories.SelectedItem = categories.FirstOrDefault(item => item.Value == category) ?? categories[0];
            _refreshing = false;
            Filter();
        }

        private void Filter()
        {
            if (_refreshing) return;
            var selection = Selected.Select(item => item.Id).ToHashSet();
            var items = _index.Search(_search.Text ?? "", Target, Scope.All, GroupSelection?.Id,
                (_categories.SelectedItem as ContactFilter<string?>)?.Value, _favorite.IsChecked == true)
                .Where(item => Scope.All || item.AccountId == Target).ToArray();
            ChangeSelection(() =>
            {
                _visibleContacts = items;
                _visibleIds = items.Select(item => item.Id).ToHashSet();
                if (_selectionAnchor is { } anchor && !_visibleIds.Contains(anchor)) _selectionAnchor = null;
                _list.Selection.Clear();
                _list.ItemsSource = items;
                for (var index = 0; index < items.Length; index++)
                    if (selection.Contains(items[index].Id)) _list.Selection.Select(index);
            });
            _empty.IsVisible = items.Length == 0;
            _info.Text = items.Length == 0 ? "Keine Kontakte in dieser Ansicht. Du kannst einen Kontakt oder eine Gruppe anlegen und Kontakte importieren."
                : "";
        }

        private static TextBlock NavigationLabel(string label)
        {
            var text = Text(label, wrap: true);
            ToolTip.SetTip(text, label);
            return text;
        }

        private void ContactPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Source is not Visual source ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: MailContact contact } row ||
                !_visibleIds.Contains(contact.Id)) return;
            var properties = e.GetCurrentPoint(_list).Properties;
            if (properties.IsRightButtonPressed)
            {
                if (!Selected.Any(item => item.Id == contact.Id)) SelectContact(contact, KeyModifiers.None);
                e.Handled = true;
            }
            else if (properties.IsLeftButtonPressed && source.FindAncestorOfType<CheckBox>(includeSelf: true) is null)
            {
                row.Focus();
                SelectContact(contact, e.KeyModifiers);
                e.Handled = true;
            }
        }

        private void ContactKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key != Key.A || e.KeyModifiers != KeyModifiers.Control) return;
            ChangeSelection(_list.SelectAll);
            e.Handled = true;
        }

        private void SelectContact(MailContact contact, KeyModifiers modifiers)
        {
            var selection = _list.Selection;
            var end = Array.FindIndex(_visibleContacts, item => item.Id == contact.Id);
            if (end < 0) return;
            var keep = modifiers.HasFlag(KeyModifiers.Control);
            var range = modifiers.HasFlag(KeyModifiers.Shift);
            var wasSelected = selection.IsSelected(end);
            var currentAnchor = _selectionAnchor ?? (_list.SelectedItem as MailContact)?.Id ?? contact.Id;
            ChangeSelection(() =>
            {
                if (!keep) selection.Clear();
                if (range)
                {
                    var start = Array.FindIndex(_visibleContacts, item => item.Id == currentAnchor);
                    if (start < 0) start = end;
                    selection.SelectRange(Math.Min(start, end), Math.Max(start, end));
                    return;
                }
                _selectionAnchor = contact.Id;
                if (keep && wasSelected) selection.Deselect(end);
                else selection.Select(end);
            });
        }

        private void ChangeSelection(Action change)
        {
            _changingSelection = true;
            try { change(); }
            finally { _changingSelection = false; }
            SelectionUpdated();
        }

        private void SelectionUpdated()
        {
            Selected = _list.Selection.SelectedIndexes.Distinct()
                .Where(index => index >= 0 && index < _visibleContacts.Length).Select(index => _visibleContacts[index]).ToArray();
            _selectionCount.Text = $"{_visibleContacts.Length:N0} sichtbar · {Selected.Length:N0} ausgewählt";
            ShowDetails();
            RefreshActions();
        }

        private void ShowDetails()
        {
            _details.Children.Clear();
            _photo?.Dispose();
            _photo = null;
            if (Selected is not [var item])
            {
                _details.Children.Add(Text("Wähle einen Kontakt, um seine Details anzuzeigen.", wrap: true));
                return;
            }
            if (item.Photo is { } bytes)
            {
                try
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    _photo = new Bitmap(stream);
                    var image = new Image { Width = 96, Height = 96, Source = _photo, HorizontalAlignment = HorizontalAlignment.Left };
                    Configure(image, "Kontaktfoto", "Das lokal gespeicherte Kontaktfoto.");
                    _details.Children.Add(image);
                }
                catch (Exception error) when (ComposeProblem(error)) { _details.Children.Add(Text("Kontaktfoto kann nicht angezeigt werden.", wrap: true)); }
            }
            _details.Children.Add(Text(item.Name, 19, wrap: true));
            _details.Children.Add(Text(_host.ContactScopeName(item.AccountId), 12, "Muted", wrap: true));
            foreach (var (label, value) in ContactFields(item, _book.Groups))
                if (value.Length > 0) _details.Children.Add(Text(label + "\n" + value, wrap: true));
        }

        private async Task SaveAsync(AddressBookDocument update)
        {
            _book = await _host._contacts.SaveAsync(update);
            _index = _host._contacts.Index;
            RefreshFilters();
        }
    }
}
