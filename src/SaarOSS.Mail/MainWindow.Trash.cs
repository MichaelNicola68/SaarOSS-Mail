// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly Dictionary<(string Account, string Path), TrashPurgeSupport> _trashRestrictions = [];

    private bool IsTrashFolder(AccountConfig account, string path) =>
        FindNavigationItem(account)?.Folders.Any(folder => folder.Path == path && folder.Role == MailboxRole.Trash) == true;

    private string? TrashActionRestriction(AccountConfig account, string path)
    {
        if (OfflineNetwork.IsOffline || _readingOffline) return OfflineActionHint;
        if (_mailboxWork is not null) return "Warte, bis die laufende Ordneraktion abgeschlossen ist.";
        if (!IsTrashFolder(account, path)) return "Nur ein vom Server ausgewiesener Papierkorb lässt sich endgültig leeren.";
        if (_trashRestrictions.TryGetValue((account.Id, path), out var restriction))
            return MailService.TrashPurgeRestriction(restriction);
        if (_selectedAccount?.Id != account.Id) return null;
        var support = _mailboxActionSupport?.TrashPurge ?? TrashPurgeSupport.Unknown;
        if (_currentFolder != path)
            return support == TrashPurgeSupport.UidPlusMissing ? MailService.TrashPurgeRestriction(support) : null;
        return support == TrashPurgeSupport.Available ? null : MailService.TrashPurgeRestriction(support);
    }

    private void UpdateEmptyTrashButton()
    {
        if (EmptyTrashButton is null) return;
        var account = _selectedAccount;
        var show = account is not null && IsTrashFolder(account, _currentFolder);
        EmptyTrashButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        var reason = TrashActionRestriction(account!, _currentFolder);
        EmptyTrashButton.IsEnabled = reason is null;
        EmptyTrashButton.ToolTip = reason ?? "Alle Nachrichten im Papierkorb erfassen, auch noch nicht geladene. Danach wird deine ausdrückliche Bestätigung benötigt.";
    }

    private async void EmptyTrash_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAccount is { } account) await RunTrashPurgeAsync(account, _currentFolder, entire: true);
    }

    private async Task RunTrashPurgeAsync(AccountConfig account, string path, bool entire, MessageIdentity? contextual = null)
    {
        if (TrashActionRestriction(account, path) is not null) return;
        var selection = entire ? null : SnapshotOfSelection(CurrentActionTarget(contextual));
        if (!entire && selection is null) return;
        using var cancel = BeginMailboxWork();
        try
        {
            var snapshot = await _mailboxTrash.PreviewTrashPurgeAsync(account, path, selection, cancel.Token);
            if (snapshot.Mailbox.AccountId != account.Id || snapshot.Mailbox.Path != path)
                throw new MailboxChangedException();
            if (snapshot.Uids.Count == 0)
            {
                if (_selectedAccount?.Id == account.Id && _currentFolder == path) await LoadMessagesAsync();
                SetStatus("Der Papierkorb ist bereits leer. Es wurde nichts gelöscht.", true);
                return;
            }
            if (!ConfirmTrashPurge(account, snapshot, entire))
            {
                SetStatus("Papierkorbaktion abgebrochen. Es wurde nichts gelöscht.", true);
                return;
            }
            cancel.Token.ThrowIfCancellationRequested();
            if (!entire && (SnapshotOfSelection(CurrentActionTarget(contextual)) is not { } current ||
                current.Mailbox != snapshot.Mailbox || !current.Uids.SequenceEqual(snapshot.Uids)))
                throw new MailboxRequestException("Die Auswahl hat sich seit der Vorschau geändert. Starte die Aktion erneut.");

            var approval = TrashPurgeApproval.Confirm(snapshot, acknowledged: true);
            MailboxProgress.Maximum = snapshot.Uids.Count;
            MailboxProgress.IsIndeterminate = false;
            SetStatus($"Endgültige Löschung läuft · 0 von {snapshot.Uids.Count:N0}", true);
            var reporting = true;
            var progress = new Progress<int>(done =>
            {
                if (!ReferenceEquals(cancel, _mailboxWork) || !reporting || cancel.IsCancellationRequested) return;
                MailboxProgress.Value = done;
                SetStatus($"Endgültige Löschung läuft · {done:N0} von {snapshot.Uids.Count:N0}", true);
            });
            var result = await _mailboxTrash.PurgeTrashAsync(account, approval, progress, cancel.Token);
            reporting = false;
            var report = $"{result.Confirmed:N0} endgültig gelöscht · {result.Missing:N0} vorher nicht mehr vorhanden · " +
                $"{result.Uncertain:N0} unklar · {result.NotAttempted:N0} nicht begonnen.";
            if (result.Cancelled) report = "Abgebrochen. " + report;
            if (result.Detail.Length > 0) report += " " + result.Detail;
            if (result.Uncertain > 0)
                report += " Einzelne Nachrichten können noch als gelöscht markiert sein. Prüfe den Papierkorb, bevor du über weitere Schritte entscheidest.";
            if (_selectedAccount?.Id == account.Id && _currentFolder == path)
            {
                ClearMailboxSelection();
                try { await LoadMessagesAsync(); }
                catch (Exception) { report += " Die Nachrichtenliste konnte nicht neu geladen werden."; }
            }
            try
            {
                var count = await _mailboxTrash.GetTrashCountAsync(account, path);
                report += $" Aktueller Papierkorb: {count:N0} {(count == 1 ? "Nachricht" : "Nachrichten")}.";
            }
            catch (Exception) { report += " Die aktuelle Nachrichtenanzahl konnte nicht bestätigt werden."; }
            if (!result.Complete) _diagnostics.Warning("Papierkorb", $"Gelöscht: {result.Confirmed}, unklar: {result.Uncertain}, nicht begonnen: {result.NotAttempted}.");
            SetStatus(report, result.Complete);
            MessageBox.Show(this, report, "Ergebnis der Papierkorbaktion", MessageBoxButton.OK,
                result.Complete ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { SetStatus("Papierkorbaktion abgebrochen.", false); }
        catch (TrashPurgeUnavailableException error)
        {
            _trashRestrictions[(account.Id, path)] = error.Support;
            ReportMailboxError(new MailboxRequestException(error.Message));
        }
        catch (Exception error) { ReportMailboxError(error); }
        finally { EndMailboxWork(); }
    }

    private bool ConfirmTrashPurge(AccountConfig account, MailboxSnapshot snapshot, bool entire)
    {
        var dialog = new Window
        {
            Title = "Endgültige Löschung bestätigen", Owner = this, Width = 510,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        var heading = ComposeUi.Text("⚠  Endgültige Löschung", 19, true);
        heading.Foreground = AppearanceTheme.Brush("Danger");
        panel.Children.Add(heading);
        panel.Children.Add(ComposeUi.Text($"Konto: {account.DisplayName} <{account.Email}>\nOrdner: {snapshot.Mailbox.Path}\n" +
            $"Anzahl: {snapshot.Uids.Count:N0}\n" + (entire ? "Gesamter Papierkorb zum Zeitpunkt der Erfassung." : "Ausgewählte Nachrichten."), 13));
        panel.Children.Add(ComposeUi.Text("Gelöschte Nachrichten lassen sich in SaarOSS Mail nicht wiederherstellen.", 13, true));
        var acknowledge = new CheckBox { Content = "Ich bestätige die endgültige Löschung dieser Nachrichten.",
            Margin = new Thickness(0, 10, 0, 10), ToolTip = "Bestätige die angezeigte Nachrichtenmenge, um die Löschschaltfläche freizugeben." };
        var abort = ComposeUi.Button("Abbrechen", "Die Löschabfrage ohne Änderung schließen.");
        abort.IsCancel = abort.IsDefault = true;
        var purge = ComposeUi.Button("Endgültig löschen", "Die erfassten Nachrichten dauerhaft vom Server entfernen.", () =>
        {
            if (acknowledge.IsChecked == true) dialog.DialogResult = true;
        }, primary: true);
        purge.IsEnabled = false;
        acknowledge.Checked += (_, _) => purge.IsEnabled = true;
        acknowledge.Unchecked += (_, _) => purge.IsEnabled = false;
        panel.Children.Add(acknowledge);
        var buttons = new WrapPanel();
        buttons.Children.Add(abort);
        buttons.Children.Add(purge);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => abort.Focus();
        return dialog.ShowDialog() == true && acknowledge.IsChecked == true;
    }
}
