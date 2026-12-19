// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using System.IO;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class AttachmentWatcherWindow : Window
{
    private readonly AccountConfig _account;
    private readonly MailSummary _message;
    private readonly MailService _mail;
    private readonly bool _openPgp;
    private readonly bool _encrypted;
    private readonly bool _localOnly;
    private readonly string[] _localParts;
    private readonly ListBox _list = new();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush("Ink") };
    private readonly TextBlock _details = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted") };
    private readonly ProgressBar _progress = new() { Height = 14, Minimum = 0, Margin = new Thickness(0, 8, 0, 4) };
    private readonly TextBlock _status = new() { Text = "Dateien werden erst nach deiner Auswahl geladen.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted") };
    private readonly Button _save = new() { Content = "Anhang kontrolliert speichern", Padding = new Thickness(12, 7, 12, 7), ToolTip = "Den ausgewählten Anhang einzeln laden, lokal prüfen und am gewählten Ort speichern. Er wird nicht geöffnet oder gestartet." };
    private readonly Button _cancel = new() { Content = "Abbrechen", Padding = new Thickness(12, 7, 12, 7), IsEnabled = false, ToolTip = "Den laufenden Download abbrechen und die unvollständige temporäre Datei verwerfen." };
    private readonly Button _cache = new() { Content = "Für Offline-Zugriff speichern", Padding = new Thickness(12, 7, 12, 7), IsEnabled = false,
        ToolTip = "Diesen Anhang ausdrücklich in den verschlüsselten Offline-Speicher laden. Die Nachricht muss dort bereits vorhanden sein." };
    private CancellationTokenSource? _downloadCancellation;

    public AttachmentWatcherWindow(AccountConfig account, MailSummary message, MailService mail,
        MailAttachmentInfo[]? protectedAttachments = null, bool encrypted = false, bool localOnly = false, string[]? localParts = null)
    {
        _account = account;
        _message = message;
        _mail = mail;
        _openPgp = protectedAttachments is not null;
        _encrypted = encrypted;
        _localOnly = localOnly;
        _localParts = localParts ?? (_openPgp ? protectedAttachments!.Select(item => item.PartSpecifier).ToArray() : []);
        Title = "SaarOSS Mail – Anhang-Wächter";
        Width = 900; Height = 680; MinWidth = 680; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("Canvas");

        var root = new DockPanel { Margin = new Thickness(18) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock { Text = "SaarOSS Anhang-Wächter", FontSize = 23, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        header.Children.Add(new TextBlock { Text = "Anlagen werden nicht automatisch geladen, entpackt, geöffnet oder gestartet. Die lokale Prüfung ist kein Virenscan und keine Sicherheitsgarantie.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), Margin = new Thickness(0, 5, 0, 0) });
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _save.Click += async (_, _) => await SaveSelectedAsync();
        _cache.Click += async (_, _) => await CacheSelectedAsync();
        _cancel.Click += (_, _) => _downloadCancellation?.Cancel();
        ToolTipService.SetShowOnDisabled(_cache, true);
        if (!_localOnly && !_openPgp) footer.Children.Add(_cache);
        footer.Children.Add(_cancel); footer.Children.Add(_save);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        body.Children.Add(_list);
        _list.Margin = new Thickness(0, 0, 8, 0); _list.BorderBrush = Brush("Line"); _list.Background = AppearanceTheme.Brush("Panel");
        var attachments = protectedAttachments ?? _message.Attachments;
        _list.ItemsSource = attachments;
        _list.DisplayMemberPath = nameof(MailAttachmentInfo.OriginalFileName);
        _list.SelectionChanged += (_, _) => UpdateSelected();
        var attachmentMenu = new ContextMenu();
        _list.ContextMenu = attachmentMenu;
        LocalContextMenu.SelectUnderPointer(_list);
        _list.ContextMenuOpening += (_, args) =>
        {
            attachmentMenu.Items.Clear();
            if (_list.SelectedItem is not MailAttachmentInfo) { args.Handled = true; return; }
            attachmentMenu.Items.Add(LocalContextMenu.Action("Anhang kontrolliert speichern …", (string)_save.ToolTip,
                async () => await SaveSelectedAsync(), _save.IsEnabled));
        };
        var splitter = new GridSplitter { Width = 7, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, Background = Brush("Edge"), ShowsPreview = true, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Cursor = System.Windows.Input.Cursors.SizeWE, ToolTip = "Breite der Anhangsliste ändern." };
        Grid.SetColumn(splitter, 1); body.Children.Add(splitter);

        var detailPanel = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(detailPanel, 2); body.Children.Add(detailPanel);
        detailPanel.Children.Add(new TextBlock { Text = "Prüfstatus", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        detailPanel.Children.Add(_summary);
        var technical = new Expander { Header = "Technische Einzelheiten", IsExpanded = false, Margin = new Thickness(0, 12, 0, 0), ToolTip = "Lokale Dateisignatur, SHA-256 und zusätzliche Namenshinweise anzeigen." };
        technical.Content = _details; detailPanel.Children.Add(technical);
        detailPanel.Children.Add(new TextBlock { Text = "Virenschutz", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brush("Ink"), Margin = new Thickness(0, 16, 0, 0) });
        detailPanel.Children.Add(new TextBlock { Text = WindowsAntivirusStatus.Describe() + " Beim ausdrücklich gewählten Speichern kann Windows Attachment Manager lokale Vertrauensdienste einbeziehen. Ein Scanurteil wird nicht unterstellt. Für AVG wird kein CLI-Scan gestartet.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted") });
        detailPanel.Children.Add(_progress);
        detailPanel.Children.Add(_status);
        DockPanel.SetDock(body, Dock.Top); root.Children.Add(body);
        Content = root;
        if (attachments.Length > 0) _list.SelectedIndex = 0;
        else _summary.Text = "Für diese Nachricht wurden keine unterstützten Dateianlagen in der IMAP-Struktur gefunden.";
        Closing += (_, _) => _downloadCancellation?.Cancel();
    }

    private void UpdateSelected()
    {
        if (_list.SelectedItem is not MailAttachmentInfo item) return;
        var safeName = AttachmentSafetyAnalyzer.SanitizeFileName(item.OriginalFileName);
        var size = item.EncodedSize == 0 ? "Größe vom Server nicht angegeben" : $"Übertragene MIME-Größe: {FormatSize(item.EncodedSize)}";
        _summary.Text = $"Dateiname: {safeName}\n{size}\nGemeldeter Dateityp: {item.MimeType}\nDateiinhalt: noch nicht geladen und daher nicht geprüft.\n\nDer Server stellt die Angaben zum Dateinamen, Typ und zur Größe bereit; diese Angaben sind nicht vertrauenswürdig.";
        if (_localOnly)
            _summary.Text += "\n" + (_localParts.Contains(item.PartSpecifier, StringComparer.Ordinal) ? "Lokal verfügbar." : "Dieser Anhang wurde nicht lokal gespeichert.");
        var metadata = AttachmentSafetyAnalyzer.InspectMetadata(item.OriginalFileName, item.MimeType);
        var level = metadata.Executable ? SecurityFindingLevel.Severe : metadata.Concealed || metadata.Macro
            ? SecurityFindingLevel.Suspicion : SecurityFindingLevel.Information;
        _details.Text = level.Caption() + " · Angaben des Nachrichtenkopfs\n" + string.Join("\n", metadata.Findings) +
            "\nDateisignatur und Prüfsumme werden erst nach einem ausdrücklich gewählten, vollständig abgeschlossenen Download berechnet. Unbekannte Formate bleiben ungeprüft.";
        _status.Text = "Dateien werden erst nach deiner Auswahl geladen.";
        _progress.Value = 0;
        _save.IsEnabled = _downloadCancellation is null && item.EncodedSize <= AttachmentSafetyAnalyzer.MaximumAttachmentBytes &&
            (!_localOnly || _localParts.Contains(item.PartSpecifier, StringComparer.Ordinal));
        _cache.IsEnabled = _downloadCancellation is null && !_localOnly && !_openPgp && !OfflineNetwork.IsOffline &&
            item.EncodedSize <= AttachmentSafetyAnalyzer.MaximumAttachmentBytes;
        if (_localOnly) _save.ToolTip = _save.IsEnabled ? "Den lokal vorhandenen Anhang kontrolliert in eine neue Datei exportieren."
            : "Dieser Anhang ist in der aktuellen Ansicht nicht lokal verfügbar.";
        if (item.EncodedSize > AttachmentSafetyAnalyzer.MaximumAttachmentBytes)
            _status.Text = "Der Server meldet mehr als 20 MiB. Dieser Anhang wird aus Sicherheitsgründen nicht heruntergeladen.";
    }

    private async Task CacheSelectedAsync()
    {
        if (!_cache.IsEnabled || _downloadCancellation is not null || _list.SelectedItem is not MailAttachmentInfo item) return;
        using var request = new CancellationTokenSource();
        _downloadCancellation = request;
        _list.IsEnabled = _cache.IsEnabled = _save.IsEnabled = false;
        _cancel.IsEnabled = _progress.IsIndeterminate = true;
        _status.Text = "Lade den Anhang für den verschlüsselten Offline-Speicher …";
        try
        {
            var token = request.Token;
            var limits = (await new MailPreferencesStore().LoadAsync()).OfflineStorage?.Normalize() ?? new OfflineLimits();
            var header = await Task.Run(() => OfflineDesktop.Store.Header(_message.Identity), token);
            if (header is null) throw new InvalidDataException("Synchronisiere zuerst den Ordner im Offline-Zentrum.");
            if (!header.AvailableAttachments.Contains(item.PartSpecifier, StringComparer.Ordinal))
            {
                using var source = await _mail.OpenOfflineSourceAsync(_account, _message.FolderPath, token);
                if (source.UidValidity != _message.UidValidity) throw new MailboxChangedException();
                var bytes = await source.AttachmentAsync(_message, item, limits, token) ??
                    throw new InvalidDataException("Der Anhang ist nicht verfügbar oder überschreitet die eingestellte Offline-Grenze.");
                try
                {
                    if (source.UidValidity != _message.UidValidity) throw new MailboxChangedException();
                    await Task.Run(() => OfflineDesktop.Store.SaveAttachment(_message.Identity, item.PartSpecifier, bytes, limits, token), token);
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            }
            _status.Text = "Der Anhang ist im verschlüsselten Offline-Speicher verfügbar.";
        }
        catch (OperationCanceledException) { _status.Text = "Offline-Abruf abgebrochen."; }
        catch (InvalidDataException error) { _status.Text = error.Message; }
        catch (Exception error) { _status.Text = UserMessageFormatter.ToGerman(error); }
        finally
        {
            _downloadCancellation = null;
            _list.IsEnabled = true;
            _cancel.IsEnabled = _progress.IsIndeterminate = false;
            _cache.IsEnabled = _save.IsEnabled = !OfflineNetwork.IsOffline && item.EncodedSize <= AttachmentSafetyAnalyzer.MaximumAttachmentBytes;
        }
    }

    private async Task SaveSelectedAsync()
    {
        if (_list.SelectedItem is not MailAttachmentInfo item || _downloadCancellation is not null) return;
        if (_localOnly && !_localParts.Contains(item.PartSpecifier, StringComparer.OrdinalIgnoreCase)) return;
        var name = AttachmentSafetyAnalyzer.SanitizeFileName(item.OriginalFileName);
        var dialog = new SaveFileDialog { Title = "Anhang ausdrücklich speichern", FileName = name, AddExtension = false, OverwritePrompt = false, CheckPathExists = true };
        if (dialog.ShowDialog(this) != true) return;
        if (File.Exists(dialog.FileName))
        {
            _status.Text = "Diese Datei ist bereits vorhanden. SaarOSS Mail überschreibt sie nicht. Wähle einen anderen Namen oder Speicherort.";
            return;
        }

        var decrypt = _encrypted ? OpenPgpDesktop.AskUnlock(this) : null;
        if (_encrypted && decrypt is null) return;
        using var request = new CancellationTokenSource();
        _downloadCancellation = request;
        _list.IsEnabled = false;
        _cache.IsEnabled = false;
        _save.IsEnabled = false; _cancel.IsEnabled = true; _progress.IsIndeterminate = item.EncodedSize == 0;
        _status.Text = _localOnly ? "Der gespeicherte Anhang wird lokal geprüft …" : "Anhang wird verschlüsselt vom Mailserver geladen. Noch keine Dateiprüfung abgeschlossen …";
        _summary.Text = $"Dateiname: {name}\nGemeldeter Dateityp: {item.MimeType}\nÜbertragung läuft; eine unvollständige Datei wird bei Abbruch verworfen.";
        var reporter = new Progress<AttachmentDownloadProgress>(report =>
        {
            if (!ReferenceEquals(_downloadCancellation, request) || request.IsCancellationRequested) return;
            if (report.TotalBytes > 0) { _progress.IsIndeterminate = false; _progress.Maximum = report.TotalBytes; _progress.Value = Math.Min(report.BytesTransferred, report.TotalBytes); }
            _status.Text = report.TotalBytes > 0
                ? $"Übertragen: {FormatSize(report.BytesTransferred)} von {FormatSize(report.TotalBytes)}"
                : $"Übertragen: {FormatSize(report.BytesTransferred)}";
        });
        try
        {
            var result = _openPgp ? await _mail.SaveOpenPgpAttachmentAsync(_account, _message, item, dialog.FileName,
                decrypt?.Material, decrypt?.Passphrase, reporter, request.Token, _localOnly) :
                _localOnly ? await MailService.ExportOfflineAttachmentAsync(_message, item, dialog.FileName, request.Token) :
                await _mail.SaveAttachmentAsync(_account, _message.FolderPath, _message.Uid, item, dialog.FileName, reporter, request.Token, _message.UidValidity);
            _progress.IsIndeterminate = false; _progress.Value = _progress.Maximum;
            _summary.Text = $"Gespeichert: {result.Inspection.SuggestedFileName}\nGröße: {FormatSize(result.Inspection.Size)}\nErkanntes Format: {result.Inspection.DetectedFormat}\nDatei wurde nicht geöffnet oder gestartet.";
            var level = result.Inspection.IsHighRisk ? SecurityFindingLevel.Severe : SecurityFindingLevel.Information;
            _details.Text = level.Caption() + " · Lokale Dateiüberprüfung\n" +
                string.Join("\n• ", new[] { $"SHA-256: {result.Inspection.Sha256}" }.Concat(result.Inspection.Findings));
            _status.Text = result.SystemHandling;
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Download abgebrochen. Die unvollständige temporäre Datei wurde verworfen.";
            _summary.Text = "Es wurde keine vollständige Datei gespeichert.";
        }
        catch (Exception exception)
        {
            _status.Text = "Der Anhang konnte nicht sicher fertiggestellt werden: " + UserMessageFormatter.ToGerman(exception);
            _summary.Text = "Kein erfolgreich abgeschlossener Download bestätigt. Prüfe Dateiname, Speicherplatz und Verbindung.";
        }
        finally
        {
            if (decrypt is { } unlock) Array.Clear(unlock.Passphrase);
            _downloadCancellation = null;
            _list.IsEnabled = true;
            _save.IsEnabled = _list.SelectedItem is MailAttachmentInfo selected && selected.EncodedSize <= AttachmentSafetyAnalyzer.MaximumAttachmentBytes &&
                (!_localOnly || _localParts.Contains(selected.PartSpecifier, StringComparer.Ordinal));
            _cancel.IsEnabled = false;
            _cache.IsEnabled = !_localOnly && !_openPgp && !OfflineNetwork.IsOffline && _save.IsEnabled;
        }
    }

    private static string FormatSize(long size) => size < 1024 ? $"{size} Byte" : size < 1024 * 1024 ? $"{size / 1024d:0.#} KiB" : $"{size / (1024d * 1024):0.##} MiB";
    private static SolidColorBrush Brush(string role) => AppearanceTheme.Brush(role);
}
