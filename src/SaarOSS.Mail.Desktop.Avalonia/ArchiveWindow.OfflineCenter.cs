// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private OfflineMailStore? _offlineStore;
    private OfflineMailStore OfflineStore => _offlineStore ??= new(Path.Combine(_profile.Data, "offline"), ComposeProtection.ForOffline(_profile));
    private OfflineLimits CurrentOfflineLimits => (_mailPreferences.OfflineStorage ?? new()).Normalize();
    private static readonly FilePickerFileType OfflineBackups = new("Verschlüsselte Offline-Sicherung") { Patterns = ["*.saaroffline"] };
    private sealed record LocalMailboxView(OfflineMailStore Store) : IOfflineArchiveView
    {
        public void Dispose() { }
    }

    private sealed record OfflineTarget(OfflineFolder Folder, string Label)
    {
        public override string ToString() => Label;
    }

    private async Task ShowOfflineCenterAsync()
    {
        var dialog = ComposeDialog("SaarOSS Mail · Offline-Zentrum", 900, 690);
        var list = new ListBox();
        Configure(list, "Ordner für Offline-Speicherung", "Konto und tatsächlichen Serverordner auswählen.");
        var sync = new OfflineSynchronizer(OfflineStore);
        var statistics = Text("Speicher wird geprüft …", 13, "Muted", wrap: true);
        var note = Text("", 12, "Info", wrap: true);
        var all = new List<Button>();
        var busy = false;
        Action refreshActions = () => { };
        CancellationTokenSource? active = null;
        Button Command(string name, string help, Func<Task> work)
        {
            var button = Button(name, help, async () =>
            {
                if (busy) return;
                busy = true;
                foreach (var item in all) item.IsEnabled = false;
                try { await work(); if (dialog.IsVisible) await RefreshAsync(); }
                catch (OperationCanceledException) { note.Text = "Vorgang abgebrochen. Bereits bestätigte lokale Kopien bleiben erhalten."; }
                catch (Exception error) when (ComposeProblem(error) || error is MailboxRequestException or Microsoft.Data.Sqlite.SqliteException)
                { note.Text = UserMessageFormatter.ToGerman(error); }
                finally { busy = false; foreach (var item in all) item.IsEnabled = true; refreshActions(); }
            });
            all.Add(button);
            return button;
        }

        OfflineFolder? Selected() => (list.SelectedItem as OfflineTarget)?.Folder;
        var settings = Command("Speichergrenzen …", "Aufbewahrungsdauer und Grenzen für Profil, Konto, Nachricht und Anhänge einstellen.", async () =>
        {
            var limits = CurrentOfflineLimits;
            var overall = Limit(1, 500, limits.MaximumBytes / OfflineLimits.GiB);
            var account = Limit(1, 500, Math.Max(1, limits.MaximumAccountBytes / OfflineLimits.GiB));
            var totalAttachments = Limit(0, 100, limits.MaximumAttachmentBytes / OfflineLimits.GiB);
            var attachment = Limit(0, 20, limits.MaximumOneAttachmentBytes / (1024 * 1024));
            var message = Limit(1, 48, Math.Max(1, limits.MaximumMessageBytes / (1024 * 1024)));
            var retention = Limit(0, 3650, limits.RetentionDays);
            if (!await Alpha6PromptAsync(dialog, "Offline-Speichergrenzen", "Angaben gelten für kommende Synchronisierungen. Null Tage bedeutet unbegrenzte Aufbewahrung.",
                "Einstellungen speichern", [OfflineLimit("Profil in GiB", overall), OfflineLimit("Je Konto in GiB", account),
                    OfflineLimit("Alle Anhänge in GiB", totalAttachments), OfflineLimit("Je Anhang in MiB", attachment),
                    OfflineLimit("Je Nachricht in MiB", message), OfflineLimit("Aufbewahrung in Tagen", retention)])) return;
            _mailPreferences = _mailPreferences with { OfflineStorage = new OfflineLimits
            {
                MaximumBytes = (long)(overall.Value ?? 5) * OfflineLimits.GiB,
                MaximumAccountBytes = (long)(account.Value ?? 2) * OfflineLimits.GiB,
                MaximumAttachmentBytes = (long)(totalAttachments.Value ?? 1) * OfflineLimits.GiB,
                MaximumOneAttachmentBytes = (int)(attachment.Value ?? 10) * 1024 * 1024,
                MaximumMessageBytes = (int)(message.Value ?? 8) * 1024 * 1024,
                RetentionDays = (int)(retention.Value ?? 90)
            }.Normalize() };
            TrySaveMailPreferences();
        });
        var choose = Command("Ordner einstellen …", "Diesen Serverordner für lokale Kopien und optionalen Anhangsspeicher einstellen.", async () =>
        {
            if (Selected() is not { } target) return;
            var enabled = new CheckBox { Content = "Offline-Kopien für diesen Ordner speichern", IsChecked = target.Enabled };
            var attachments = new CheckBox { Content = "Anhänge dieses Ordners bei Synchronisierung speichern", IsChecked = target.SaveAttachments };
            if (await Alpha6PromptAsync(dialog, "Offline-Ordner einrichten", target.Path + " · Änderungen betreffen ausschließlich die lokale Speicherung.",
                "Ordneroptionen übernehmen", [enabled, attachments]))
                await Task.Run(() => OfflineStore.SetFolder(target with { Enabled = enabled.IsChecked == true, SaveAttachments = attachments.IsChecked == true }));
        });
        var synchronize = Command("Ausgewählten Ordner synchronisieren …", "Den aktivierten Ordner über IMAP lesend abgleichen.", async () =>
        {
            if (Selected() is not { Enabled: true } target)
            { note.Text = "Aktiviere zuerst die Offline-Speicherung für diesen Ordner."; return; }
            if (!CanConnect || _transport is not ReadOnlyMailTransport transport ||
                _liveAccounts.FirstOrDefault(item => item.Id == target.AccountId && !item.Paused) is not { } account)
            { note.Text = "Synchronisierung ist nur im ausdrücklich gewählten Online-Modus für ein verfügbares Konto möglich."; return; }
            if (!NetworkInterface.GetIsNetworkAvailable())
            { note.Text = "Windows oder Linux meldet aktuell keine verfügbare Netzwerkverbindung."; return; }
            if (!await ComposeConfirmAsync(dialog, "Offline-Synchronisierung", $"{account.Email} · {target.Path}\nDer Abgleich ist lesend. Servernachrichten werden nicht verändert.",
                "Nur lesend synchronisieren")) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
            request.CancelAfter(TimeSpan.FromMinutes(45));
            active = request;
            refreshActions();
            var token = request.Token;
            var progress = new Progress<OfflineSyncProgress>(value =>
            {
                if (active == request) note.Text = $"{account.DisplayName} · {value.Folder} · {value.Completed:N0}/{value.Total:N0}";
            });
            var limits = CurrentOfflineLimits;
            try
            {
                var result = await Task.Run(() => sync.RunAsync(target, limits,
                    ct => transport.OpenOfflineSourceAsync(account, target.Path, ct, CertificatePromptFor(dialog, account.Email)), progress, token), token);
                note.Text = $"{OfflineState(result.Status)} · {result.Processed:N0} von {result.Total:N0} Nachrichten bearbeitet.";
            }
            finally { active = null; refreshActions(); }
        });
        var cancel = Button("Synchronisierung abbrechen", "Den laufenden lesenden Abgleich abbrechen.", () => Run(() => active?.Cancel()));
        var local = Button("Lokale Nachrichten anzeigen", "Die vorhandenen verschlüsselten Kopien öffnen und lokal durchsuchen.", () =>
            Run(() => { if (!busy) dialog.Close(true); }));
        var clear = Command("Lokale Kopien bereinigen …", "Anzahl und Umfang der lokalen Bereinigung vorab prüfen.", async () =>
        {
            var target = Selected();
            var attachments = new CheckBox { Content = "Nur gespeicherte Anhänge entfernen", IsChecked = true };
            if (!await Alpha6PromptAsync(dialog, "Lokale Bereinigung", target?.Path ?? "Gesamter Offline-Nachrichtenspeicher",
                "Vorschau öffnen", [attachments])) return;
            var attachmentOnly = attachments.IsChecked == true;
            var plan = await Task.Run(() => OfflineStore.ReviewCleanup(target?.AccountId, target?.Path, attachmentOnly));
            if (plan.Messages + plan.Attachments == 0) { note.Text = "Keine lokalen Kopien für diese Auswahl."; return; }
            if (await ComposeConfirmAsync(dialog, "Lokale Kopien entfernen",
                $"{plan.Messages:N0} Nachrichten und {plan.Attachments:N0} Anhänge in der Vorschau. Die Bereinigung sendet keine Serverbefehle.", "Lokale Kopien entfernen"))
                await Task.Run(() => OfflineStore.Clear(plan));
        });
        var retentionCleanup = Command("Aufbewahrungsdauer anwenden …", "Nur lokale Kopien vor dem eingestellten Stichtag prüfen und bestätigt bereinigen.", async () =>
        {
            if (CurrentOfflineLimits.RetentionDays == 0) { note.Text = "Die Aufbewahrungsdauer ist unbegrenzt."; return; }
            var selected = Selected();
            var cutoff = DateTimeOffset.UtcNow.AddDays(-CurrentOfflineLimits.RetentionDays);
            var review = await Task.Run(() => OfflineStore.ReviewRetention(selected?.AccountId, selected?.Path, cutoff));
            if (review.Messages == 0) { note.Text = "Für diese Auswahl liegen keine älteren lokalen Kopien vor."; return; }
            if (await ComposeConfirmAsync(dialog, "Ältere lokale Kopien entfernen",
                $"{review.Messages:N0} Nachrichten und {review.Attachments:N0} Anhänge wurden vor {cutoff.ToLocalTime():g} lokal gespeichert. Mailserver bleiben unverändert.",
                "Ältere lokale Kopien entfernen"))
                await Task.Run(() => OfflineStore.ClearRetention(review));
        });
        var backup = Command("Offline-Nachrichten sichern …", "Eine getrennte verschlüsselte Nachrichtensicherung erstellen.", async () =>
        {
            if (await SaveContactPathAsync(dialog, "Offline-Sicherung speichern", "SaarOSS-Offline", "saaroffline", OfflineBackups) is not { } path) return;
            var secret = await PgpSecretAsync(dialog, "Kennwort der Offline-Sicherung", true);
            if (secret is null) return;
            try { note.Text = "Geprüfte Offline-Sicherung · SHA-256 " +
                await Task.Run(() => OfflineStore.SaveBackup(ContactTransferFiles.CheckedLocalPath(path), secret)); }
            finally { Array.Clear(secret); }
        });
        var restore = Command("Offline-Sicherung wiederherstellen …", "Eine Sicherung prüfen und nur in einen noch nicht vorhandenen lokalen Nachrichtenspeicher übernehmen.", async () =>
        {
            if (OfflineStore.Exists) { note.Text = "Ein lokaler Speicher ist bereits vorhanden. Öffne die Sicherung über „Offline-Sicherung öffnen“ als getrennte Sitzung."; return; }
            if (await PickContactPathAsync(dialog, "Offline-Sicherung auswählen", OfflineBackups) is not { } path) return;
            path = ContactTransferFiles.CheckedLocalPath(path);
            var secret = await PgpSecretAsync(dialog, "Kennwort der Offline-Sicherung", false);
            if (secret is null) return;
            try
            {
                var preview = await Task.Run(() => OfflineMailStore.InspectBackup(path, secret, _profile.Runtime));
                if (await ComposeConfirmAsync(dialog, "Offline-Sicherung wiederherstellen",
                    $"{preview.Messages:N0} Nachrichten · {preview.Attachments:N0} Anhänge\nSHA-256 {preview.Sha256}", "In leeren Nachrichtenbestand übernehmen"))
                    await Task.Run(() => OfflineStore.RestoreBackup(path, secret, preview));
            }
            finally { Array.Clear(secret); }
        });

        async Task RefreshAsync()
        {
            var identity = Selected();
            var items = await Task.Run(() => (Folders: OfflineStore.Folders(), Stats: OfflineStore.Statistics()));
            var found = items.Folders.ToDictionary(item => new OfflineFolderScope(item.AccountId, item.Path));
            foreach (var (accountId, folders) in _liveFolders)
                foreach (var folder in folders.Where(item => item.Selectable && item.Role != MailboxRole.Protected))
                    found.TryAdd(new(accountId, folder.Path), new(accountId, folder.Path, folder.Role, Enabled: false));
            var options = found.Values.OrderBy(item => item.AccountId).ThenBy(item => item.Role != MailboxRole.Inbox)
                .ThenBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase)
                .Select(item => new OfflineTarget(item, (_liveAccounts.FirstOrDefault(account => account.Id == item.AccountId)?.DisplayName ?? "Lokales Konto") +
                    $" · {item.Path} · {(item.Enabled ? OfflineState(item.Status) : "Offline-Speicherung aus")}")).ToArray();
            list.ItemsSource = options;
            list.SelectedIndex = options.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(options,
                item => item.Folder.AccountId == identity?.AccountId && item.Folder.Path == identity?.Path));
            statistics.Text = $"{items.Stats.Messages:N0} Nachrichten · {items.Stats.Attachments:N0} Anhänge · {items.Stats.DiskBytes:N0} Byte auf Datenträger";
        }

        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        refreshActions = () =>
        {
            cancel.IsVisible = active is not null;
            local.IsEnabled = !busy;
            if (busy) return;
            var target = Selected();
            choose.IsEnabled = target is not null;
            synchronize.IsEnabled = target is { Enabled: true } && CanConnect && _transport is ReadOnlyMailTransport &&
                _liveAccounts.Any(a => a.Id == target.AccountId && !a.Paused);
            ToolTip.SetTip(synchronize, synchronize.IsEnabled ? "Den ausgewählten Ordner lesend abgleichen." :
                "Wähle einen aktivierten Offline-Ordner eines verfügbaren Kontos im Online-Modus.");
        };
        list.SelectionChanged += (_, _) => refreshActions();
        dialog.Content = StackGrid("Auto,Auto,*,Auto,Auto,Auto", statistics, ComposeBar(local, settings, backup, restore),
            ListWithHint(list, "Keine Ordner verfügbar", "Rufe die Ordner eines Kontos ab oder stelle eine Offline-Sicherung wieder her."),
            note, ComposeBar(choose, synchronize, cancel, clear, retentionCleanup), Actions(CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(14);
        try { await RefreshAsync(); }
        catch (Exception error) when (ComposeProblem(error) || error is Microsoft.Data.Sqlite.SqliteException)
        { note.Text = "Der geschützte Offline-Speicher konnte nicht gelesen werden."; }
        refreshActions();
        if (await dialog.ShowDialog<bool>(this)) await OpenLocalCopiesAsync();
    }

    private async Task OpenLocalCopiesAsync()
    {
        if (_changingArchive) return;
        _changingArchive = true;
        ApplyNetworkPolicy();
        try
        {
            var folders = await Task.Run(OfflineStore.Folders);
            if (folders.Length == 0) { _activity.Text = "Es sind noch keine lokalen Ordner vorhanden."; return; }
            await ReleaseArchive();
            _archive = new LocalMailboxView(OfflineStore);
            _folders = folders;
            _accountNames = folders.Select(item => item.AccountId).Distinct(StringComparer.Ordinal).ToDictionary(id => id,
                id => _liveAccounts.FirstOrDefault(account => account.Id == id)?.DisplayName ?? "Lokales Konto", StringComparer.Ordinal);
            _currentSmart = SmartFolder.BuiltIn.Single(folder => folder.Kind == SmartFolderKind.All);
            RenderNavigation();
            await LoadPageAsync(false, whileOpening: true);
        }
        catch (Exception error) when (ComposeProblem(error) || error is Microsoft.Data.Sqlite.SqliteException)
        { _activity.Text = "Lokale Nachrichten konnten nicht geöffnet werden."; }
        finally { _changingArchive = false; ApplyNetworkPolicy(); }
    }

    private static NumericUpDown Limit(decimal minimum, decimal maximum, decimal value) => new() { Minimum = minimum, Maximum = maximum, Value = value };
    private static Control OfflineLimit(string label, NumericUpDown input)
    {
        Configure(input, label, "Ungültige Werte werden auf die sicheren Speichergrenzen begrenzt.");
        return new StackPanel { Children = { Text(label, 12, "Muted"), input } };
    }

    private static string OfflineState(OfflineSyncState status) => status switch
    {
        OfflineSyncState.Complete => "Abgleich abgeschlossen", OfflineSyncState.Partial => "Teilweise synchronisiert",
        OfflineSyncState.Running => "Letzter Abgleich unterbrochen oder aktiv", OfflineSyncState.Failed => "Abgleich fehlgeschlagen",
        _ => "Noch nicht synchronisiert"
    };
}
