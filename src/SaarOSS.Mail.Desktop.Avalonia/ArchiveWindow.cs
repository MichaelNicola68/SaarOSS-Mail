// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow : Window
{
    private readonly DesktopProfile _profile;
    private UiLayoutSettings _layout;
    private readonly Grid _workspace = new() { ColumnDefinitions = new("270,6,*") };
    private readonly Grid _main = new();
    private readonly ListBox _messages = new() { SelectionMode = SelectionMode.Single, MinHeight = 42 };
    private readonly TextBox _search = new() { PlaceholderText = "Nachrichten durchsuchen", MaxLength = 200 };
    private readonly CheckBox _all = new() { IsThreeState = true, MinWidth = 34 };
    private readonly TextBlock _count = Text("0 ausgewählt", 11, "Muted", wrap: true);
    private readonly TextBlock _activity = Text("Wähle eine verschlüsselte Offline-Sicherung.", 12, "Muted", wrap: true);
    private readonly TextBlock _folderTitle = Text("Nachrichten", 16, weight: FontWeight.SemiBold);
    private readonly TextBlock _connection = Text("Manuell offline · kein Mailserverzugriff", 12, "Info", weight: FontWeight.SemiBold);
    private readonly StackPanel _accounts = new() { Spacing = 3 };
    private readonly StackPanel _favorites = new() { Spacing = 3 };
    private readonly StackPanel _smart = new() { Spacing = 3 };
    private readonly TextBlock _subject = Text("Öffne eine verschlüsselte Offline-Sicherung.", 18, weight: FontWeight.SemiBold);
    private readonly TextBlock _from = Text("", 12, "Muted");
    private readonly TextBlock _to = Text("", 12, "Muted");
    private readonly TextBlock _when = Text("", 12, "Muted");
    private readonly TextBlock _safety = Text("Schutzakte · Noch keine Nachricht geprüft", 12, wrap: true, weight: FontWeight.SemiBold);
    private readonly TextBlock _evidence = Text("", 12, "Muted", wrap: true);
    private readonly TextBox _body = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
        Background = Brushes.Transparent, IsUndoEnabled = false, Padding = new Thickness(6), MinHeight = 20
    };
    private readonly Expander _protection = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _open;
    private readonly Button _close;
    private readonly Button _next;
    private readonly Button _first;
    private readonly Button _favorite;
    private readonly Border _listPanel;
    private readonly Border _readerPanel;
    private readonly MailboxSelection _selection = new();
    private readonly HashSet<OfflineFolderScope> _pinned = [];
    private readonly ComboBox _filter = new() { ItemsSource = new[] { "Alle", "Ungelesen", "Wichtig", "Mit Anhang", "Gelesen" }, SelectedIndex = 0 };
    private bool _syncSelection;

    // Windows erhält seine eigene Bildmarke; die vorhandene Linux-Ressource bleibt erhalten.
    private static Uri BrandAsset(string extension, bool windowsPreview = false) => new(
        "avares://SaarOSS.Mail.Desktop.Avalonia/Assets/saaross-mail" +
        (OperatingSystem.IsWindows() || windowsPreview ? "-windows" : "") + extension);

    public ArchiveWindow(DesktopProfile profile, SessionTlsApprovals certificateApprovals, IReadOnlyMailTransport? transport = null)
    {
        _profile = profile;
        _certificateApprovals = certificateApprovals;
        try { _layout = profile.LoadLayout(); }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException)
        {
            _layout = new();
            _activity.Text = "Die Ansichtseinstellungen konnten nicht gelesen werden. Die Standardansicht wird verwendet.";
        }
        Title = "SaarOSS Mail · Avalonia " + Program.Version;
        using (var icon = AssetLoader.Open(BrandAsset(".ico")))
            Icon = new WindowIcon(icon);
        InitializeLive(profile, transport);
        Width = _layout.WindowWidth;
        Height = _layout.WindowHeight;
        MinWidth = 930;
        MinHeight = 670;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        BindBrush(this, BackgroundProperty, "Canvas");
        BindBrush(this, ForegroundProperty, "Ink");
        Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindows() && _layout.WindowLeft is double x && _layout.WindowTop is double y &&
                x is >= -100000 and <= 100000 && y is >= -100000 and <= 100000)
            {
                var point = new PixelPoint((int)x, (int)y);
                var monitor = Screens.All.FirstOrDefault(s => s.WorkingArea.Contains(point));
                if (monitor is not null)
                {
                    var bounds = monitor.WorkingArea;
                    var factor = monitor.Scaling;
                    Width = Math.Min(Width, bounds.Width / factor);
                    Height = Math.Min(Height, bounds.Height / factor);
                    Position = new PixelPoint(
                        Math.Clamp(point.X, bounds.X, bounds.X + Math.Max(0, bounds.Width - (int)Math.Ceiling(Width * factor))),
                        Math.Clamp(point.Y, bounds.Y, bounds.Y + Math.Max(0, bounds.Height - (int)Math.Ceiling(Height * factor) - 40)));
                    return;
                }
            }
            var area = Screens.ScreenFromWindow(this)?.WorkingArea;
            if (area is { } available)
            {
                Width = Math.Min(Width, available.Width / RenderScaling);
                Height = Math.Min(Height, available.Height / RenderScaling);
            }
        };
        Opened += async (_, _) => await LoadLiveProfileAsync();
        SizeChanged += (_, e) => _workspace.ColumnDefinitions[0].MaxWidth = Math.Clamp(e.NewSize.Width - 654, 210, 480);
        Closing += Finish;

        _open = Button("Offline-Sicherung öffnen …", "Eine verschlüsselte SaarOSS-Offline-Sicherung auswählen und vor dem Öffnen prüfen.", OpenArchive);
        _close = Button("Sicherung schließen", "Die lokale Sitzung schließen und den Sitzungsschlüssel verwerfen.", CloseArchive);
        _next = Button("Weitere laden", "Die nächste Seite mit bis zu 100 Nachrichten laden.", LoadNext);
        _first = Button("Erste Seite", "Zur ersten Seite der aktuellen Suche zurückkehren.", async () => await LoadPageAsync(false));
        _favorite = Button("Favorit umschalten", "Den aktiven Ordner in dieser Sitzung zu den Favoriten hinzufügen oder entfernen.", ToggleFavorite);

        var head = new DockPanel { LastChildFill = true };
        var tagline = Text("Sicher. Übersichtlich. In deiner Hand.", 12, "Muted");
        var badge = BuildConnectionBar();
        DockPanel.SetDock(badge, Dock.Right);
        head.Children.Add(badge);
        using var brand = AssetLoader.Open(BrandAsset(".png", windowsPreview: transport is not null));
        var logo = new Image { Width = 42, Height = 42, VerticalAlignment = VerticalAlignment.Center, Source = new Avalonia.Media.Imaging.Bitmap(brand), Margin = new Thickness(0, 0, 9, 0) };
        DockPanel.SetDock(logo, Dock.Left);
        head.Children.Add(logo);
        head.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, Spacing = 2,
            Children = { Text("SaarOSS Mail", 22, weight: FontWeight.Bold), tagline }
        });

        AddLiveTools();
        AddMessageActions();
        AddComposeTools();
        AddContactTools();
        InitializeProgramLock();
        var menuBar = BuildMainMenu();
        var tools = BuildToolbar();

        Configure(_search, "Nachrichten durchsuchen", "Lokal suchen. OpenPGP-Inhalte bleiben verschlüsselt und sind im Volltext nicht durchsuchbar.");
        Configure(_filter, "Nachrichtenfilter", "Alle, gelesene, ungelesene, wichtige oder Nachrichten mit Anhang anzeigen.");
        _filter.SelectionChanged += async (_, _) => await LoadPageAsync(false);
        _search.KeyDown += async (_, eventArgs) =>
        {
            if (eventArgs.Key != Key.Enter) return;
            eventArgs.Handled = true;
            await LoadPageAsync(false);
        };
        _searchButton = Button("Suchen", "Die Suche im aktiven Ordner oder Smart-Ordner starten.", async () => await LoadPageAsync(false));
        var search = _searchButton;
        var searchLine = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 6, Children = { _search, search, _filter } };
        Grid.SetColumn(search, 1);
        Grid.SetColumn(_filter, 2);

        Configure(_all, "Alle geladenen Nachrichten markieren", "Alle Nachrichten der aktuellen Seite markieren oder die Markierung aufheben.");
        _all.Click += (_, _) => { if (!_syncSelection) SetAll(_selection.Count != _rows.Count); };
        UpdateMessageTable();
        _messages.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.PaddingProperty, new Thickness(5, 1)),
                new Setter(ListBoxItem.MinHeightProperty, 0d),
                new Setter(ListBoxItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        });
        _messages.Background = Brushes.Transparent;
        _messages.BorderThickness = new Thickness(0);
        _messages.ItemsSource = _rows;
        _messages.SelectionChanged += async (_, _) =>
        {
            RefreshMessageActions();
            await ShowMessageAsync(_messages.SelectedItem as OfflineMailHeader);
        };
        _messages.AddHandler(KeyDownEvent, MessageKeyDown, RoutingStrategies.Tunnel);
        var listContext = new ContextMenu();
        var markPage = Menu("Alle geladenen markieren", "Die aktuelle Seite markieren.", () => SetAll(true));
        var clearPage = Menu("Markierungen aufheben", "Markierungen dieser Seite aufheben.", () => SetAll(false));
        listContext.Items.Add(markPage);
        listContext.Items.Add(clearPage);
        listContext.Opening += (_, e) =>
        {
            markPage.IsVisible = _rows.Count != 0;
            clearPage.IsVisible = _selection.Count != 0;
            e.Cancel = !markPage.IsVisible && !clearPage.IsVisible;
        };
        SetContext(_messages, listContext);
        ScrollViewer.SetHorizontalScrollBarVisibility(_messages, ScrollBarVisibility.Disabled);
        Configure(_messages, "Nachrichtenliste", "Klick öffnet die Nachricht. Strg-Klick, Umschalt-Klick und Kontrollkästchen setzen getrennte Markierungen.");
        var pageFooter = new DockPanel { LastChildFill = true };
        var pageActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { _first, _next } };
        DockPanel.SetDock(pageActions, Dock.Right);
        pageFooter.Children.Add(pageActions);
        pageFooter.Children.Add(_count);
        var tableHeader = Panel(_messageHeader, "Raised");
        tableHeader.Padding = new Thickness(5, 4);
        _listPanel = Panel(StackGrid("Auto,Auto,Auto,*,Auto", _folderTitle, searchLine, tableHeader, _messages, pageFooter));

        Configure(_body, "Nachrichtentext", "Sicherer Nurtext. Gekürzte Internetadressen sind im Link-Wächter vollständig sichtbar. Die Anzeige lädt keine externen Inhalte.");
        SetContext(_body, ReaderContext());
        ScrollViewer.SetHorizontalScrollBarVisibility(_body, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_body, ScrollBarVisibility.Auto);
        _protection.IsExpanded = _layout.ProtectionFileExpanded;
        _protection.Header = _safety;
        _protection.Content = ProtectionContents();
        Configure(_protection, "SaarOSS Mail-Schutzakte", "Lokale Befunde und Prüfgrenzen anzeigen oder einklappen.");
        _subject.TextWrapping = TextWrapping.Wrap;
        _subject.MaxLines = 2;
        var messageHead = new StackPanel { Spacing = 2, Children = { _subject, _from, _to, _when } };
        _readerPanel = Panel(StackGrid("Auto,*,Auto", messageHead, _body, _protection));
        _favoritesSection = Section("Favoriten", new StackPanel { Spacing = 4, Children = { _favorite, _favorites } });

        _smartSection = Section("Smart-Ordner", _smart);
        _accountsSection = Section("Konten und Ordner", _accounts);
        BindSectionMenu(_favoritesSection, _favorite);
        BindSectionMenu(_smartSection);
        BindSectionMenu(_accountsSection, _accountButton, _fetchAll);
        var navigation = Panel(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 7,
                Children = { _favoritesSection, _smartSection, _accountsSection }
            }
        });
        var navigationSplitter = Splitter(GridResizeDirection.Columns, "Breite der Kontennavigation ändern.");
        _workspace.ColumnDefinitions[0].Width = new GridLength(_layout.NavigationWidth);
        _workspace.ColumnDefinitions[0].MinWidth = 210;
        _workspace.ColumnDefinitions[0].MaxWidth = 480;
        _workspace.ColumnDefinitions[2].MinWidth = 620;
        Grid.SetColumn(navigationSplitter, 1);
        Grid.SetColumn(_main, 2);
        _workspace.Children.Add(navigation);
        _workspace.Children.Add(navigationSplitter);
        _workspace.Children.Add(_main);

        var footer = new DockPanel();
        var version = Text(Program.Version + "  ·  GNU GPL 3.0", 11, "Muted");
        DockPanel.SetDock(version, Dock.Right);
        footer.Children.Add(version);
        footer.Children.Add(Text("SaarOSS.de  ·  Projektleitung Michael Nicola  ·  KI-Programmierassistenz ChatGPT (OpenAI)", 11, "Muted"));
        var commands = new StackPanel { Spacing = 4, Children = { menuBar, tools } };
        void FitHeader(double width, double height)
        {
            var compact = width < 1110 || height < 750;
            logo.Width = logo.Height = compact ? 34 : 42;
            tagline.IsVisible = !compact;
            commands.Spacing = compact ? 1 : 4;
        }
        SizeChanged += (_, e) => FitHeader(e.NewSize.Width, e.NewSize.Height);
        FitHeader(Width, Height);
        Content = StackGrid("Auto,Auto,*,Auto,Auto", Panel(head), Panel(commands), _workspace, _activity, footer);
        ((Grid)Content).Margin = new Thickness(10);
        ArrangeReader();
        ChangeAppearance(_layout.Appearance);
        ActualThemeVariantChanged += (_, _) => Paint();
        RefreshAvailability();
        RenderNavigation();
    }

    private void ArrangeReader()
    {
        _main.Children.Clear();
        var position = _layout.ReaderPosition;
        var right = position == "Right";
        _main.RowDefinitions = new(right || position == "Hidden" ? "*" : "*,6,*");
        _main.ColumnDefinitions = new(right ? "*,6,*" : "*");
        _main.Children.Add(_listPanel);
        _listPanel.Margin = default;
        if (position == "Hidden") return;
        var splitter = Splitter(right ? GridResizeDirection.Columns : GridResizeDirection.Rows, "Größe der Nachrichtenliste und des Lesebereichs ändern.");
        if (right)
        {
            _main.ColumnDefinitions[0].Width = new GridLength(_layout.RightListRatio, GridUnitType.Star);
            _main.ColumnDefinitions[0].MinWidth = 325;
            _main.ColumnDefinitions[2].Width = new GridLength(_layout.RightReaderRatio, GridUnitType.Star);
            _main.ColumnDefinitions[2].MinWidth = 280;
        }
        else
        {
            _main.RowDefinitions[0].Height = new GridLength(_layout.BottomListRatio, GridUnitType.Star);
            _main.RowDefinitions[0].MinHeight = 175;
            _main.RowDefinitions[2].Height = new GridLength(_layout.BottomReaderRatio, GridUnitType.Star);
            _main.RowDefinitions[2].MinHeight = 175;
        }
        Grid.SetColumn(splitter, right ? 1 : 0);
        Grid.SetRow(splitter, right ? 0 : 1);
        Grid.SetColumn(_readerPanel, right ? 2 : 0);
        Grid.SetRow(_readerPanel, right ? 0 : 2);
        _main.Children.Add(splitter);
        _main.Children.Add(_readerPanel);
    }

    private void CaptureLayout()
    {
        var bw = Bounds.Width;
        var bh = Bounds.Height;
        _layout = _layout with
        {
            NavigationWidth = _workspace.ColumnDefinitions[0].ActualWidth,
            WindowLeft = OperatingSystem.IsWindows() && WindowState == WindowState.Normal ? Position.X : _layout.WindowLeft,
            WindowTop = OperatingSystem.IsWindows() && WindowState == WindowState.Normal ? Position.Y : _layout.WindowTop,
            WindowWidth = WindowState == WindowState.Normal && bw > 0 ? bw : _layout.WindowWidth,
            WindowHeight = WindowState == WindowState.Normal && bh > 0 ? bh : _layout.WindowHeight,
            ProtectionFileExpanded = _protection.IsExpanded,
            RightListRatio = _main.ColumnDefinitions.Count == 3 ? _main.ColumnDefinitions[0].ActualWidth / Math.Max(1, _main.ColumnDefinitions[2].ActualWidth) : _layout.RightListRatio,
            BottomListRatio = _main.RowDefinitions.Count == 3 ? _main.RowDefinitions[0].ActualHeight / Math.Max(1, _main.RowDefinitions[2].ActualHeight) : _layout.BottomListRatio,
            BottomReaderRatio = _main.RowDefinitions.Count == 3 ? 1 : _layout.BottomReaderRatio,
            RightReaderRatio = _main.ColumnDefinitions.Count == 3 ? 1 : _layout.RightReaderRatio
        };
    }

    private void ChangeAppearance(AppearanceSettings appearance)
    {
        _layout = _layout with { Appearance = appearance.Normalize() };
        RequestedThemeVariant = appearance.Mode switch
        {
            AppearanceMode.Dark or AppearanceMode.HighContrast => ThemeVariant.Dark,
            AppearanceMode.System => ThemeVariant.Default,
            _ => ThemeVariant.Light
        };
        FontSize = appearance.InterfaceSize;
        FontFamily = appearance.Font is { Length: > 0 } font ? new FontFamily(font) : FontFamily.Default;
        _body.FontSize = appearance.ReaderSize;
        _messages.FontSize = appearance.ListSize == 0 ? appearance.InterfaceSize : appearance.ListSize;
        Paint();
    }

    private void Paint()
    {
        var appearance = _layout.Appearance;
        var mode = appearance.Resolve(new(ActualThemeVariant == ThemeVariant.Dark,
            this.GetPlatformSettings()?.GetColorValues().ContrastPreference == ColorContrastPreference.High));
        foreach (var (key, value) in AppearancePalette.Build(mode, appearance.Accent))
            Resources["Saar" + key] = new SolidColorBrush(Color.FromRgb(value.Red, value.Green, value.Blue));
        Resources["ButtonForegroundDisabled"] = Resources["SaarDisabledInk"];
        Resources["ButtonBackgroundDisabled"] = Resources["SaarDisabled"];
        Resources["ButtonBorderBrushDisabled"] = Resources["SaarLine"];
    }

    private static Grid StackGrid(string rows, params Control[] children)
    {
        var grid = new Grid { RowDefinitions = new(rows), RowSpacing = 6 };
        for (var index = 0; index < children.Length; index++)
        {
            Grid.SetRow(children[index], index);
            grid.Children.Add(children[index]);
        }
        return grid;
    }

    private static Border Panel(Control child, string fill = "Panel")
    {
        var panel = new Border { Child = child, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(9, 6) };
        BindBrush(panel, Border.BackgroundProperty, fill);
        BindBrush(panel, Border.BorderBrushProperty, "Line");
        return panel;
    }

    private static GridSplitter Splitter(GridResizeDirection direction, string help)
    {
        var splitter = new GridSplitter
        {
            ResizeDirection = direction, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
        };
        BindBrush(splitter, BackgroundProperty, "Edge");
        Configure(splitter, direction == GridResizeDirection.Columns ? "Senkrechte Trennlinie" : "Waagerechte Trennlinie", help);
        return splitter;
    }

    private void BindSectionMenu(Expander section, params Button[] actions)
    {
        var menu = new ContextMenu();
        var toggle = Menu("Bereich einklappen", "Diesen Bereich öffnen oder schließen.",
            () => section.IsExpanded = !section.IsExpanded);
        menu.Items.Add(toggle);
        var commands = actions.Select(ShellItem).ToArray();
        foreach (var command in commands) menu.Items.Add(command);
        menu.Opening += (_, _) =>
        {
            var label = section.IsExpanded ? "Bereich einklappen" : "Bereich aufklappen";
            toggle.Header = label;
            AutomationProperties.SetName(toggle, label);
            for (int i = 0; i < commands.Length; ++i)
                commands[i].IsVisible = actions[i].IsEffectivelyEnabled && (_archive is null || actions[i] == _favorite);
        };
        SetContext(section, menu);
        void Save(object? sender, RoutedEventArgs args)
        {
            if (ReferenceEquals(args.Source, section) && !_restoringSections && !_closing && _archive is null)
                TrySaveMailPreferences();
        }
        section.Expanded += Save;
        section.Collapsed += Save;
    }

    private bool _restoringSections;
    private static Expander Section(string label, Control content)
    {
        var result = new Expander { Header = label, Content = content, IsExpanded = true, HorizontalAlignment = HorizontalAlignment.Stretch };
        Configure(result, label, label + " ein- oder ausklappen.");
        return result;
    }

    private static TextBlock Text(string text, double size = 0, string tone = "Ink", bool wrap = false, FontWeight weight = FontWeight.Normal)
    {
        var block = new TextBlock { Text = text, FontWeight = weight, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (size > 0) block.FontSize = size;
        BindBrush(block, TextBlock.ForegroundProperty, tone);
        return block;
    }

    private static void Configure(Control control, string name, string help)
    {
        AutomationProperties.SetName(control, name);
        AutomationProperties.SetHelpText(control, help);
        ToolTip.SetTip(control, help);
        ToolTip.SetShowOnDisabled(control, true);
    }

    private static Button Button(string label, string help, Func<Task> click)
    {
        var button = DescribedButton(label, help);
        button.Click += async (_, _) => await click();
        return button;
    }

    private static Button DescribedButton(string label, string help)
    {
        var button = new Button { Content = label, CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 4), MinHeight = 32 };
        Configure(button, label, help);
        return button;
    }

    private static void BindBrush(AvaloniaObject target, AvaloniaProperty property, string key) =>
        target.Bind(property, new DynamicResourceExtension("Saar" + key));
}
