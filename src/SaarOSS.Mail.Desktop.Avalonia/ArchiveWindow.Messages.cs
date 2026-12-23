// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private const int PageSize = 100;
    private readonly ObservableCollection<OfflineMailHeader> _rows = [];
    private IOfflineArchiveView? _archive;
    private OfflineFolder[] _folders = [];
    private Dictionary<string, string> _accountNames = new(StringComparer.Ordinal);
    private OfflineFolder? _currentFolder;
    private SmartFolder? _currentSmart;
    private OfflineArchiveCursor? _cursor;
    private OfflineSearch _activeQuery = new();
    private readonly SemaphoreSlim _storeAccess = new(1, 1);
    private CancellationTokenSource? _listRequest;
    private CancellationTokenSource? _readerRequest;
    private bool _changingArchive;
    private bool _more;
    private int _pageOffset;
    private bool _closing;
    private bool _allowClose;
    private MessageIdentity? _lastOpened;

    private async Task OpenArchive()
    {
        if (_changingArchive || !StorageProvider.CanOpen) return;
        _changingArchive = true;
        _refresh?.Cancel();
        _liveReader?.Cancel();
        ApplyNetworkPolicy();
        OfflineArchiveSession? candidate = null;
        char[]? password = null;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Verschlüsselte Offline-Sicherung auswählen",
                AllowMultiple = false, FileTypeFilter = [new("SaarOSS Offline-Sicherung") { Patterns = ["*.saaroffline"] }]
            });
            if (files.SingleOrDefault()?.TryGetLocalPath() is not { } path) return;
            if (!string.Equals(Path.GetExtension(path), ".saaroffline", StringComparison.OrdinalIgnoreCase) ||
                OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                _activity.Text = "Wähle eine lokale Datei mit der Endung .saaroffline.";
                return;
            }

            var prompt = CreateDialog("Sicherungskennwort", 460);
            var input = new TextBox { PasswordChar = '●', MaxLength = 256, IsUndoEnabled = false };
            Configure(input, "Sicherungskennwort", "Das beim Erstellen dieser Sicherung gewählte Kennwort eingeben.");
            var examine = Button("Vorschau prüfen", "Integrität und Inhalt der verschlüsselten Offline-Sicherung lokal prüfen.", () =>
            {
                var result = input.Text?.ToCharArray();
                input.Clear();
                prompt.Close(result);
                return Task.CompletedTask;
            });
            examine.IsDefault = true;
            prompt.Content = DialogContent(Text("Gib das Kennwort der ausgewählten Sicherung ein.", wrap: true),
                input, Actions(Cancel(prompt), examine));
            prompt.Opened += (_, _) => input.Focus();
            password = await prompt.ShowDialog<char[]?>(this);
            if (password is null) return;
            _activity.Text = "Verschlüsselte Sicherung wird geprüft …";
            candidate = new OfflineArchiveSession(_profile);
            var preview = await Task.Run(() => candidate.Inspect(path, password, CancellationToken.None));

            var approval = CreateDialog("Offline-Sicherung · Importvorschau", 520);
            var accept = Button("Für diese Sitzung öffnen", "Diese geprüfte Sicherung als getrennte, verschlüsselte Sitzungskopie öffnen.", () =>
            {
                approval.Close(true);
                return Task.CompletedTask;
            });
            approval.Content = DialogContent(Text(
                $"Geprüfter Inhalt: {preview.Messages:N0} Nachrichten und {preview.Attachments:N0} lokal gespeicherte Anhänge.\n\n" +
                "Geöffnet wird der gesamte Offline-Nachrichtenbestand für diese Sitzung. Kontozugänge, OAuth-Token, private Schlüssel und WPF-Einstellungen werden nicht übernommen.",
                13, wrap: true), Text("SHA-256 · " + preview.Sha256, 11, "Muted", wrap: true), Actions(Cancel(approval), accept));
            if (!await approval.ShowDialog<bool>(this))
            {
                _activity.Text = "Öffnen der Sicherung abgebrochen.";
                return;
            }

            _activity.Text = "Getrennte verschlüsselte Sitzungskopie wird geöffnet …";
            var navigation = await Task.Run(() =>
            {
                candidate.Open(path, password, preview, CancellationToken.None);
                var folders = candidate.Store.Folders().OrderBy(folder => folder.Role != MailboxRole.Inbox)
                    .ThenBy(folder => folder.Path, StringComparer.CurrentCultureIgnoreCase).ToArray();
                var labels = folders.Select(folder => folder.AccountId).Distinct(StringComparer.Ordinal).Select((id, i) =>
                {
                    var row = candidate.Store.Search(new(AccountId: id, Limit: 1, IncludeBody: false)).Messages.FirstOrDefault();
                    return (id, name: string.IsNullOrWhiteSpace(row?.Summary.AccountName) ? $"Konto {i + 1}" : row.Summary.AccountName);
                }).ToDictionary(item => item.id, item => item.name, StringComparer.Ordinal);
                return (folders, labels);
            });
            await ReleaseArchive();
            _archive = candidate;
            candidate = null;
            _folders = navigation.folders;
            _accountNames = navigation.labels;
            _currentFolder = null;
            _currentSmart = SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.All);
            ApplyNetworkPolicy();
            RenderNavigation();
            await LoadPageAsync(false, whileOpening: true);
        }
        catch (InvalidDataException)
        {
            _activity.Text = "Die Sicherung konnte nicht geprüft oder geöffnet werden. Prüfe Kennwort, Dateiformat und Integrität der Datei.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            _activity.Text = "Die Offline-Sicherung konnte nicht geöffnet werden. Prüfe Speicherort, Dateizugriff und Datenbank.";
        }
        finally
        {
            if (password is not null) Array.Clear(password);
            DisposeArchive(candidate);
            _changingArchive = false;
            ApplyNetworkPolicy();
            if (_archive is null) { RenderNavigation(); ApplyLiveRows(); }
        }
    }

    private async Task CloseArchive()
    {
        if (_changingArchive) return;
        _changingArchive = true;
        RefreshAvailability();
        try
        {
            await ReleaseArchive();
            _activity.Text = "Die Offline-Ansicht wurde geschlossen.";
            _subject.Text = "Öffne eine verschlüsselte Offline-Sicherung.";
            RenderNavigation();
        }
        finally
        {
            _changingArchive = false;
            ApplyNetworkPolicy();
            ApplyLiveRows();
        }
    }

    private async Task ReleaseArchive()
    {
        _listRequest?.Cancel();
        _readerRequest?.Cancel();
        await _storeAccess.WaitAsync();
        try
        {
            DisposeArchive(_archive);
            _archive = null;
            _folders = [];
            _accountNames.Clear();
            _pinned.Clear();
            _expandedAccounts.Clear();
            _currentFolder = null;
            _currentSmart = null;
            _rows.Clear();
            _selection.Clear();
            _lastOpened = null;
            _cursor = null;
            _pageOffset = 0;
            _more = false;
            _folderTitle.Text = "Nachrichten";
            ResetReader();
            ShowSelection();
        }
        finally { _storeAccess.Release(); }
    }

    private void DisposeArchive(IOfflineArchiveView? archive)
    {
        try { archive?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _activity.Text = "Der Sitzungsschlüssel wurde verworfen. Windows oder Linux konnte eine verschlüsselte Sitzungsdatei noch nicht entfernen.";
        }
    }

    private async void Finish(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closing || _changingArchive) return;
        _closing = true;
        _automaticFetch.Stop();
        ApplyNetworkPolicy();
        CaptureLayout();
        if (!_profileRestoreQueued) TrySaveMailPreferences();
        await CloseArchive();
        try
        {
            if (!_profileRestoreQueued) _profile.SaveLayout(_layout);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _activity.Text = "Die Ansichtseinstellungen konnten nicht gespeichert werden. Prüfe den getrennten Avalonia-Speicherort.";
            _closing = false;
            _automaticFetch.Start();
            ApplyNetworkPolicy();
            return;
        }
        _allowClose = true;
        Close();
    }

    private Task LoadNext() => LoadPageAsync(true);

    private async Task LoadPageAsync(bool next, bool whileOpening = false)
    {
        if (_archive is null)
        {
            if (next) await MoreLiveAsync();
            else
            {
                await LoadCachedScopeAsync(reset: true);
                ApplyLiveRows();
            }
            return;
        }
        if (_archive is not { } archive || _closing || _changingArchive && !whileOpening) return;
        _listRequest?.Cancel();
        _readerRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _listRequest = request;
        var token = request.Token;
        var smart = _currentSmart;
        var folder = _currentFolder;
        var scope = smart is null ? null : _folders.Where(item => smart.IncludesFolder(new(item.Path, item.Role, true, false), smart.BaseCriteria))
            .Select(item => new OfflineFolderScope(item.AccountId, item.Path)).ToHashSet();
        if (!next)
        {
            _folderTitle.Text = folder is null ? smart?.Title ?? "Nachrichten" : DisplayPath(folder);
            _activeQuery = new OfflineSearch(_search.Text?.Trim() ?? "", folder?.AccountId, folder?.Path,
                Read: _filter.SelectedIndex == 4 ? true : _filter.SelectedIndex == 1 || smart?.BaseCriteria.Read == SmartReadStatus.Unread ? false : null,
                Flagged: _filter.SelectedIndex == 2 || smart?.BaseCriteria.Flagged == true ? true : null,
                Attachments: _filter.SelectedIndex == 3 ? true : null, Limit: PageSize);
            _cursor = null;
            _pageOffset = 0;
        }
        else _pageOffset += _rows.Count;
        if (_filter.SelectedIndex == 4 && smart?.BaseCriteria.Read == SmartReadStatus.Unread) scope = [];
        var cursor = _cursor;
        var query = _activeQuery;
        _selection.Clear();
        _lastOpened = null;
        _rows.Clear();
        ShowSelection();
        ResetReader("Nachrichten werden lokal geladen …");
        _activity.Text = "Verschlüsselte Offline-Kopie wird lokal durchsucht …";
        RefreshAvailability();
        try
        {
            await _storeAccess.WaitAsync(token);
            OfflineSearchResult result;
            try { result = await Task.Run(() => archive.Store.BrowseArchive(query, cursor, scope, token), token); }
            finally { _storeAccess.Release(); }
            token.ThrowIfCancellationRequested();
            _cursor = result.Messages.Length > 0 ? OfflineArchiveCursor.From(result.Messages[^1].Summary) : cursor;
            foreach (var row in OrderForDisplay(result.Messages)) _rows.Add(row);
            _more = _rows.Count > 0 && _pageOffset + _rows.Count < result.TotalMatches;
            ResetReader(_rows.Count == 0 ? "Keine passenden Offline-Nachrichten." : "Wähle eine Nachricht aus, um sie zu lesen.");
            _activity.Text = $"{result.TotalMatches:N0} Treffer in der Offline-Sicherung · Seite {_pageOffset / PageSize + 1:N0}" +
                (result.OpenPgpNotSearched > 0 && query.Text.Length > 0 ? " · OpenPGP-Volltext nicht durchsucht" : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!token.IsCancellationRequested)
            {
                _more = false;
                _activity.Text = "Nachrichten konnten aus der geschützten Kopie nicht geladen werden.";
                ResetReader("Nachrichten konnten nicht geladen werden.");
            }
        }
        finally
        {
            if (ReferenceEquals(_listRequest, request)) _listRequest = null;
            ShowSelection();
            RefreshAvailability();
        }
    }

    private async Task ShowMessageAsync(OfflineMailHeader? row)
    {
        if (_archive is null)
        {
            await ShowLiveMessageAsync(row);
            return;
        }
        _readerRequest?.Cancel();
        if (_listRequest is not null || _archive is not { } archive || row is null)
        {
            ResetReader(_archive is null ? "Öffne eine verschlüsselte Offline-Sicherung." : "Wähle eine Nachricht aus, um sie zu lesen.");
            return;
        }

        using var request = new CancellationTokenSource();
        _readerRequest = request;
        var token = request.Token;
        _lastOpened = row.Summary.Identity;
        PresentHeader(row.Summary);
        _body.Text = "";
        _safety.Text = "Schutzakte · wird geladen …";
        _evidence.Text = "";
        try
        {
            var contactIndex = await LoadContactIndexAsync();
            await _storeAccess.WaitAsync(token);
            ReaderSecurity content;
            try { content = await Task.Run(() => DescribeMessage(archive.Store, row, contactIndex), token); }
            finally { _storeAccess.Release(); }
            token.ThrowIfCancellationRequested();
            _body.Text = ReadableMessageText(content);
            _body.CaretIndex = 0;
            _safety.Text = content.Summary;
            _evidence.Text = content.Details;
            _contactEvidence = content.Evidence;
            _readerSecurity = content;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or CryptographicException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!token.IsCancellationRequested)
            {
                _body.Text = "Diese Nachricht konnte aus der geschützten Kopie nicht geladen werden.";
                _safety.Text = "Schutzakte · Nicht geprüft";
            }
        }
        finally { if (ReferenceEquals(_readerRequest, request)) _readerRequest = null; }
    }

    private static ReaderSecurity DescribeMessage(OfflineMailStore store, OfflineMailHeader row, ContactIndex? contactIndex)
    {
        var fallback = row.Availability == OfflineAvailability.OpenPgp
            ? "Diese Nachricht verwendet OpenPGP. Wähle in der Schutzakte „OpenPGP prüfen oder entschlüsseln“."
            : "Für diese Nachricht ist kein lesbarer Offline-Inhalt gespeichert.";
        var body = row.Availability == OfflineAvailability.Content ? store.Body(row.Summary.Identity) : null;
        return DescribeContent(row.Summary, body, row.Stale, contactIndex, fallback);
    }

    private static ReaderSecurity DescribeContent(MailSummary item, OfflineMailBody? body, bool stale, ContactIndex? contactIndex,
        string fallback = "Für diese Nachricht ist kein lesbarer Inhalt verfügbar.")
    {
        var text = body?.SafeText;
        var evidence = body?.SafetyHeaders;
        var analysis = LocalMessageSecurityAnalyzer.Analyze(evidence, text?.Text ?? "", item.AttachmentNames,
            text?.HtmlConvertedToText == true, text?.PreservedLinks, text?.WasLoaded == true && !text.Limited, item.Subject, item.Attachments);
        var phishing = analysis.Phishing;
        var contacts = ReaderContactFindings(contactIndex, item, evidence);
        var contactWarnings = contacts.Where(finding => finding.AttentionRequired).ToArray();
        if (contactWarnings.Length > 0)
        {
            var findings = contactWarnings.Select(finding => new PhishingFinding("Kontakt-Wächter · " + finding.Label,
                finding.Detail, finding.Advice, ContactWatcher.Limits)).ToArray();
            phishing = phishing with
            {
                Status = phishing.Status is PhishingStatus.Severe or PhishingStatus.Multiple ? phishing.Status : PhishingStatus.Attention,
                Findings = [.. phishing.Findings, .. findings]
            };
        }
        var links = LocalLinkWatcher.Inspect(analysis);
        var warnings = links.Count(link => link.Risk != LinkRisk.None);
        var notices = new List<string>();
        if (stale) notices.Add("Älterer Offline-Stand");
        if (evidence?.ReplyToDiffers == true) notices.Add("Abweichende Antwortadresse");
        if (phishing.Status is PhishingStatus.Severe or PhishingStatus.Multiple or PhishingStatus.Attention)
            notices.Add(phishing.Status == PhishingStatus.Severe ? "Schwerwiegender Phishing-Hinweis" : "Lokale Phishing-Hinweise");
        if (contactWarnings.Length > 0) notices.Add("Kontakt-Wächter meldet Auffälligkeiten");
        if (warnings > 0) notices.Add($"{warnings} auffällige Linkziele");
        if (text?.WasLoaded != true) notices.Add("Inhalt ungeprüft");
        else if (text.Limited || phishing.Status == PhishingStatus.Incomplete) notices.Add("Prüfung unvollständig");
        if (notices.Count == 0) notices.Add("Nurtext · lokal geprüft");
        var summary = "Schutzakte · " + string.Join(" · ", notices);
        var details = new List<string> { "Lokale Hinweise bestätigen keine Absenderidentität.", "Absender: " + item.SenderAddress };
        if (evidence?.ReplyToDiffers == true) details.Add("Abweichende Antwortadresse: " + evidence.ReplyToHeader);
        if (evidence?.AuthenticationResults is { Length: > 0 }) details.Add("Angaben zur Absenderauthentifizierung stammen aus ungeprüften Nachrichtenköpfen.");
        if (text?.HtmlConvertedToText == true) details.Add("HTML wurde für die Anzeige in Nurtext umgewandelt.");
        if (text?.Limited == true) details.Add("Der gesicherte Nachrichtentext ist gekürzt.");
        if (item.HasAttachments) details.Add($"Anhänge laut Ordnerübersicht: {item.AttachmentNames.Length}. Dateiinhalt und Virenscannergebnis sind ungeprüft.");
        details.AddRange(phishing.Findings.Take(8).Select(finding => finding.Title + " · " + finding.Reason));
        details.AddRange(contacts.Where(finding => !finding.AttentionRequired)
            .Select(finding => "Kontakt-Wächter · " + finding.Label + " · " + finding.Detail + " " + finding.Advice));
        details.AddRange(links.Where(link => link.Risk != LinkRisk.None).Take(12).Select(link => $"{link.Domain} · {string.Join(" · ", link.Findings)}"));
        return new(item, text is not null ? text.Text : fallback, summary, string.Join("\n", details), evidence,
            analysis, phishing, contacts, links)
        {
            FormattedMarkup = text?.FormattedMarkup,
            CanRequestFormattedBody = text?.CanRequestFormattedBody == true
        };
    }

    private void PresentHeader(MailSummary item)
    {
        _pgpReader = null;
        _contactHeader = item;
        _contactEvidence = null;
        _readerSecurity = null;
        _subject.Text = item.Subject;
        ToolTip.SetTip(_subject, item.Subject);
        _from.Text = "Von: " + item.Sender;
        _to.Text = "An: " + item.Recipients;
        _when.Text = item.DateLabel + " · " + item.AccountName + " / " + item.FolderPath;
        ToolTip.SetTip(_from, item.SenderAddress);
        ToolTip.SetTip(_to, item.Recipients);
    }

    private static string ReadableMessageText(ReaderSecurity content)
    {
        var display = content.Body;
        foreach (var address in content.Links.Where(link => !link.IsEmbeddedDestination)
            .Select(link => link.OriginalAddress).Where(value => value.Length > 116).Distinct(StringComparer.Ordinal)
            .OrderByDescending(value => value.Length))
            display = display.Replace(address, address[..74] + " … " + address[^24..] + " [Link-Wächter]", StringComparison.Ordinal);
        return display;
    }

    private void ResetReader(string title = "Wähle eine Nachricht aus, um sie zu lesen.")
    {
        _pgpReader = null;
        _contactHeader = null;
        _contactEvidence = null;
        _readerSecurity = null;
        _subject.Text = title;
        ToolTip.SetTip(_subject, title);
        _composeSource = null;
        _from.Text = _to.Text = _when.Text = _body.Text = _evidence.Text = "";
        ToolTip.SetTip(_from, null);
        ToolTip.SetTip(_to, null);
        _safety.Text = "Schutzakte · Noch keine Nachricht geprüft";
    }

    private Control MakeRow(OfflineMailHeader? row)
    {
        // Avalonia kann beim Freigeben eines ListBoxItem die Vorlage noch einmal ohne Inhalt aufrufen.
        if (row is null) return new Border();
        var item = row.Summary;
        var compact = _layout.Appearance.Density == MessageDensity.Compact;
        var check = new CheckBox();
        if (compact)
        {
            check.Height = 21;
            check.MinHeight = 0;
            check.Padding = new Thickness(0);
        }
        Configure(check, "Nachricht markieren", "Diese Nachricht für die aktuelle Auswahl markieren oder abwählen.");
        check.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(MailSummary.IsBatchSelected)) { Source = item, Mode = BindingMode.OneWay });
        check.Click += (_, _) => Toggle(row);
        var status = Text(item.IsRead ? "★" : "●", item.IsRead ? 14 : 16, item.IsRead ? "ReadStar" : "Unread");
        Avalonia.Automation.AutomationProperties.SetName(status, item.IsRead ? "Gelesen" : "Ungelesen");
        var flags = Text((item.IsFlagged ? "⚑" : "") + (item.HasAttachments ? " 📎" : ""), tone: "Attention");
        ToolTip.SetTip(status, (item.IsRead ? "Gelesen" : "Ungelesen") + (_archive is not null ? " laut Sicherung" : " laut Server"));
        ToolTip.SetTip(flags, (item.IsFlagged ? "Wichtig. " : "") + (item.HasAttachments ? "Enthält Anhänge." : ""));
        var statusLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { status, flags } };
        var subject = Text(item.Subject, weight: item.IsRead ? FontWeight.Normal : FontWeight.Bold);
        ToolTip.SetTip(subject, item.Subject);
        var sender = Text(item.Sender, weight: item.IsRead ? FontWeight.Normal : FontWeight.SemiBold);
        ToolTip.SetTip(sender, item.SenderAddress);
        var account = Text(item.AccountName, tone: "Muted");
        ToolTip.SetTip(account, item.AccountName + " · " + item.FolderPath);
        var dateCell = Text(item.DateLabel);
        ToolTip.SetTip(dateCell, item.DateLabel);
        var sizeCell = Text(item.SizeLabel, tone: "Muted");
        ToolTip.SetTip(sizeCell, $"{item.SizeLabel} · {item.Size:N0} Byte");
        var line = TableRow(check, new()
        {
            [MessageColumn.Status] = statusLine, [MessageColumn.Sender] = sender, [MessageColumn.Subject] = subject,
            [MessageColumn.Date] = dateCell, [MessageColumn.Size] = sizeCell, [MessageColumn.Account] = account,
            [MessageColumn.Flag] = Text(item.IsFlagged ? "⚑" : "", tone: "Attention"),
            [MessageColumn.Attachment] = Text(item.HasAttachments ? "📎" : "", tone: "Attention"),
            [MessageColumn.Recipient] = Text(item.Recipients), [MessageColumn.Folder] = Text(item.FolderPath)
        });
        if (!item.IsRead)
        {
            var marker = new Border { Width = 3, CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(-4, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
            BindBrush(marker, Border.BackgroundProperty, "Unread");
            Grid.SetRowSpan(marker, 3);
            line.Children.Add(marker);
        }
        line.MinHeight = _layout.Appearance.RowHeight > 0 ? _layout.Appearance.RowHeight :
            compact ? 22 : _layout.Appearance.Density is MessageDensity.Large ? 44 : 33;
        if (RgbColor.TryParse(item.AccountAccent, out var color))
            line = WrapAccountColor(line, Color.FromRgb(color.Red, color.Green, color.Blue));
        line.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(line).Properties.IsLeftButtonPressed ||
                !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) ||
                e.Source is Visual source && source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null) return;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                _selection.SelectRange(LoadedIds(), item.Identity, e.KeyModifiers.HasFlag(KeyModifiers.Control), _lastOpened);
                ShowSelection();
            }
            else Toggle(row);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        var menu = new ContextMenu();
        menu.Items.Add(Menu("Nachricht lesen", "Diese Nachricht im Lesebereich anzeigen.", () => OpenRow(row)));
        menu.Items.Add(Menu("Markierung umschalten", "Die Markierung dieser Zeile ändern.", () => Toggle(row)));
        menu.Items.Add(Menu("Alle geladenen markieren", "Die aktuelle Seite markieren.", () => SetAll(true)));
        menu.Items.Add(Menu("Markierungen aufheben", "Markierungen dieser Seite aufheben.", () => SetAll(false)));
        if (_archive is null)
        {
            AddMessageActionMenu(menu, row);
            AddComposeContextMenu(menu, row.Summary.Identity);
        }
        line.Background = Brushes.Transparent;
        SetContext(line, menu);
        line.AddHandler(PointerPressedEvent, (_, e) =>
        {
            // Der ListBox-Zeilenklick darf die Lesewahl und die Sammelmarkierung beim Rechtsklick nicht verändern.
            if (e.GetCurrentPoint(line).Properties.IsRightButtonPressed) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        line.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Right || !_rows.Contains(row)) return;
            e.Handled = true;
            if (!menu.IsOpen) menu.Open(line);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        return line;
    }

    private static Grid WrapAccountColor(Grid row, Color color) => new()
    {
        Margin = new Thickness(0, 1),
        Children = { new Border { Child = row, BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = new SolidColorBrush(color), Padding = new Thickness(3, 0, 0, 0) } }
    };

    private void OpenRow(OfflineMailHeader row)
    {
        if (_layout.ReaderPosition == "Hidden") { _layout = _layout with { ReaderPosition = "Bottom" }; ArrangeReader(); }
        _messages.SelectedItem = row;
    }

    private static MenuItem Menu(string label, string help, Action click)
    {
        var item = new MenuItem { Header = label };
        Configure(item, label, help);
        item.Click += (_, _) => click();
        return item;
    }

    private ContextMenu ReaderContext()
    {
        var menu = new ContextMenu();
        var select = Menu("Alles markieren", "Den gesamten angezeigten Nurtext auswählen.", () => _body.SelectAll());
        var copy = new MenuItem { Header = "Ausgewählten Text kopieren" };
        Configure(copy, "Ausgewählten Text kopieren", "Markierten Nurtext in die lokale Zwischenablage übernehmen.");
        copy.Click += async (_, _) =>
        {
            if (Clipboard is not { } clipboard || string.IsNullOrEmpty(_body.SelectedText)) return;
            try { await clipboard.SetTextAsync(_body.SelectedText); }
            catch (InvalidOperationException) { _activity.Text = "Die lokale Zwischenablage ist nicht verfügbar."; }
        };
        var inspect = new MenuItem { Header = "Markierte Internetadresse prüfen …" };
        Configure(inspect, "Markierte Internetadresse prüfen", "Eine markierte Adresse ausschließlich lokal untersuchen.");
        inspect.Click += async (_, _) =>
        {
            if (_body.SelectedText is not { Length: > 0 and <= 4096 } value) return;
            var links = LocalLinkWatcher.Inspect([new PreservedMessageLink(value, value)]);
            var dialog = CreateDialog("SaarOSS Mail · Lokale Linkprüfung", 540);
            var findings = links.SelectMany(link => link.Findings.Prepend(link.Domain)).Take(12);
            var summary = "Ausschließlich lokale Hinweise. Die untersuchte Adresse wurde nicht aufgerufen.";
            dialog.Content = DialogContent(Text(summary, wrap: true), Text(string.Join("\n", findings), wrap: true), Actions(Cancel(dialog)));
            await dialog.ShowDialog(this);
        };
        var formatted = AsyncItem("Formatierte Leseansicht …", "Bereinigte Absätze, Tabellen und geeignete eingebettete PNG-Bilder anzeigen.", ShowFormattedMessageAsync);
        var linksItem = AsyncItem("Erkannte Internetadressen prüfen …", "Erkannte Ziele ausschließlich lokal prüfen.", () => ShowMessageLinksAsync(this, _readerSecurity));
        var attachments = AsyncItem("Anhänge prüfen und speichern …", "Die Anhänge dieser Nachricht im Anhang-Wächter anzeigen.", () => ShowAttachmentsAsync(this, _readerSecurity));
        menu.Opening += (_, e) =>
        {
            select.IsVisible = !string.IsNullOrEmpty(_body.Text);
            formatted.IsVisible = _readerSecurity is { } reader &&
                (reader.FormattedMarkup is not null || FormattedAccount(reader) is not null);
            linksItem.IsVisible = _readerSecurity?.Links.Count > 0;
            attachments.IsVisible = _readerSecurity?.Message.HasAttachments == true;
            copy.IsVisible = copy.IsEnabled = Clipboard is not null && _body.SelectedText?.Length > 0;
            inspect.IsVisible = inspect.IsEnabled = _body.SelectedText is { Length: > 0 and <= 4096 } value &&
                (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 value.StartsWith("www.", StringComparison.OrdinalIgnoreCase));
            e.Cancel = !select.IsVisible && !formatted.IsVisible && !linksItem.IsVisible && !attachments.IsVisible;
        };
        menu.Items.Add(select);
        menu.Items.Add(copy);
        menu.Items.Add(inspect);
        menu.Items.Add(formatted);
        menu.Items.Add(linksItem);
        menu.Items.Add(attachments);
        return menu;
    }

    private async Task ShowFormattedMessageAsync()
    {
        if (_readerSecurity is not { } message) return;
        var markup = message.FormattedMarkup;
        EmbeddedMailImage[] images = [];
        if (FormattedAccount(message) is { } account && _transport is ReadOnlyMailTransport transport)
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
            var progress = ComposeDialog("SaarOSS Mail · Formatierten Inhalt laden", 530, 240);
            progress.Content = StackGrid("*,Auto",
                Text("Die HTML-Alternative und passende eingebettete Bilder werden aus dem Postfach gelesen. Externe Inhalte bleiben gesperrt.", wrap: true),
                Actions(Cancel(progress)));
            progress.Closed += (_, _) => request.Cancel();
            var showing = progress.ShowDialog(this);
            string? failure = null;
            try
            {
                var formatted = await transport.ReadFormattedAsync(account, message.Message.Identity, request.Token, CertificatePromptFor(progress));
                request.Token.ThrowIfCancellationRequested();
                markup = formatted.Document.Html;
                images = formatted.Document.Images;
                message = message with { Links = LocalLinkWatcher.Inspect(formatted.Links) };
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (Exception error) when (error is MailboxChangedException or MailboxRequestException or InvalidDataException)
            { failure = "Der formatierte Inhalt konnte nicht sicher geladen werden. Die Nurtextansicht bleibt verfügbar."; }
            finally
            {
                if (progress.IsVisible) progress.Close();
                await showing;
            }
            if (_displayedLiveIdentity != message.Message.Identity || !CanConnect || _closing) return;
            if (failure is not null)
            {
                await ComposeMessageAsync(this, "Formatierte Leseansicht", failure);
                return;
            }
        }
        if (markup is null) return;
        var root = System.Xml.Linq.XElement.Parse(markup, System.Xml.Linq.LoadOptions.PreserveWhitespace);
        using var preview = new ComposePreview(root, images, message.Body, AppearanceMode.HighContrast);
        var dialog = ComposeDialog("SaarOSS Mail · Formatierte Leseansicht", 740, 520);
        var links = Button("Link-Wächter …", "Vollständige Zieladressen lokal untersuchen.", () => ShowMessageLinksAsync(dialog, message));
        var actions = Actions(links, Cancel(dialog));
        Grid.SetRow(actions, 1);
        dialog.Content = new Grid { RowDefinitions = new("*,Auto"), Children = { preview.View, actions } };
        await dialog.ShowDialog(this);
    }

    private AccountConfig? FormattedAccount(ReaderSecurity message) =>
        message.CanRequestFormattedBody && _transport is ReadOnlyMailTransport && _archive is null && CanConnect &&
        _displayedLiveIdentity == message.Message.Identity
            ? _liveAccounts.FirstOrDefault(account => account.Id == message.Message.AccountId && !account.Paused)
            : null;

    private void MessageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift &&
            e.Source is Control focused && ReferenceEquals(NearestContextOwner(focused), _messages) &&
            _messages.SelectedItem is OfflineMailHeader row && _messages.ContainerFromItem(row) is Control container &&
            container.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.ContextMenu is not null) is { } owner)
        {
            owner.ContextMenu!.Open(owner);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.A && e.KeyModifiers.HasFlag(KeyModifiers.Control)) SetAll(true);
        else if (e.Key == Key.Escape) SetAll(false);
        else return;
        e.Handled = true;
    }

    private MessageIdentity[] LoadedIds() => _rows.Select(item => item.Summary.Identity).ToArray();

    private void Toggle(OfflineMailHeader row)
    {
        _selection.Toggle(row.Summary.Identity, LoadedIds());
        ShowSelection();
    }

    private void SetAll(bool enabled)
    {
        if (enabled) _selection.SetVisible(LoadedIds());
        else _selection.Clear();
        ShowSelection();
    }

    private void ShowSelection()
    {
        _syncSelection = true;
        try
        {
            foreach (var row in _rows) row.Summary.IsBatchSelected = _selection.Contains(row.Summary.Identity);
            _all.IsChecked = _selection.Count == 0 ? false : _selection.Count == _rows.Count ? true : null;
            _all.IsEnabled = _rows.Count > 0;
            _count.Text = $"{_selection.Count} ausgewählt · {_rows.Count} auf dieser Seite";
        }
        finally { _syncSelection = false; }
        RefreshMessageActions();
    }

    private void RefreshAvailability()
    {
        var available = _archive is not null && !_changingArchive;
        _open.IsEnabled = !_changingArchive && _mailboxMutation is null;
        _close.IsEnabled = available;
        _next.IsEnabled = available && _listRequest is null && _more;
        _first.IsEnabled = available && _listRequest is null && _pageOffset > 0;
        _favorite.IsEnabled = available && _currentFolder is not null;
        _search.IsEnabled = _filter.IsEnabled = available;
        RefreshLiveButtons();
        RefreshMessageActions();
    }
}
