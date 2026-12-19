// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class SettingsWindow : Window
{
    private readonly ComboBox _autoRefresh = new();
    private readonly CheckBox _markReadAfterDisplay = new();

    public int AutoRefreshMinutes { get; private set; }
    public bool MarkReadAfterDisplay { get; private set; }
    public bool OpenAccountManagementRequested { get; private set; }

    public SettingsWindow(MailPreferences preferences, Action<Window> openPrivacy, Action<Window>? openAppearance = null,
        Action<Window>? openSignatures = null, Func<Window, Task>? openRules = null)
    {
        Title = "SaarOSS Mail – Einstellungen";
        Width = 620;
        Height = 470;
        MinWidth = 560;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("Canvas");

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(2, 0, 2, 16) };
        header.Children.Add(new TextBlock { Text = "Einstellungen", FontSize = 23, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        header.Children.Add(new TextBlock { Text = "Persönliche Abruf- und Lesestatusoptionen", FontSize = 11, Foreground = Brush("Muted"), Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetRow(header, 0); root.Children.Add(header);

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "NACHRICHTENABRUF", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brush("Muted"), Margin = new Thickness(2, 0, 0, 7) });
        var intervalLabel = new TextBlock { Text = "Automatischen Nachrichtenabruf", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink") };
        body.Children.Add(intervalLabel);
        _autoRefresh.Margin = new Thickness(0, 6, 0, 5);
        _autoRefresh.Height = 36;
        _autoRefresh.VerticalContentAlignment = VerticalAlignment.Center;
        _autoRefresh.ToolTip = "Allgemeiner Abrufrhythmus für aktive Konten. Kontospezifische Intervalle haben Vorrang.";
        foreach (var (label, minutes) in new[] { ("Aus", 0), ("Alle 1 Minute", 1), ("Alle 5 Minuten", 5), ("Alle 10 Minuten", 10), ("Alle 15 Minuten", 15), ("Alle 30 Minuten", 30), ("Alle 60 Minuten", 60) })
            _autoRefresh.Items.Add(new ComboBoxItem { Content = label, Tag = minutes });
        _autoRefresh.SelectedItem = _autoRefresh.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, preferences.AutoRefreshMinutes)) ?? _autoRefresh.Items[0];
        body.Children.Add(_autoRefresh);

        _markReadAfterDisplay.Content = "Nach erfolgreicher Inhaltsanzeige als gelesen markieren";
        _markReadAfterDisplay.IsChecked = preferences.MarkReadAfterDisplay;
        _markReadAfterDisplay.FontSize = 12;
        _markReadAfterDisplay.Foreground = Brush("Ink");
        _markReadAfterDisplay.Margin = new Thickness(0, 11, 0, 7);
        _markReadAfterDisplay.ToolTip = "Den serverseitig bestätigten Gelesen-Status erst nach erfolgreich angezeigtem Inhalt setzen. Standardmäßig ausgeschaltet.";
        body.Children.Add(_markReadAfterDisplay);
        body.Children.Add(new TextBlock { Text = "Der manuelle Nachrichtenabruf steht weiterhin in der Werkzeugleiste bereit.", FontSize = 10, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 14) });
        body.Children.Add(new Separator { Margin = new Thickness(0, 4, 0, 12) });
        var accounts = MakeButton("Konten verwalten", false, "Kontoeinrichtung, Verbindungstest und lokale Kontoverwaltung öffnen.");
        accounts.HorizontalAlignment = HorizontalAlignment.Left;
        accounts.Click += (_, _) => { OpenAccountManagementRequested = true; DialogResult = true; Close(); };
        var more = new WrapPanel();
        more.Children.Add(accounts);
        var privacy = MakeButton("Datenschutz-Zentrum", false, "Lokale Datenablage und Verbindungen von SaarOSS Mail ansehen.");
        privacy.Click += (_, _) => openPrivacy(this);
        more.Children.Add(privacy);
        more.Children.Add(ComposeUi.Button("Offline-Zentrum", "Verschlüsselte Kopien, Synchronisierung und lokale Suche verwalten.",
            () => OfflineDesktop.Open(this)));
        if (openRules is not null)
        {
            var rules = ComposeUi.Button("Regel-Zentrum", "Lokale Nachrichtenregeln, Simulation und Protokoll öffnen.");
            rules.Click += async (_, _) => await openRules(this);
            more.Children.Add(rules);
        }
        if (openAppearance is not null)
            more.Children.Add(ComposeUi.Button("Darstellung …", "Farbschema, Akzent, Schriften, Nachrichtenliste und Symbolleiste anpassen.", () => openAppearance(this)));
        if (openSignatures is not null)
            more.Children.Add(ComposeUi.Button("Signaturverwaltung …", "Gemeinsame und kontobezogene Signaturen verwalten.", () => openSignatures(this)));
        body.Children.Add(more);
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = MakeButton("Abbrechen", false, "Einstellungsfenster schließen, ohne Änderungen zu übernehmen.");
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        var save = MakeButton("Speichern", true, "Abrufintervall und Lesestatusoption speichern.");
        save.Margin = new Thickness(8, 0, 0, 0);
        save.Click += (_, _) =>
        {
            AutoRefreshMinutes = (_autoRefresh.SelectedItem as ComboBoxItem)?.Tag is int minutes ? minutes : 0;
            MarkReadAfterDisplay = _markReadAfterDisplay.IsChecked == true;
            DialogResult = true;
            Close();
        };
        actions.Children.Add(cancel); actions.Children.Add(save);
        Grid.SetRow(actions, 2); root.Children.Add(actions);
        Content = root;
    }

    private static Button MakeButton(string label, bool primary, string tooltip) => new()
    {
        Content = label, Padding = new Thickness(13, 8, 13, 8), Margin = new Thickness(0, 2, 4, 2),
        Background = primary ? Brush("Accent") : Brush("Panel"),
        Foreground = primary ? Brush("OnAccent") : Brush("Ink"),
        BorderBrush = primary ? Brush("AccentInk") : Brush("Line"),
        BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = tooltip
    };

    private static SolidColorBrush Brush(string role) => AppearanceTheme.Brush(role);
}
