// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

/// <summary>Zeigt lokale Linkhinweise. Die Analyse stellt keine Verbindung zu Zieladressen her.</summary>
public sealed class LinkWatcherWindow : Window
{
    private readonly DataGrid _links = new();
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
    private readonly Button _copy = new() { Content = "Internetadresse kopieren", MinWidth = 172, Margin = new Thickness(0, 0, 8, 0), ToolTip = "Die ausgewählte zulässige HTTP(S)-Adresse nach einem Klick in die Zwischenablage kopieren." };
    private readonly Button _open = new() { Content = "Im Browser öffnen …", MinWidth = 150, ToolTip = "Nach deutlicher Anzeige der vollständigen Adresse und deiner Bestätigung den Standardbrowser öffnen. Weiterleitungen werden nicht vorab geprüft." };

    public LinkWatcherWindow(MessageSecurityAnalysis? analysis)
    {
        Title = "SaarOSS Mail – Link-Wächter";
        Width = 1080; Height = 720; MinWidth = 760; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("Canvas");

        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Margin = new Thickness(2, 0, 2, 12) };
        header.Children.Add(new TextBlock { Text = "SaarOSS Link-Wächter", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        header.Children.Add(new TextBlock { Text = "Lokale Prüfung von Nachrichtenlinks. Es werden keine Server kontaktiert, Weiterleitungen abgerufen oder Links automatisch geöffnet. Unauffällige Ergebnisse sind keine Sicherheitsgarantie.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), Margin = new Thickness(0, 4, 0, 0) });
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _copy.Click += CopySelected;
        _open.Click += OpenSelected;
        bottom.Children.Add(_copy); bottom.Children.Add(_open);
        var close = new Button { Content = "Schließen", MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Link-Wächter schließen." };
        close.Click += (_, _) => Close(); bottom.Children.Add(close);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star), MinWidth = 280 });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 280 });
        var splitter = new GridSplitter { Width = 7, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = Brush("Edge"), ShowsPreview = true, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = System.Windows.Input.Cursors.SizeWE, ToolTip = "Breite der Linkliste und der Einzelheiten mit der Maus ändern." };
        Grid.SetColumn(splitter, 1); content.Children.Add(splitter);

        _links.AutoGenerateColumns = false; _links.IsReadOnly = true; _links.SelectionMode = DataGridSelectionMode.Single; _links.SelectionUnit = DataGridSelectionUnit.FullRow;
        _links.CanUserResizeColumns = true; _links.CanUserReorderColumns = true; _links.HeadersVisibility = DataGridHeadersVisibility.Column; _links.GridLinesVisibility = DataGridGridLinesVisibility.Horizontal;
        _links.Background = AppearanceTheme.Brush("Panel"); _links.BorderThickness = new Thickness(1); _links.BorderBrush = Brush("Line"); _links.SelectionChanged += (_, _) => UpdateDetails();
        var linkMenu = new ContextMenu();
        _links.ContextMenu = linkMenu;
        LocalContextMenu.SelectUnderPointer(_links);
        _links.ContextMenuOpening += (_, args) =>
        {
            linkMenu.Items.Clear();
            if (_links.SelectedItem is not UrlInspectionResult link) { args.Handled = true; return; }
            linkMenu.Items.Add(LocalContextMenu.Action("Internetadresse kopieren", (string)_copy.ToolTip,
                () => CopySelected(_links, new RoutedEventArgs()), link.CanOpen));
            linkMenu.Items.Add(LocalContextMenu.Action("Im Browser öffnen …", (string)_open.ToolTip,
                () => OpenSelected(_links, new RoutedEventArgs()), link.CanOpen));
        };
        _links.Columns.Add(new DataGridTextColumn { Header = "Linktext", Binding = new System.Windows.Data.Binding(nameof(UrlInspectionResult.VisibleText)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 90 });
        _links.Columns.Add(new DataGridTextColumn { Header = "Zieldomain", Binding = new System.Windows.Data.Binding(nameof(UrlInspectionResult.Domain)), Width = 150, MinWidth = 100 });
        _links.Columns.Add(new DataGridTextColumn { Header = "Befund", Binding = new System.Windows.Data.Binding("Findings[0]"), Width = 190, MinWidth = 120 });
        _links.ItemsSource = LocalLinkWatcher.Inspect(analysis);
        Grid.SetColumn(_links, 0); content.Children.Add(_links);

        var details = new Border { Background = AppearanceTheme.Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Margin = new Thickness(8, 0, 0, 0) };
        details.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _detail };
        Grid.SetColumn(details, 2); content.Children.Add(details);
        root.Children.Add(content);
        Content = root;
        if (_links.Items.Count > 0) _links.SelectedIndex = 0;
        else _detail.Text = "Für die ausgewählte Nachricht wurden keine Links erkannt.\n\nHinweis: Die Anwendung prüft niemals automatisch im Internet. Auch ohne lokale Warnung kann ein Link gefährlich oder später verändert sein.";
        UpdateActionButtons();
    }

    private void UpdateDetails()
    {
        if (_links.SelectedItem is not UrlInspectionResult link)
        {
            _detail.Text = "Wähle links einen Link aus. Die Zieladresse wird dabei nicht aufgerufen.";
            UpdateActionButtons(); return;
        }
        _detail.Text = $"{LinkLevel(link).Caption()}{(link.CanOpen ? "" : " · Browseröffnung gesperrt")}\n{string.Join("\n• ", link.Findings)}\n\nUrsprünglicher Linktext\n{link.VisibleText}\n\nVollständige Adresse\n{link.OriginalAddress}\n\nZieldomain\n{link.Domain}\n\nWeiterleitungsparameter\n{link.RedirectParameters}\n\nDie Prüfung erfolgte lokal und anhand begrenzter Muster. Es wurden weder Reputation noch aktuelle Serverinhalte geprüft. Weiterleitungsziele wurden, falls erkennbar, nur dekodiert und nicht verifiziert.";
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        var canOpen = _links.SelectedItem is UrlInspectionResult { CanOpen: true };
        _copy.IsEnabled = canOpen;
        _open.IsEnabled = canOpen;
        if (!canOpen)
        {
            _copy.ToolTip = "Kopieren ist für ungültige oder nicht zugelassene URL-Schemata gesperrt.";
            _open.ToolTip = "Browseröffnung ist für ungültige oder nicht zugelassene URL-Schemata gesperrt.";
        }
        else
        {
            _copy.ToolTip = "Die ausgewählte zulässige HTTP(S)-Adresse nach einem Klick in die Zwischenablage kopieren.";
            _open.ToolTip = "Nach Anzeige der vollständigen Adresse und deiner Bestätigung den Standardbrowser öffnen.";
        }
    }

    private static SecurityFindingLevel LinkLevel(UrlInspectionResult link) => link.Risk.HasFlag(LinkRisk.UnsafeScheme) ? SecurityFindingLevel.Severe :
        (link.Risk & (LinkRisk.Concealed | LinkRisk.Identity | LinkRisk.Transport)) != 0 ? SecurityFindingLevel.Suspicion : SecurityFindingLevel.Information;

    private void CopySelected(object sender, RoutedEventArgs e)
    {
        if (_links.SelectedItem is not UrlInspectionResult { CanOpen: true } link) return;
        try { Clipboard.SetText(link.OriginalAddress); }
        catch (Exception exception) { MessageBox.Show(this, "Die Adresse konnte nicht in die Zwischenablage kopiert werden: " + exception.Message, "Kopieren fehlgeschlagen", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenSelected(object sender, RoutedEventArgs e)
    {
        if (_links.SelectedItem is not UrlInspectionResult { CanOpen: true } link) return;
        if (!Uri.TryCreate(link.OriginalAddress, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
        {
            MessageBox.Show(this, "Diese Adresse ist ungültig oder verwendet ein nicht zugelassenes Schema. Sie wird nicht geöffnet.", "Browseröffnung blockiert", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var message = $"Soll der Standardbrowser diese vollständige Adresse öffnen?\n\n{link.OriginalAddress}\n\nDer Zielserver kann anschließend selbst weiterleiten. SaarOSS Mail ruft solche Weiterleitungen nicht vorab ab. Öffne nur Adressen, denen du vertraust.";
        if (MessageBox.Show(this, message, "Adresse vor Browseröffnung prüfen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { Process.Start(new ProcessStartInfo(link.OriginalAddress) { UseShellExecute = true }); }
        catch (Exception exception) { MessageBox.Show(this, "Der Browser konnte nicht gestartet werden: " + exception.Message, "Browserstart fehlgeschlagen", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static Brush Brush(string role) => AppearanceTheme.Brush(role);
}
