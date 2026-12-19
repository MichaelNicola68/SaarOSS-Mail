// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

internal sealed class AppearanceWindow : Window
{
    private readonly ComboBox _mode = new(), _accent = new(), _font = new(), _density = new(), _toolbar = new();
    private readonly ComboBox _general = new(), _navigation = new(), _list = new(), _reader = new(), _height = new();
    private readonly TextBox _custom = new() { MaxLength = 7 };
    private readonly TextBlock _error = ComposeUi.Text("", 12, true, AppearanceTheme.Brush("Danger"));
    private readonly Dictionary<MessageColumn, CheckBox> _columns = [];
    private readonly Action<AppearanceSettings> _preview;
    private readonly Button _apply;
    private bool _initializing = true;

    public AppearanceSettings Choice { get; private set; }

    public AppearanceWindow(AppearanceSettings original, Action<AppearanceSettings> preview)
    {
        Choice = original;
        _preview = preview;
        Title = "SaarOSS Mail – Darstellung";
        Width = Math.Min(820, SystemParameters.WorkArea.Width);
        Height = Math.Min(760, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(610, Width);
        MinHeight = Math.Min(410, Height);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new DockPanel { Margin = new(18) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 9, 0, 0) };
        var reset = ComposeUi.Button("Darstellung zurücksetzen", "Zeigt die Standarddarstellung. Andere Programmeinstellungen bleiben erhalten.", () => SetValues(new()));
        var cancel = ComposeUi.Button("Abbrechen", "Stellt die vorherige Darstellung wieder her.");
        cancel.IsCancel = true;
        _apply = ComposeUi.Button("Übernehmen", "Speichert die angezeigte Darstellung für den nächsten Start.", () => DialogResult = true, primary: true);
        _apply.IsDefault = true;
        actions.Children.Add(reset);
        actions.Children.Add(cancel);
        actions.Children.Add(_apply);
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);

        var header = new StackPanel { Margin = new(0, 0, 0, 12) };
        header.Children.Add(ComposeUi.Text("Darstellung", 23, true));
        header.Children.Add(ComposeUi.Text("Die Vorschau übernimmt Änderungen sofort. Mit Abbrechen kehrst du zur bisherigen Darstellung zurück.", 12));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var body = new StackPanel { Margin = new(0, 0, 10, 0) };
        body.Children.Add(ComposeUi.Text("Farben und Barrierefreiheit", 16, true));
        SetOptions(_mode, ("Hell", AppearanceMode.Light), ("Dunkel", AppearanceMode.Dark), ("Automatisch nach Windows", AppearanceMode.System),
            ("Hoher Kontrast", AppearanceMode.HighContrast));
        Field("Farbschema", _mode, "Legt die Anwendungsfarben fest. Automatisch berücksichtigt auch den hohen Kontrast von Windows.");
        SetOptions(_accent, ("SaarOSS-Blau", "#1769AA"), ("Grün", "#2B873F"), ("Violett", "#8055B7"), ("Orange", "#CE641E"),
            ("Rot", "#BC3049"), ("Schiefergrau", "#60768F"), ("Türkis", "#007F82"), ("Eigene Farbe", ""));
        Field("Akzentfarbe", _accent, "Farbe für Schaltflächen, Links und Auswahl. Sicherheitsfarben und Kontofarben bleiben unabhängig.");
        Field("Eigene Farbe", _custom, "Gib eine RGB-Farbe ein, zum Beispiel #1769AA. Die Anzeige passt den Farbton bei Bedarf an den Hintergrund an.");
        body.Children.Add(_error);

        Section("Schrift");
        _font.Items.Add(new ComboBoxItem { Content = "Standardschrift" });
        foreach (var font in AppearanceTheme.InstalledFonts())
            _font.Items.Add(new ComboBoxItem { Content = font, Tag = font });
        Field("Schriftart", _font, "Wähle eine auf diesem Computer installierte Schriftart.");
        SetSizes(_general, 11, 17);
        Field("Oberfläche", _general, "Grundschriftgröße für Fenster und Bedienelemente.");
        SetSizes(_navigation, 10, 18);
        Field("Kontennavigation", _navigation, "Schriftgröße für Konten, Ordner, Favoriten und Smart-Ordner.");
        SetSizes(_list, 10, 20, automatic: true);
        Field("Nachrichtenliste", _list, "Schriftgröße der Nachrichtenliste. Automatisch verwendet die Größe der gewählten Dichte.");
        SetSizes(_reader, 11, 22);
        Field("Lesebereich", _reader, "Schriftgröße des Lesebereichs. Die Editorgröße wird weiterhin im Nachrichteneditor eingestellt.");

        Section("Nachrichtenliste und Symbolleisten");
        SetOptions(_density, ("Wie bisher nach Ansicht", MessageDensity.Existing), ("Kompakt", MessageDensity.Compact),
            ("Komfortabel", MessageDensity.Comfortable), ("Groß", MessageDensity.Large));
        Field("Listendichte", _density, "Bestimmt die Höhe der Nachrichtenzeilen und bei automatischer Schriftgröße deren Textgröße.");
        SetSizes(_height, 24, 72, automatic: true);
        Field("Zeilenhöhe", _height, "Eigene Zeilenhöhe in geräteunabhängigen Pixeln. Bei großer Schrift wird die nötige Mindesthöhe eingehalten.");
        SetOptions(_toolbar, ("Wie bisher", ToolbarAppearance.Existing), ("Symbole mit Text", ToolbarAppearance.TextAndIcons), ("Nur Symbole", ToolbarAppearance.Icons),
            ("Kompakte Symbolleiste", ToolbarAppearance.Compact));
        Field("Symbolleiste", _toolbar, "Blendet auf Wunsch die Beschriftung der Werkzeugleiste aus. Deutsche Maus-Erklärungen bleiben erreichbar.");

        Section("Tabellenspalten");
        body.Children.Add(ComposeUi.Text("Ohne Festlegung gilt die bisherige Ansicht. In gemeinsamen Ansichten bleibt das Konto zur Orientierung sichtbar. Das Auswahlfeld bleibt immer sichtbar.", 11));
        var columnOptions = new WrapPanel();
        foreach (var (column, label) in ColumnLabels)
        {
            var box = new CheckBox { Content = label, IsThreeState = true, Width = 172, Margin = new(4, 5, 6, 5),
                ToolTip = "Anzeigen, ausblenden oder die bisherige Anzeige für „" + label + "“ verwenden." };
            AutomationProperties.SetName(box, label + " in Nachrichtenliste anzeigen");
            box.Checked += (_, _) => UpdatePreview();
            box.Unchecked += (_, _) => UpdatePreview();
            box.Indeterminate += (_, _) => UpdatePreview();
            _columns.Add(column, box);
            columnOptions.Children.Add(box);
        }
        body.Children.Add(columnOptions);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;
        Loaded += (_, _) => _mode.Focus();
        foreach (var box in new[] { _mode, _accent, _font, _density, _toolbar, _general, _navigation, _list, _reader, _height })
            box.SelectionChanged += (_, _) => UpdatePreview();
        _custom.TextChanged += (_, _) => UpdatePreview();
        SetValues(original);

        void Section(string title)
        {
            body.Children.Add(new Separator { Margin = new(0, 9, 0, 6) });
            body.Children.Add(ComposeUi.Text(title, 16, true));
        }
        void Field(string label, Control field, string tooltip)
        {
            field.ToolTip = tooltip;
            body.Children.Add(ComposeUi.Field(label, field));
        }
    }

    internal static readonly (MessageColumn Column, string Label)[] ColumnLabels =
    [
        (MessageColumn.Status, "Lesestatus"), (MessageColumn.Sender, "Absender"), (MessageColumn.Recipient, "Empfänger"),
        (MessageColumn.Subject, "Betreff"), (MessageColumn.Date, "Datum und Uhrzeit"), (MessageColumn.Account, "Konto"),
        (MessageColumn.Folder, "Ordner"), (MessageColumn.Size, "Nachrichtengröße"), (MessageColumn.Attachment, "Anhänge"),
        (MessageColumn.Flag, "Kennzeichnung")
    ];

    private void SetValues(AppearanceSettings settings)
    {
        _initializing = true;
        Select(_mode, settings.Mode);
        Select(_accent, settings.Accent, _accent.Items.Count - 1);
        _custom.Text = settings.Accent;
        Select(_font, settings.Font);
        Select(_density, settings.Density);
        Select(_toolbar, settings.Toolbar);
        Select(_general, settings.InterfaceSize);
        Select(_navigation, settings.NavigationSize);
        Select(_list, settings.ListSize);
        Select(_reader, settings.ReaderSize);
        Select(_height, settings.RowHeight);
        foreach (var (column, box) in _columns)
            box.IsChecked = settings.Visibility.TryGetValue(column, out var shown) ? shown : null;
        _initializing = false;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_initializing) return;
        var accent = Selected<string>(_accent);
        _custom.IsEnabled = string.IsNullOrEmpty(accent);
        if (_custom.IsEnabled) accent = _custom.Text.Trim();
        _apply.IsEnabled = RgbColor.TryParse(accent, out _);
        _error.Text = _apply.IsEnabled ? "" : "Gib eine Farbe mit sechs Hexadezimalstellen ein, zum Beispiel #1769AA.";
        _error.Visibility = _apply.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
        if (!_apply.IsEnabled) return;
        Choice = new AppearanceSettings
        {
            Mode = Selected<AppearanceMode>(_mode), Accent = accent!, Font = Selected<string>(_font),
            InterfaceSize = Selected<int>(_general), NavigationSize = Selected<int>(_navigation), ListSize = Selected<int>(_list),
            ReaderSize = Selected<int>(_reader), Density = Selected<MessageDensity>(_density), RowHeight = Selected<int>(_height),
            Toolbar = Selected<ToolbarAppearance>(_toolbar),
            Visibility = _columns.Where(pair => pair.Value.IsChecked.HasValue).ToDictionary(pair => pair.Key, pair => pair.Value.IsChecked == true)
        }.Normalize();
        _preview(Choice);
    }

    private static void SetSizes(ComboBox box, int min, int max, bool automatic = false)
    {
        if (automatic) box.Items.Add(new ComboBoxItem { Content = "Automatisch", Tag = 0 });
        for (var value = min; value <= max; value++) box.Items.Add(new ComboBoxItem { Content = value.ToString(), Tag = value });
    }
    private static void SetOptions<T>(ComboBox box, params (string Label, T Value)[] values)
    {
        foreach (var (title, value) in values) box.Items.Add(new ComboBoxItem { Content = title, Tag = value });
    }
    private static T? Selected<T>(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag is T value ? value : default;
    private static void Select(ComboBox box, object? value, int fallback = 0) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value)) ?? box.Items[fallback];
}
