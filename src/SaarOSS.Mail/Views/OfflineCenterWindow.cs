// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class OfflineCenterWindow : Window
{
    private readonly OfflineMailStore _store = OfflineDesktop.Store;
    private readonly AccountConfig[] _accounts;
    private readonly MailService _mail;
    private readonly Func<bool, Task> _setOffline;
    private readonly Func<OfflineLimits, Task> _saveLimits;
    private readonly Action<OfflineSearchResult> _showResults;
    private readonly Action<string?>? _connectionCaption;
    private OfflineLimits _limits;
    private readonly Dictionary<(string Account, string Path), OfflineFolder> _known;
    private readonly ListBox _folders = new() { SelectionMode = SelectionMode.Extended, MinHeight = 115, MaxHeight = 285 };
    private readonly TextBlock _summary = ComposeUi.Text("", 13, true);
    private readonly TextBlock _status = ComposeUi.Text("", 12);
    private readonly ProgressBar _progress = new() { Height = 10, Minimum = 0, Visibility = Visibility.Collapsed };
    private readonly Button _cancel;
    private readonly Grid _content = new();
    private readonly Button _toggle;
    private readonly List<Button> _onlineOnly = [];
    private readonly ComboBox _searchAccount = new() { ToolTip = "Suche auf ein gespeichertes Konto eingrenzen." };
    private readonly ComboBox _searchFolder = new() { ToolTip = "Suche auf einen gespeicherten Ordner eingrenzen." };
    private OfflineFolder[] _searchableFolders = [];
    private CancellationTokenSource? _work;
    private bool _initialized;

    internal OfflineCenterWindow(AccountConfig[] accounts, IEnumerable<OfflineFolder> known, OfflineLimits limits, MailService mail,
        Func<bool, Task> setOffline, Func<OfflineLimits, Task> saveLimits, Action<OfflineSearchResult> showResults,
        OfflineFolder? scope, bool cleanup, Action<string?>? connectionCaption = null)
    {
        _accounts = accounts;
        _mail = mail;
        _limits = limits.Normalize();
        _setOffline = setOffline;
        _saveLimits = saveLimits;
        _showResults = showResults;
        _connectionCaption = connectionCaption;
        _known = known.DistinctBy(item => (item.AccountId, item.Path)).ToDictionary(item => (item.AccountId, item.Path));
        if (scope is not null) _known[(scope.AccountId, scope.Path)] = scope;
        Title = "SaarOSS Offline-Zentrum";
        Width = 990;
        Height = 720;
        MinWidth = 640;
        MinHeight = 460;
        Background = ComposeUi.Brush("Canvas");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var root = new DockPanel { Margin = new(18) };
        var heading = new StackPanel();
        heading.Children.Add(ComposeUi.Text("SaarOSS Offline-Zentrum", 23, true));
        heading.Children.Add(ComposeUi.Text("Wähle die Mailordner aus, deren Kopien auf diesem Gerät verfügbar sein sollen.", 13));
        heading.Children.Add(_summary);
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var bottom = new StackPanel();
        bottom.Children.Add(_progress);
        bottom.Children.Add(_status);
        var commands = new WrapPanel();
        _toggle = Add(commands, OfflineNetwork.IsOffline ? "Online gehen" : "Offline gehen",
            "Den manuellen Offline-Modus für die Anwendung umschalten.", async _ =>
            {
                await _setOffline(!OfflineNetwork.IsOffline);
                await RefreshAsync(CancellationToken.None);
                _status.Text = OfflineNetwork.IsOffline ? "Manueller Offline-Modus ist aktiv." : "Der Online-Modus ist aktiv.";
            });
        _cancel = ComposeUi.Button("Vorgang abbrechen", "Die laufende Suche oder Synchronisierung abbrechen.", () => _work?.Cancel());
        _cancel.IsEnabled = false;
        commands.Children.Add(_cancel);
        commands.Children.Add(ComposeUi.Button("Schließen", "Das Offline-Zentrum schließen.", Close));
        bottom.Children.Add(commands);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        var tabs = new TabControl { Margin = new(0, 7, 0, 6) };
        tabs.Items.Add(Tab("Konten und Ordner", FoldersTab()));
        tabs.Items.Add(Tab("Lokale Volltextsuche", SearchTab()));
        tabs.Items.Add(Tab("Speicher und Bereinigung", LimitsTab()));
        tabs.Items.Add(Tab("Synchronisierungsdiagnose", DiagnosticsTab()));
        _content.Children.Add(tabs);
        root.Children.Add(_content);
        Content = root;
        if (cleanup) tabs.SelectedIndex = 2;
        Loaded += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            await RunAsync(async token => await RefreshAsync(token, scope));
        };
        Closing += (_, args) =>
        {
            if (_work is null) return;
            args.Cancel = true;
            _work.Cancel();
            _status.Text = "Der Vorgang wird beendet. Danach lässt sich das Fenster schließen.";
        };
    }

    private StackPanel FoldersTab()
    {
        var panel = ContentPanel();
        AutomationProperties.SetName(_folders, "Offline-Konten und Ordner");
        _folders.DisplayMemberPath = nameof(FolderRow.Label);
        _folders.ToolTip = "Wähle einen oder mehrere Ordner. Strg und Umschalt erweitern die Auswahl.";
        ScrollViewer.SetHorizontalScrollBarVisibility(_folders, ScrollBarVisibility.Disabled);
        panel.Children.Add(_folders);
        var commands = new WrapPanel();
        panel.Children.Add(commands);
        _onlineOnly.Add(Add(commands, "Ordnerliste abrufen", "Die Ordner aktiver E-Mail-Konten ausdrücklich vom Server abfragen.", async token =>
        {
            OfflineNetwork.RequireOnline();
            foreach (var account in _accounts.Where(item => !item.Paused))
            {
                foreach (var box in (await _mail.ListMailboxesAsync(account, token)).Where(box => box.Selectable))
                    _known[(account.Id, box.Path)] = new(account.Id, box.Path, box.Role);
            }
            await RefreshAsync(token);
        }));
        Add(commands, "Auswahl offline verfügbar machen", "Offline-Speicherung für die ausgewählten Ordner aktivieren. Der Abruf erfolgt erst nach separater Aktion.",
            async token => await ChangeSelectionAsync(true, null, token));
        Add(commands, "Alle aktiven Konten · Posteingänge", "Die Posteingänge aktiver Konten zur Offline-Synchronisierung hinzufügen.", async token =>
        {
            var targets = _accounts.Where(account => !account.Paused).Select(account =>
                _known.Values.FirstOrDefault(folder => folder.AccountId == account.Id && folder.Role == MailboxRole.Inbox) ??
                new OfflineFolder(account.Id, "INBOX", MailboxRole.Inbox)).ToArray();
            await Task.Run(() =>
            {
                foreach (var item in targets) { token.ThrowIfCancellationRequested(); _store.SetFolder(item with { Enabled = true }); }
            }, token);
            await RefreshAsync(token);
        });
        Add(commands, "Offline-Speicherung beenden", "Weitere Synchronisierung der Auswahl sperren. Gespeicherte Kopien bleiben bis zur Bereinigung erhalten.",
            async token => await ChangeSelectionAsync(false, null, token));
        Add(commands, "Anhänge mit speichern", "Künftig Anhänge der ausgewählten Offline-Ordner innerhalb der Limits speichern.",
            async token => await ChangeSelectionAsync(true, true, token));
        Add(commands, "Anhangsabruf aus", "Weitere automatische Anhangsabrufe für die ausgewählten Offline-Ordner ausschalten.",
            async token => await ChangeSelectionAsync(null, false, token));
        _onlineOnly.Add(Add(commands, "Jetzt synchronisieren", "Ausgewählte aktivierte Ordner abgleichen. Ohne Auswahl werden alle aktivierten Ordner aktiver Konten berücksichtigt.",
            SyncAsync, primary: true));
        foreach (var button in _onlineOnly) ToolTipService.SetShowOnDisabled(button, true);
        panel.Children.Add(ComposeUi.Text("Spam und Papierkorb werden nur nach ausdrücklicher Ordnerauswahl einbezogen. Die Servergröße ist bis zum Abgleich unbekannt.", 12));
        return panel;
    }

    private async Task ChangeSelectionAsync(bool? enabled, bool? attachments, CancellationToken token)
    {
        var rows = _folders.SelectedItems.Cast<FolderRow>().Select(item => item.Folder).ToArray();
        if (rows.Length == 0) { _status.Text = "Wähle mindestens einen Ordner aus."; return; }
        await Task.Run(() =>
        {
            foreach (var item in rows)
            {
                token.ThrowIfCancellationRequested();
                _store.SetFolder(item with { Enabled = enabled ?? item.Enabled, SaveAttachments = attachments ?? item.SaveAttachments });
            }
        }, token);
        await RefreshAsync(token, rows[0]);
    }

    private async Task SyncAsync(CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        var keys = _folders.SelectedItems.Cast<FolderRow>().Select(item => (item.Folder.AccountId, item.Folder.Path)).ToHashSet();
        var targets = (await Task.Run(_store.Folders, token)).Where(item => item.Enabled &&
            (keys.Count == 0 || keys.Contains((item.AccountId, item.Path)))).Select(item => (item, account: _accounts.FirstOrDefault(a => a.Id == item.AccountId && !a.Paused)))
            .Where(item => item.account is not null).ToArray();
        if (targets.Length == 0) { _status.Text = "Es ist kein aktiver Offline-Ordner für den Abgleich ausgewählt."; return; }
        _connectionCaption?.Invoke("Offline-Synchronisierung läuft");
        var ended = false;
        try
        {
            var progress = new Progress<OfflineSyncProgress>(value =>
            {
                _progress.Visibility = Visibility.Visible;
                _progress.Maximum = Math.Max(1, value.Total);
                _progress.Value = value.Completed;
                _status.Text = $"{value.Folder} · {value.Completed:N0} von {value.Total:N0} Nachrichten abgeglichen";
            });
            int complete = 0, incomplete = 0;
            string? failure = null;
            foreach (var (target, account) in targets)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var result = await Task.Run(() => OfflineDesktop.Synchronizer.RunAsync(target, _limits,
                        cancel => _mail.OpenOfflineSourceAsync(account!, target.Path, cancel), progress, token), token);
                    if (result.Status == OfflineSyncState.Complete) complete++; else incomplete++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    incomplete++;
                    failure = Explain(ex);
                    _status.Text = "Der Abgleich ist unvollständig. Bereits geschützte lokale Kopien bleiben erhalten. " + failure;
                }
            }
            await RefreshAsync(token);
            _status.Text = $"{complete:N0} Ordner vollständig · {incomplete:N0} Ordner teilweise oder nicht synchronisiert." +
                (failure is null ? "" : " Letzter Fehler: " + failure);
            _connectionCaption?.Invoke(incomplete != 0 ? "Synchronisierung teilweise abgeschlossen" : null);
            ended = true;
        }
        finally
        {
            if (!ended) _connectionCaption?.Invoke("Synchronisierung unterbrochen");
        }
    }

    private StackPanel SearchTab()
    {
        var panel = ContentPanel();
        panel.Children.Add(ComposeUi.Text("Die Suche berücksichtigt gespeicherte Übersichten und verfügbaren Nurtext. Verschlüsselte OpenPGP-Inhalte bleiben außerhalb des Suchumfangs.", 13));
        var text = new TextBox { MaxLength = 256, ToolTip = "Absender, Empfänger, Betreff und verfügbaren Nurtext lokal durchsuchen." };
        panel.Children.Add(ComposeUi.Field("Suchbegriffe", text));
        var from = new DatePicker { ToolTip = "Erstes Empfangsdatum im Suchzeitraum." };
        var to = new DatePicker { ToolTip = "Letztes Empfangsdatum im Suchzeitraum." };
        panel.Children.Add(ComposeUi.Field("Ab Datum", from));
        panel.Children.Add(ComposeUi.Field("Bis Datum", to));
        _searchAccount.DisplayMemberPath = _searchFolder.DisplayMemberPath = nameof(SearchOption.Label);
        _searchAccount.SelectionChanged += (_, _) => FillSearchFolders();
        panel.Children.Add(ComposeUi.Field("Konto", _searchAccount));
        panel.Children.Add(ComposeUi.Field("Ordner", _searchFolder));
        var read = MakeCombo("Alle", "Ungelesen", "Gelesen");
        var flag = MakeCombo("Alle", "Nur gekennzeichnet", "Nicht gekennzeichnet");
        var attach = MakeCombo("Alle", "Mit Anhang", "Ohne Anhang");
        panel.Children.Add(ComposeUi.Field("Lesestatus", read));
        panel.Children.Add(ComposeUi.Field("Kennzeichnung", flag));
        panel.Children.Add(ComposeUi.Field("Anhang", attach));
        Add(panel, "Lokal suchen", "Verfügbare lokale Inhalte im ausgewählten Suchbereich prüfen.",
            async token =>
            {
                var accountId = (_searchAccount.SelectedItem as SearchOption)?.Id;
                var path = (_searchFolder.SelectedItem as SearchOption)?.Id;
                var criteria = new OfflineSearch(text.Text, accountId, path,
                    from.SelectedDate is { } first ? new DateTimeOffset(first) : null,
                    to.SelectedDate is { } last ? new DateTimeOffset(last.AddDays(1).AddTicks(-1)) : null,
                    read.SelectedIndex == 0 ? null : read.SelectedIndex == 2, flag.SelectedIndex == 0 ? null : flag.SelectedIndex == 1,
                    attach.SelectedIndex == 0 ? null : attach.SelectedIndex == 1);
                if (criteria.From.HasValue && criteria.To.HasValue && criteria.From > criteria.To)
                    throw new InvalidDataException("Beginndatum und Enddatum bilden keinen gültigen Zeitraum.");
                var result = await Task.Run(() => _store.Search(criteria, token), token);
                _showResults(result);
                await Dispatcher.InvokeAsync(CloseAfterWork);
            }, primary: true);
        return panel;
    }

    private void FillSearchFolders()
    {
        var account = (_searchAccount.SelectedItem as SearchOption)?.Id;
        _searchFolder.ItemsSource = new[] { new SearchOption(null, "Alle Ordner") }.Concat(_searchableFolders
            .Where(item => item.AccountId == account).Select(item => new SearchOption(item.Path, new FolderNavigationItem(item.Path, item.Role).Name))).ToArray();
        _searchFolder.SelectedIndex = 0;
        _searchFolder.IsEnabled = account is not null;
    }

    private bool _closeAfterWork;
    private void CloseAfterWork() => _closeAfterWork = true;

    private StackPanel LimitsTab()
    {
        var panel = ContentPanel();
        panel.Children.Add(ComposeUi.Text("Das Entfernen lokaler Kopien verändert keine Nachrichten auf dem Mailserver.", 13));
        var total = LimitField(panel, "Gesamtlimit GiB", _limits.MaximumBytes / OfflineLimits.GiB);
        var account = LimitField(panel, "Je Konto in MiB", _limits.MaximumAccountBytes / (1024 * 1024));
        var attachments = LimitField(panel, "Anhänge in MiB", _limits.MaximumAttachmentBytes / (1024 * 1024));
        var one = LimitField(panel, "Je Anhang in MiB", _limits.MaximumOneAttachmentBytes / (1024 * 1024));
        var message = LimitField(panel, "Je Nachricht in MiB", _limits.MaximumMessageBytes / (1024 * 1024));
        var days = LimitField(panel, "Aufbewahrung in Tagen", _limits.RetentionDays);
        var sizes = MakeCombo("Benutzerdefiniert", "1", "5", "10", "20", "50", "100");
        sizes.ToolTip = "Einen Gesamtwert in GiB für das Gesamtlimit übernehmen.";
        sizes.SelectionChanged += (_, _) => { if (sizes.SelectedIndex > 0) total.Text = (string)sizes.SelectedItem; };
        panel.Children.Add(ComposeUi.Field("Vorgaben in GiB", sizes));
        panel.Children.Add(ComposeUi.Text("Aufbewahrung wird als Frist für die manuelle Sichtung gespeichert. Lokale Kopien werden nicht automatisch gelöscht.", 12));
        Add(panel, "Speichergrenzen speichern", "Datenträger- und Größenlimits für künftige Synchronisierungen übernehmen.", async _ =>
        {
            _limits = new OfflineLimits
            {
                MaximumBytes = Parse(total, 1, 500) * OfflineLimits.GiB,
                MaximumAccountBytes = Parse(account, 1, 512000) * 1024 * 1024,
                MaximumAttachmentBytes = Parse(attachments, 0, 102400) * 1024 * 1024,
                MaximumOneAttachmentBytes = (int)Parse(one, 0, 20) * 1024 * 1024,
                MaximumMessageBytes = (int)Parse(message, 1, 48) * 1024 * 1024,
                RetentionDays = (int)Parse(days, 0, 3650)
            };
            await _saveLimits(_limits);
            _status.Text = "Speichergrenzen übernommen.";
        });
        var cleanup = new WrapPanel();
        Add(cleanup, "Lokale Nachrichtenkopien entfernen …", "Vor dem Bereinigen betroffene Nachrichten und Umfang anzeigen.", async token => await CleanAsync(false, token));
        Add(cleanup, "Lokale Anhangskopien entfernen …", "Nur lokal gespeicherte Anhangsdateien entfernen.", async token => await CleanAsync(true, token));
        Add(cleanup, "Konto lokal bereinigen …", "Alle lokalen Ordner des ausgewählten Kontos zur Bestätigung vorlegen.", async token => await CleanAsync(false, token, wholeAccount: true));
        Add(cleanup, "Speicherplatz freigeben", "Freigewordene SQLite-Seiten nach einer Bereinigung zusammenfassen.", async token =>
        {
            if (!_store.Exists) { _status.Text = "Es ist noch kein Nachrichtenspeicher angelegt."; return; }
            await Task.Run(_store.Compact, token);
            await RefreshAsync(token);
        });
        Add(cleanup, "Offline-Speicher sichern …", "Eine gesonderte passwortgeschützte Sicherung bis 96 MiB Datenbankgröße anlegen.", SaveArchiveAsync);
        Add(cleanup, "Offline-Speicher wiederherstellen …", "Eine vorhandene Sicherung prüfen und ausschließlich in eine leere Ablage übernehmen.", RestoreArchiveAsync);
        panel.Children.Add(cleanup);
        return panel;
    }

    private const string ArchiveFilter = "SaarOSS Offline-Sicherung (*.saaroffline)|*.saaroffline";

    private async Task SaveArchiveAsync(CancellationToken token)
    {
        if (!_store.Exists) { _status.Text = "Es ist noch kein Offline-Speicher eingerichtet."; return; }
        var file = new SaveFileDialog { Filter = ArchiveFilter, FileName = "SaarOSS-Offline.saaroffline", OverwritePrompt = false };
        if (file.ShowDialog(this) != true) return;
        var statistics = await Task.Run(() => _store.Statistics(), token);
        var password = OpenPgpCenterWindow.AskSecret(this, "Offline-Sicherung",
            $"Lokale Dateien · {OfflineDesktop.FormatBytes(statistics.DiskBytes)}. Verwende ein eigenes Sicherungskennwort mit mindestens 16 Zeichen.");
        if (password is null) return;
        try
        {
            var hash = await Task.Run(() => _store.SaveBackup(file.FileName, password, token), token);
            _status.Text = "Verschlüsselte Offline-Sicherung geprüft und gespeichert · SHA-256 " + hash;
        }
        finally { Array.Clear(password); }
    }

    private async Task RestoreArchiveAsync(CancellationToken token)
    {
        var file = new OpenFileDialog { Filter = ArchiveFilter, CheckFileExists = true };
        if (file.ShowDialog(this) != true) return;
        var password = OpenPgpCenterWindow.AskSecret(this, "Offline-Sicherung wiederherstellen", "Gib das Kennwort der getrennten Offline-Sicherung ein.");
        if (password is null) return;
        try
        {
            var parent = Path.GetDirectoryName(Path.GetDirectoryName(_store.DatabasePath))!;
            var preview = await Task.Run(() => OfflineMailStore.InspectBackup(file.FileName, password, parent, token), token);
            var conflict = Directory.Exists(Path.GetDirectoryName(_store.DatabasePath));
            if (conflict)
            {
                _status.Text = $"Konflikt · Der bestehende Offline-Speicher bleibt erhalten. Die Sicherung enthält {preview.Messages:N0} Nachrichten und {preview.Attachments:N0} Anhänge.";
                return;
            }
            if (MessageBox.Show(this, $"{preview.Messages:N0} Nachrichten · {preview.Attachments:N0} Anhänge · {OfflineDesktop.FormatBytes(preview.DatabaseBytes)}. In den leeren Offline-Speicher übernehmen?",
                "Wiederherstellung bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await Task.Run(() => _store.RestoreBackup(file.FileName, password, preview, token), token);
            await RefreshAsync(token);
            _status.Text = "Geschützter Offline-Speicher wiederhergestellt.";
        }
        finally { Array.Clear(password); }
    }

    private async Task CleanAsync(bool attachments, CancellationToken token, bool wholeAccount = false)
    {
        var selection = _folders.SelectedItems.Cast<FolderRow>().ToArray();
        if (wholeAccount && (selection.Length == 0 || selection.Select(item => item.Folder.AccountId).Distinct().Count() != 1))
        { _status.Text = "Wähle auf der ersten Registerkarte Ordner eines einzelnen Kontos aus."; return; }
        if (!wholeAccount && selection.Length > 1) { _status.Text = "Wähle einen Ordner aus oder hebe die Auswahl für den gesamten Speicher auf."; return; }
        var folder = selection.FirstOrDefault()?.Folder;
        var preview = await Task.Run(() => _store.ReviewCleanup(folder?.AccountId, wholeAccount ? null : folder?.Path, attachments), token);
        if (preview.Messages + preview.Attachments == 0) { _status.Text = "In diesem Bereich sind keine entsprechenden lokalen Kopien vorhanden."; return; }
        var scope = folder is null ? "Gesamter Offline-Speicher" : wholeAccount ?
            "Alle lokalen Ordner von " + (_accounts.FirstOrDefault(item => item.Id == folder.AccountId)?.DisplayName ?? "entferntem Konto") : FolderLabel(folder);
        var confirmation = new CheckBox { Content = "Ich habe mögliche letzte lokale Kopien geprüft.",
            ToolTip = "Erst nach Prüfung bestätigen. Eine fehlende Servernachricht kann aus dem lokalen Speicher allein nicht zurückgewonnen werden." };
        var confirmed = OpenPgpCenterWindow.Prompt(this, "Lokale Kopien entfernen",
            $"{scope}\n{preview.Messages:N0} Nachrichten · {preview.Attachments:N0} Anhänge · etwa {OfflineDesktop.FormatBytes(preview.Bytes)} belegte Nutzdaten.\nEine lokale Kopie kann die letzte verfügbare Fassung sein. Servernachrichten bleiben erhalten.",
            "Lokale Kopien entfernen", ("Zusätzliche Bestätigung", confirmation));
        if (!confirmed || confirmation.IsChecked != true) return;
        await Task.Run(() => _store.Clear(preview, token), token);
        await RefreshAsync(token);
        _status.Text = "Bestätigte lokale Kopien entfernt.";
    }

    private StackPanel DiagnosticsTab()
    {
        var panel = ContentPanel();
        panel.Children.Add(ComposeUi.Text("Ein unterbrochener Abgleich bleibt als laufender Versuch mit Zeitstempel erkennbar. Ein fehlgeschlagener Abruf löscht keine Kopien.", 13));
        var details = ComposeUi.Text("", 12);
        panel.Children.Add(details);
        Add(panel, "Speicherstruktur prüfen", "SQLite-Struktur und geschützte Ordnerdaten lokal prüfen.", async token =>
        {
            var stats = await Task.Run(() => _store.Statistics(verifyStructure: true), token);
            var rows = await Task.Run(_store.Folders, token);
            details.Text = (_store.Exists ? "SQLite-Strukturprüfung ausgeführt." : "Der Nachrichtenspeicher ist noch nicht angelegt.") +
                $"\nGeschützte Nutzdaten · {OfflineDesktop.FormatBytes(stats.ProtectedBytes)}\n" +
                string.Join("\n", rows.Select(folder => $"{FolderLabel(folder)} · {StatusLabel(folder.Status)} · letzter bestätigter Abgleich {folder.LastComplete?.ToLocalTime().ToString("g") ?? "Keiner"}"));
        });
        return panel;
    }

    private async Task RefreshAsync(CancellationToken token, OfflineFolder? focus = null)
    {
        var (stats, folders) = await Task.Run(() => (_store.Statistics(), _store.Folders()), token);
        var stored = folders.ToDictionary(item => (item.AccountId, item.Path));
        var rows = _known.Values.Where(item => !stored.ContainsKey((item.AccountId, item.Path))).Select(item => item with { Enabled = false })
            .Concat(folders).OrderBy(FolderLabel).Select(item => new FolderRow(item,
                $"{FolderLabel(item)} · {(item.Enabled ? "Offline aktiviert" : "Aus")} · {StatusLabel(item.Status)}" +
                (item.SaveAttachments ? " · Anhänge" : "") + (item.ServerCount is { } count ? $" · {count:N0} auf dem Server festgestellt" : ""))).ToArray();
        _folders.ItemsSource = rows;
        if (focus is not null)
            _folders.SelectedItem = rows.FirstOrDefault(row => row.Folder.AccountId == focus.AccountId && row.Folder.Path == focus.Path);
        _searchableFolders = folders;
        _searchAccount.ItemsSource = new[] { new SearchOption(null, "Alle Konten") }.Concat(folders.Select(item => item.AccountId).Distinct()
            .Select(id => new SearchOption(id, _accounts.FirstOrDefault(item => item.Id == id)?.DisplayName ?? "Entferntes Konto"))).ToArray();
        _searchAccount.SelectedIndex = 0;
        _summary.Text = $"{(OfflineNetwork.IsOffline ? "Manuell offline" : "Online-Modus")} · " +
            $"{stats.Messages:N0} {(stats.Messages == 1 ? "Nachricht" : "Nachrichten")} · " +
            $"{stats.Attachments:N0} {(stats.Attachments == 1 ? "Anhang" : "Anhänge")} · {OfflineDesktop.FormatBytes(stats.DiskBytes)}";
        _summary.ToolTip = $"Datenbank, Schlüsseldatei und Datenbank-Journale · {_store.DatabasePath}";
    }

    private string FolderLabel(OfflineFolder item) =>
        $"{_accounts.FirstOrDefault(account => account.Id == item.AccountId)?.DisplayName ?? "Entferntes Konto"} / {new FolderNavigationItem(item.Path, item.Role).Name}";

    private static string StatusLabel(OfflineSyncState status) => status switch
    {
        OfflineSyncState.Complete => "Abgleich vollständig",
        OfflineSyncState.Partial => "Teilweise abgeglichen",
        OfflineSyncState.Failed => "Abgleich fehlgeschlagen",
        OfflineSyncState.Running => "Letzter Versuch noch nicht abgeschlossen",
        _ => "Noch nicht synchronisiert"
    };

    private Button Add(Panel panel, string label, string tip, Func<CancellationToken, Task> action, bool primary = false)
    {
        var button = ComposeUi.Button(label, tip, primary: primary);
        button.Click += async (_, _) => await RunAsync(action);
        panel.Children.Add(button);
        return button;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_work is not null) return;
        using var request = new CancellationTokenSource();
        _work = request;
        _content.IsEnabled = false;
        _toggle.IsEnabled = false;
        _cancel.IsEnabled = true;
        try { await action(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        { _status.Text = "Vorgang abgebrochen. Bereits gespeicherte Kopien bleiben erhalten."; }
        catch (Exception ex) { _status.Text = Explain(ex); }
        finally
        {
            _work = null;
            _cancel.IsEnabled = false;
            _toggle.IsEnabled = _content.IsEnabled = true;
            _toggle.Content = OfflineNetwork.IsOffline ? "Online gehen" : "Offline gehen";
            foreach (var button in _onlineOnly)
            {
                const string offlineHint = " Nur im Online-Modus verfügbar.";
                var text = ((string)button.ToolTip).Replace(offlineHint, "", StringComparison.Ordinal);
                button.IsEnabled = !OfflineNetwork.IsOffline;
                button.ToolTip = button.IsEnabled ? text : text + offlineHint;
            }
            _progress.Visibility = Visibility.Collapsed;
            if (_closeAfterWork) Close();
        }
    }

    private static string Explain(Exception error) => error is InvalidDataException or IOException or InvalidOperationException
        ? UserMessageFormatter.ToGerman(error)
        : "Der Offline-Vorgang konnte nicht abgeschlossen werden. Prüfe Verbindung, Speicherzugriff und geschützte Schlüsseldatei.";

    private static StackPanel ContentPanel() => new() { Margin = new(10) };
    private static TabItem Tab(string title, Panel panel) => new() { Header = title, Content = new ScrollViewer
    { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
    private static ComboBox MakeCombo(params string[] labels) => new()
    { ItemsSource = labels, SelectedIndex = 0, ToolTip = "Eine Option für den lokalen Filter auswählen." };
    private static TextBox LimitField(Panel owner, string label, long initial)
    {
        var field = new TextBox { Text = initial.ToString(CultureInfo.CurrentCulture), MaxLength = 6, ToolTip = label };
        owner.Children.Add(ComposeUi.Field(label, field));
        return field;
    }
    private static long Parse(TextBox field, long min, long max) =>
        long.TryParse(field.Text, out var value) && value >= min && value <= max ? value :
            throw new InvalidDataException($"Für „{field.ToolTip}“ sind nur ganze Zahlen von {min:N0} bis {max:N0} zulässig.");
    private sealed record FolderRow(OfflineFolder Folder, string Label);
    private sealed record SearchOption(string? Id, string Label);
}
