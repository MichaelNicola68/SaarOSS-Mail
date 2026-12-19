// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

/// <summary>Zeigt Fehlerdiagnosen und verwaltet den signaturgeprüften Updatekanal.</summary>
public sealed class UpdateCenterWindow : Window
{
    private readonly UpdateService _updates;
    private readonly DiagnosticLog _diagnostics;
    private readonly TextBox _feedUrl = new();
    private readonly TextBlock _status = new();
    private readonly TextBlock _releaseNotes = new();
    private readonly ListBox _entries = new();
    private readonly Button _checkButton;
    private readonly Button _downloadButton;
    private UpdateManifest? _availableManifest;

    public bool InstallStarted { get; private set; }

    public UpdateCenterWindow(UpdateService updates, DiagnosticLog diagnostics)
    {
        _updates = updates;
        _diagnostics = diagnostics;
        Title = "SaarOSS Mail – Fehler und Aktualisierungen";
        Width = 900; Height = 760; MinWidth = 720; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppearanceTheme.Brush("Canvas");

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(4, 0, 4, 16) };
        header.Children.Add(new TextBlock { Text = "Fehlerübersicht und Programmaktualisierungen", FontSize = 23, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        header.Children.Add(new TextBlock { Text = $"SaarOSS Mail { _updates.CurrentVersion }  ·  Projektseite saaross.de  ·  GPL 3.0", FontSize = 11, Foreground = Brush("Muted"), Margin = new Thickness(0, 4, 0, 0) });
        Grid.SetRow(header, 0); root.Children.Add(header);

        var updateCard = Card();
        var updatePanel = new StackPanel();
        updatePanel.Children.Add(new TextBlock { Text = "PROGRAMMAKTUALISIERUNGEN", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brush("Muted") });
        updatePanel.Children.Add(new TextBlock { Text = "Nach geprüften Programmaktualisierungen suchen", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink"), Margin = new Thickness(0, 5, 0, 5) });
        updatePanel.Children.Add(new TextBlock
        {
            Text = "Programmaktualisierungen werden nur über eine verschlüsselte HTTPS-Verbindung geladen. Vor der Installation prüft SaarOSS Mail die digitale Signatur und die SHA-256-Prüfsumme. Ohne eingerichteten Veröffentlichungsschlüssel und veröffentlichte Adresse bleiben Aktualisierungen gesperrt.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brush("Muted"), Margin = new Thickness(0, 0, 0, 10)
        });
        _feedUrl.Height = 36; _feedUrl.Padding = new Thickness(10, 7, 10, 7); _feedUrl.BorderBrush = Brush("Line");
        _feedUrl.ToolTip = "Verschlüsselte Internetadresse der digital signierten Beschreibung einer neuen Programmversion auf deinem Server. Die Adresse wird nur auf diesem PC gespeichert.";
        updatePanel.Children.Add(Field("Internetadresse der Beschreibung einer neuen Programmversion", _feedUrl));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        _checkButton = MakeButton("Aktualisierungen suchen", true, "Die Beschreibung der neuen Programmversion und ihre digitale Signatur über eine verschlüsselte Verbindung laden und prüfen.");
        _downloadButton = MakeButton("Aktualisierung herunterladen und installieren", false, "Nur ein zuvor signatur- und SHA-256-geprüftes Paket laden. Ein separates Hilfsprogramm erstellt eine Sicherung und kann bei Fehlern den vorherigen Stand wiederherstellen.");
        _downloadButton.IsEnabled = false;
        _checkButton.Click += Check_Click;
        _downloadButton.Click += Download_Click;
        actions.Children.Add(_downloadButton); actions.Children.Add(_checkButton);
        updatePanel.Children.Add(actions);
        _status.Text = "Die Adresse für Programmaktualisierungen ist noch nicht eingerichtet.";
        _status.TextWrapping = TextWrapping.Wrap; _status.FontSize = 12; _status.Foreground = Brush("Muted"); _status.Margin = new Thickness(0, 9, 0, 0);
        updatePanel.Children.Add(_status);
        _releaseNotes.TextWrapping = TextWrapping.Wrap; _releaseNotes.FontSize = 11; _releaseNotes.Foreground = Brush("Muted"); _releaseNotes.Margin = new Thickness(0, 5, 0, 0);
        updatePanel.Children.Add(_releaseNotes);
        updateCard.Child = updatePanel;
        Grid.SetRow(updateCard, 1); root.Children.Add(updateCard);

        var logCard = Card();
        var logPanel = new DockPanel();
        var logHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var logTitle = new StackPanel();
        logTitle.Children.Add(new TextBlock { Text = "FEHLERAKTE", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brush("Muted") });
        logTitle.Children.Add(new TextBlock { Text = "Letzte technische Ereignisse", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink"), Margin = new Thickness(0, 4, 0, 0) });
        logHeader.Children.Add(logTitle);
        var logButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var copy = MakeButton("Diagnose kopieren", false, "Nur technische Protokolleinträge kopieren. E-Mail-Inhalte und Kennwörter werden nicht exportiert.");
        copy.Click += (_, _) => { Clipboard.SetText(_diagnostics.CreateSafeTextExport()); _status.Text = "Bereinigte technische Diagnose wurde in die Zwischenablage kopiert."; };
        var openFolder = MakeButton("Protokollordner", false, "Den lokalen Ordner mit den begrenzten technischen Fehlerprotokollen öffnen.");
        openFolder.Click += (_, _) => OpenLogFolder();
        var refresh = MakeButton("Aktualisieren", false, "Die letzten Einträge der lokalen Fehlerakte neu anzeigen.");
        refresh.Click += (_, _) => RefreshEntries();
        logButtons.Children.Add(refresh); logButtons.Children.Add(openFolder); logButtons.Children.Add(copy);
        logHeader.Children.Add(logButtons);
        DockPanel.SetDock(logHeader, Dock.Top); logPanel.Children.Add(logHeader);
        _entries.BorderBrush = Brush("Line"); _entries.Background = AppearanceTheme.Brush("Panel"); _entries.FontSize = 11;
        _entries.ToolTip = "Letzte technische Ereignisse. Inhalte von E-Mails werden nicht protokolliert.";
        logPanel.Children.Add(_entries);
        logCard.Child = logPanel;
        Grid.SetRow(logCard, 2); root.Children.Add(logCard);

        var footer = new TextBlock { Text = "Projektleitung: Michael Nicola  ·  KI-Programmierassistenz: ChatGPT (OpenAI)  ·  https://saaross.de", FontSize = 10, Foreground = Brush("Muted"), Margin = new Thickness(4, 10, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(footer, 3); root.Children.Add(footer);
        Content = root;
        Loaded += async (_, _) => { _feedUrl.Text = await _updates.LoadFeedUrlAsync(); RefreshEntries(); UpdateUnconfiguredState(); };
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _checkButton.IsEnabled = false; _downloadButton.IsEnabled = false; _availableManifest = null;
            var url = _feedUrl.Text.Trim();
            await _updates.SaveFeedUrlAsync(url);
            if (string.IsNullOrWhiteSpace(url))
            {
                _status.Text = "Es ist noch keine Adresse für Programmaktualisierungen hinterlegt. Richte zuerst den Veröffentlichungs-Endpunkt auf deinem Webserver ein. Die Projektseite lautet https://saaross.de.";
                return;
            }
            _status.Text = "Prüfe die verschlüsselte Verbindung, die digitale Signatur und die Versionsangaben …";
            var result = await _updates.CheckForUpdateAsync(url);
            _status.Text = result.Message;
            if (result.UpdateAvailable && result.Manifest is not null)
            {
                _availableManifest = result.Manifest;
                _releaseNotes.Text = $"Veröffentlicht: {result.Manifest.PublishedAt.ToLocalTime():dd.MM.yyyy HH:mm}  ·  SHA-256: {result.Manifest.PackageSha256}\n\n{result.Manifest.ReleaseNotes}";
                _downloadButton.IsEnabled = true;
            }
            else _releaseNotes.Text = "";
            _diagnostics.Info("Updates", result.Message);
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Update-Prüfung", ex);
            _status.Text = "Die Suche nach Programmaktualisierungen ist fehlgeschlagen.\n\n" + UserMessageFormatter.ToGerman(ex);
            RefreshEntries();
        }
        finally { _checkButton.IsEnabled = true; }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_availableManifest is null) return;
        try
        {
            _downloadButton.IsEnabled = false;
            _status.Text = "Lade das digital signierte Programmpaket und prüfe die SHA-256-Prüfsumme …";
            var package = await _updates.DownloadAndStageAsync(_availableManifest);
            _status.Text = "Programmpaket heruntergeladen und SHA-256-Prüfsumme geprüft: " + package;
            var answer = MessageBox.Show(
                $"Die Programmaktualisierung {_availableManifest.Version} wurde geprüft und liegt auf diesem PC bereit.\n\nSaarOSS Mail wird geschlossen. Das Hilfsprogramm erstellt vor dem Austausch eine Sicherung und stellt bei einem Fehler den vorherigen Stand wieder her.\n\nMöchtest du die Aktualisierung jetzt installieren?",
                "Programmaktualisierung installieren", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            var startInfo = _updates.CreateUpdaterStartInfo(package, _availableManifest, Environment.ProcessId);
            Process.Start(startInfo);
            InstallStarted = true;
            _diagnostics.Info("Updates", $"Installationshelfer für Version {_availableManifest.Version} gestartet.");
            Close();
        }
        catch (Exception ex)
        {
            _diagnostics.Error("Programmaktualisierung herunterladen und installieren", ex);
            _status.Text = "Die Programmaktualisierung konnte nicht gestartet werden.\n\n" + UserMessageFormatter.ToGerman(ex);
            RefreshEntries();
        }
        finally { _downloadButton.IsEnabled = _availableManifest is not null && !InstallStarted; }
    }

    private void UpdateUnconfiguredState()
    {
        if (string.IsNullOrWhiteSpace(_feedUrl.Text))
            _status.Text = "Die Adresse für Programmaktualisierungen ist noch nicht eingerichtet. Das System ist vorbereitet. Sobald die digital signierte Beschreibungsdatei auf saaross.de bereitsteht, kann nach Aktualisierungen gesucht werden.";
        else if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "UpdatePublicKey.pem")))
            _status.Text = "Die Adresse wurde gespeichert. Der öffentliche Signaturschlüssel für Programmaktualisierungen fehlt noch. Hinweise stehen in docs/UPDATE_SYSTEM.md.";
    }

    private void RefreshEntries()
    {
        _entries.ItemsSource = null;
        _entries.ItemsSource = _diagnostics.GetRecentEntries(200).Select(entry => entry.ToString()).ToArray();
    }

    private void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(_diagnostics.GetLogDirectory());
            Process.Start(new ProcessStartInfo(_diagnostics.GetLogDirectory()) { UseShellExecute = true });
        }
        catch (Exception ex) { _diagnostics.Error("Protokollordner", ex); _status.Text = UserMessageFormatter.ToGerman(ex); }
    }

    private static Border Card() => new()
    {
        Background = AppearanceTheme.Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(13), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 12)
    };

    private static UIElement Field(string label, Control control)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brush("Muted"), Margin = new Thickness(1, 0, 0, 4) });
        panel.Children.Add(control);
        return panel;
    }

    private static Button MakeButton(string label, bool primary, string tooltip) => new()
    {
        Content = label, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(4, 0, 0, 0),
        Background = primary ? Brush("Accent") : Brush("Panel"),
        Foreground = primary ? Brush("OnAccent") : Brush("Ink"),
        BorderBrush = primary ? Brush("AccentInk") : Brush("Line"),
        BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand, ToolTip = tooltip
    };

    private static SolidColorBrush Brush(string role) => AppearanceTheme.Brush(role);
}
