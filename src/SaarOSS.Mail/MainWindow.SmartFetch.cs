// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private AccountConfig? SourceAccountForKey(SmartSourceKey key) => _accounts.FirstOrDefault(account => !account.Paused && account.Id == key.AccountId);

    private IEnumerable<AccountConfig> SmartAccounts(SmartFolder folder, bool server) =>
        _accounts.Where(account => !account.Paused && folder.BaseCriteria.IncludesAccount(account.Id) &&
            (!server || _smartExtra.IncludesAccount(account.Id)));

    private SmartSource[] BuildSmartSources(SmartFolder folder, bool server) => SmartAccounts(folder, server)
        .SelectMany(account => KnownSmartFolders(account.Id).Where(mailbox => folder.IncludesFolder(mailbox, folder.BaseCriteria) &&
            (!server || folder.IncludesFolder(mailbox, _smartExtra))).Select(mailbox => new SmartSource(account, mailbox)))
        .DistinctBy(source => source.Key).ToArray();

    private IEnumerable<MailboxFolder> KnownSmartFolders(string id) => _smartCatalog.GetValueOrDefault(id) ?? [];

    private void SetSmartSources(SmartSource[] sources)
    {
        _smartSources = sources.Take(SmartMailboxIndex.MaximumSources).ToArray();
        _smartByKey = _smartSources.ToDictionary(source => source.Key);
        _smartScopeHint = sources.Length > _smartSources.Length ? $"{sources.Length - _smartSources.Length:N0} weitere Ordner liegen außerhalb der Abrufgrenze." : "";
    }

    private async Task RefreshSmartAsync(bool older = false, bool serverSearch = false, IReadOnlySet<string>? due = null)
    {
        if (_smartFolder is not { } folder || IsProgramLocked || _accountsDialogOpen || _refreshInProgress) return;
        if (OfflineNetwork.IsOffline)
        {
            if (serverSearch) { SetStatus("Die IMAP-Suche ist im manuellen Offline-Modus gesperrt.", false); return; }
            try { await LoadOfflineSmartAsync(folder); }
            catch (Exception) { SetStatus("Die lokalen Nachrichten dieses Smart-Ordners konnten nicht gelesen werden.", false); }
            return;
        }
        if (_smartLoad is { IsCancellationRequested: false }) return;
        using var request = new CancellationTokenSource();
        _smartLoad = request;
        var token = request.Token;
        var acquired = false;
        try
        {
            await _smartReadGate.WaitAsync(token);
            acquired = true;
            if (!ReferenceEquals(folder, _smartFolder)) return;
            if (serverSearch) _smartServerIndex = new();
            else if (!older && due is null) _smartServerIndex = null;
            else if (_smartServerIndex is not null) return;

            var destination = ActiveSmartIndex;
            FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Visible;
            CancelSmartLoadButton.IsEnabled = true;
            LoadOlderButton.IsEnabled = false;
            UpdateMailboxSelection();

            var included = SmartAccounts(folder, serverSearch).ToArray();
            if (!older)
            {
                foreach (var account in included.Where(account => due is null || due.Contains(account.Id)))
                {
                    token.ThrowIfCancellationRequested();
                    _lastAttempt[account.Id] = DateTimeOffset.UtcNow;
                    _smartAccountNotes[account.Id] = "Ordnerprüfung läuft.";
                    SetStatus($"Prüfe Ordner von {account.DisplayName} …", true);
                    try
                    {
                        var known = await _mailboxReader.ListMailboxesAsync(account, token);
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(folder, _smartFolder)) return;
                        _smartCatalog[account.Id] = known;
                        _smartAccountNotes.Remove(account.Id);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        _smartAccountNotes[account.Id] = "Ordnerprüfung abgebrochen.";
                        throw;
                    }
                    catch (Exception error)
                    {
                        _smartAccountNotes[account.Id] = "Ordner nicht erneut bestätigt. " + UserMessageFormatter.ToGerman(error);
                        FindNavigationItem(account)?.SetConnectionIssue(UserMessageFormatter.ToGerman(error));
                    }
                }
            }

            SetSmartSources(BuildSmartSources(folder, serverSearch));
            if (serverSearch) destination.RetainSources(_smartSources.Select(source => source.Key));
            if (!older && due is null) _smartSourceNotes.Clear();
            if (destination.Count >= SmartMailboxIndex.MaximumMessages && !serverSearch)
                destination.RetainSources(_smartSources.Select(source => source.Key));
            var work = _smartSources.Where(source => (due is null || due.Contains(source.Key.AccountId)) &&
                (!older || destination.Get(source.Key)?.HasOlder == true && _smartExtra.IncludesAccount(source.Key.AccountId) &&
                    folder.IncludesFolder(source.Folder, _smartExtra))).ToArray();
            foreach (var source in work) _smartSourceNotes[source.Key] = "In diesem Lauf noch nicht geprüft.";
            var query = _smartExtra with { Text = SearchBox.Text.Trim() };
            for (var index = 0; index < work.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var source = work[index];
                var account = SourceAccountForKey(source.Key);
                if (account is null || !ReferenceEquals(account, source.Account)) continue;
                if (_smartAccountNotes.ContainsKey(account.Id) && !older)
                {
                    _smartSourceNotes[source.Key] = "Wegen fehlender Ordnerbestätigung nicht erneut abgerufen.";
                    continue;
                }
                var existing = destination.Get(source.Key);
                if (destination.Count >= SmartMailboxIndex.MaximumMessages && (older || existing is null))
                {
                    _smartSourceNotes[source.Key] = "Speichergrenze für diese Ansicht erreicht. Weitere Nachrichten ungeprüft.";
                    continue;
                }
                SetStatus($"{(serverSearch ? "Server-Suche" : "Abruf")} {index + 1:N0} von {work.Length:N0} · {account.DisplayName} · {source.Folder.Path}", true);
                try
                {
                    if (serverSearch && _mailboxReader is not IMailboxSmartSearch)
                        throw new MailboxRequestException("Der aktuelle Nachrichtenzugriff unterstützt keine Serversuche.");
                    var page = serverSearch ? await ((IMailboxSmartSearch)_mailboxReader).SearchMailboxAsync(account, source.Key.Path, source.Folder.Role, folder.BaseCriteria, query, token) :
                        await _mailboxReader.LoadSummariesAsync(account, source.Key.Path, older ? existing!.NextOffset : 0,
                            SmartMailboxIndex.PageSize, token, retainedValidity: older ? 0 : existing?.Validity ?? 0,
                            retainedUids: older ? null : destination.Retained(source.Key));
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(folder, _smartFolder) || !ReferenceEquals(account, SourceAccountForKey(source.Key))) return;
                    foreach (var message in page.Messages) { message.AccountName = account.DisplayName; message.AccountColor = account.Color; }
                    if (page.ActualRole is { } actual && actual != source.Folder.Role) throw new MailboxChangedException();
                    if (!destination.Apply(source.Key, page, older))
                        _smartSourceNotes[source.Key] = older && existing?.Validity != page.UidValidity
                            ? "Ordnerkennungen geändert. Bitte neu abrufen." : "Speichergrenze erreicht. Ein Teil der Nachrichten wurde nicht geladen.";
                    else
                    {
                        _smartSourceNotes.Remove(source.Key);
                        if (!serverSearch)
                        {
                            MarkFetchSuccess(account);
                            if (source.Folder.Role == MailboxRole.Inbox && !older && ObserveInbox(account, source.Key.Path, page) > 0)
                                InfoBanner.Text = $"Neue Nachrichten in {account.DisplayName}.";
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (MailboxChangedException)
                {
                    destination.Remove(source.Key);
                    _smartSourceNotes[source.Key] = "Ordnerkennungen geändert. Bitte neu abrufen.";
                }
                catch (Exception error)
                {
                    _smartSourceNotes[source.Key] = error is MailboxRequestException ? error.Message : UserMessageFormatter.ToGerman(error);
                    FindNavigationItem(account)?.SetConnectionIssue(_smartSourceNotes[source.Key]);
                    _diagnostics.Warning("Smart-Ordner", "Ein Ordnerabruf oder eine Serversuche konnte nicht bestätigt werden.");
                }
            }
            if (!serverSearch) await PersistFetchTimesAsync();
            if (ReferenceEquals(folder, _smartFolder))
            {
                if (!serverSearch && work.Any(source => !_smartSourceNotes.ContainsKey(source.Key)))
                    LastRefreshLabel.Text = "Letzter Abruf: " + DateTime.Now.ToString("dd.MM.yyyy HH:mm");
                SetStatus(_smartSourceNotes.Count > 0 || _smartAccountNotes.Count > 0 ? "Ansicht aktualisiert. Nicht alle Quellen konnten geprüft werden." :
                    serverSearch ? "Begrenzte Suche auf den Mailservern abgeschlossen." : "Nachrichtenübersichten aktualisiert.", _smartSourceNotes.Count == 0 && _smartAccountNotes.Count == 0);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(folder, _smartFolder))
            {
                _smartScopeHint += " Abgebrochen. Noch nicht geprüfte Quellen bleiben unvollständig.";
                SetStatus("Abgerufenes bleibt sichtbar. Der Vorgang wurde abgebrochen.", false);
            }
        }
        finally
        {
            if (acquired) _smartReadGate.Release();
            if (ReferenceEquals(_smartLoad, request))
            {
                _smartLoad = null;
                if (!_refreshInProgress && _navigationLoad is null) FetchProgress.Visibility = CancelSmartLoadButton.Visibility = Visibility.Collapsed;
                if (ReferenceEquals(folder, _smartFolder) && !OfflineNetwork.IsOffline)
                {
                    _readingOffline = _offlineLookup = false;
                    ApplySmartRows();
                }
            }
        }
    }

    private void RememberOrdinaryPage(AccountConfig account, string path, MailSummaryPage page, bool older)
    {
        var key = new SmartSourceKey(account.Id, path);
        if (!KnownSmartFolders(account.Id).Any(folder => folder.Path == path && folder.Selectable)) return;
        foreach (var item in page.Messages) { item.AccountName = account.DisplayName; item.AccountColor = account.Color; }
        try { _smartIndex.Apply(key, page, older); }
        catch (MailboxChangedException) { _smartIndex.Remove(key); }
    }

    private void SmartScope_Click(object sender, RoutedEventArgs e)
    {
        UpdateSmartScope();
        var field = new TextBox { Text = SmartScopeLabel.ToolTip as string ?? "", IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        CreateMailboxDialog("Umfang der Nachrichtenansicht", SmartScopeLabel.Text, field, "Informationen schließen.", () => true, "Schließen").ShowDialog();
    }
}

