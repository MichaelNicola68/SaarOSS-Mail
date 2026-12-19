// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly AccountChanges _accountChanges = new(PlatformServices.Credentials, PlatformServices.OAuthTokens, PlatformServices.OAuth.DeleteAsync, new AccountCredentialJournal());
    private readonly SemaphoreSlim _accountEdits = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _lastFetched = new(), _lastAttempt = new();
    private readonly Dictionary<SmartSourceKey, (uint Generation, uint Newest)> _inboxBaseline = new();
    private void ClearRuleBaseline(string accountId)
    {
        foreach (var key in _inboxBaseline.Keys.Where(item => item.AccountId == accountId).ToArray()) _inboxBaseline.Remove(key);
    }
    private bool _accountsDialogOpen, _refreshInProgress;

    private async void ManageAccounts_Click(object sender, RoutedEventArgs e) => await ManageAccountSettingsAsync();

    private Task ManageAccountSettingsAsync(AccountConfig? selected = null)
    {
        if (_accountsDialogOpen || _mailboxWork is not null || _refreshInProgress || _smartLoad is not null) return Task.CompletedTask;
        _accountsDialogOpen = true;
        try
        {
            var management = new AccountSettingsWindow(() => _accounts.ToArray(), (selected ?? _selectedAccount)?.Id,
                ExecuteAccountCommandAsync, MoveAccountAsync, DescribeAccount, CheckExistingAccountAsync)
            { Owner = this, Icon = Icon };
            management.ShowDialog();
        }
        finally { _accountsDialogOpen = false; }
        return Task.CompletedTask;
    }

    private async Task<string?> ExecuteAccountCommandAsync(Window owner, AccountCommand command, AccountConfig? account)
    {
        if (_mailboxWork is not null || _refreshInProgress || _smartLoad is not null || !await _accountEdits.WaitAsync(0)) return null;
        try
        {
            var current = command == AccountCommand.Add || account is null ? null : _accounts.FirstOrDefault(item => item.Id == account.Id);
            if (command == AccountCommand.Add || command == AccountCommand.Edit)
            {
                if (command == AccountCommand.Edit && current is null) return null;
                if (current is null && _accounts.Count >= AccountManagement.Limit)
                    throw new InvalidOperationException("Das Kontenlimit ist erreicht.");
                var editor = new AccountEditorWindow(current,
                    (candidate, smtp, login, cancel) => _accountEndpointCheck(candidate, smtp, login, cancel, false),
                    (candidate, cancel) => PlatformServices.OAuth.AuthorizeAsync(OAuthRegistration.For(candidate), cancel),
                    candidate => AccountManagement.Duplicate(candidate, _accounts))
                { Owner = owner, Icon = Icon };
                if (editor.ShowDialog() != true || editor.Result is not { } result) return null;
                var changedLogin = current is null || !AccountManagement.SameLogin(current, result) || editor.Login is not null;
                var next = await _accountChanges.SaveAsync(_accounts.ToArray(), result, editor.Login, SaveAccountsAsync,
                    () => _diagnostics.Warning("Kontenverwaltung", "Ein nicht mehr verwendeter Zugangseintrag konnte nicht entfernt werden."));
                if (changedLogin) { _mail.ForgetConnectionChecks(result.Id); ClearRuleBaseline(result.Id); }
                await ApplyAccountListAsync(next, changedLogin ? result.Id : null);
                return result.Id;
            }
            if (current is null) return null;
            if (command == AccountCommand.Remove)
            {
                var credential = current.Authentication == AccountAuthentication.OAuth ? "geschützte OAuth-Freigabe" :
                    "Kennwort oder App-Kennwort im Windows-Anmeldeinformationsspeicher";
                var warning = $"Konto: {current.DisplayName} <{current.Email}>\n\n" +
                    $"Entfernt werden die lokale Konfiguration, Kontenfarbe, Abrufregeln und dieses lokale Zugangsmerkmal: {credential}.\n\n" +
                    "Entwürfe, Signatur, Kontakte und gespeicherte Favoriten bleiben erhalten. Kontakte bleiben unter „Ehemaliges Konto“ im Adressbuch. Favoriten dieses Kontos werden danach ausgeblendet. Auf dem Mailserver wird nichts gelöscht.\n\nKonto entfernen?";
                if (!ConfirmAccountRemoval(owner, warning)) return current.Id;
                var next = await _accountChanges.RemoveAsync(_accounts.ToArray(), current.Id, SaveAccountsAsync);
                _mail.ForgetConnectionChecks(current.Id);
                _lastAttempt.Remove(current.Id); _lastFetched.Remove(current.Id); ClearRuleBaseline(current.Id);
                await ApplyAccountListAsync(next);
                await PersistFetchTimesAsync();
                return null;
            }
            var changed = current.Copy();
            if (command == AccountCommand.Signature)
            {
                var signature = new TextBox { Text = _outgoingDraftStore.Signature(current.Id), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 120, MaxLength = 4000,
                    ToolTip = "Nurtextsignatur für dieses Konto, höchstens 4.000 Zeichen." };
                if (EditAccountValue(owner, "Kontosignatur bearbeiten", signature)) _outgoingDraftStore.SaveSignature(current.Id, signature.Text);
                return current.Id;
            }
            if (command is AccountCommand.Up or AccountCommand.Down)
            {
                var index = _accounts.IndexOf(current);
                var target = index + (command == AccountCommand.Up ? -1 : 1);
                if (target >= 0 && target < _accounts.Count)
                    await MoveAccountCoreAsync(current.Id, _accounts[target].Id);
                return current.Id;
            }
            if (command == AccountCommand.Rename)
            {
                var input = new TextBox { Text = current.DisplayName, MaxLength = 120, ToolTip = "Lokaler Anzeigename des Kontos." };
                if (!EditAccountValue(owner, "Konto umbenennen", input)) return current.Id;
                changed.DisplayName = input.Text.Trim();
            }
            else if (command == AccountCommand.Color)
            {
                var picker = new ComboBox { ItemsSource = AccountManagement.Colors, DisplayMemberPath = "Value",
                    SelectedValuePath = "Key", SelectedValue = current.Color, ToolTip = "Dezente Kennzeichnung des Kontos in der Seitenleiste." };
                if (!EditAccountValue(owner, "Kontenfarbe auswählen", picker)) return current.Id;
                changed.Color = picker.SelectedValue as string ?? "";
            }
            else if (command == AccountCommand.Options)
            {
                var intervals = AccountManagement.RefreshChoices.Select(minutes => new
                    { Minutes = minutes, Label = minutes switch { -1 => "Programmeinstellung", 0 => "Aus", 1 => "Jede Minute", _ => $"Alle {minutes} Minuten" } });
                var picker = new ComboBox { ItemsSource = intervals, DisplayMemberPath = "Label", SelectedValuePath = "Minutes",
                    SelectedValue = current.RefreshMinutes, ToolTip = "Abrufzeit für dieses Konto. Programmeinstellung übernimmt die allgemeine Vorgabe." };
                var notify = new CheckBox { Content = "Im Hauptfenster auf neue Nachrichten hinweisen", IsChecked = current.NotifyOnNewMail,
                    Margin = new Thickness(0, 7, 0, 0), ToolTip = "Zeigt einen lokalen Hinweis beim Hintergrundabruf. Absender und Inhalte werden nicht angezeigt." };
                var panel = new StackPanel();
                panel.Children.Add(ComposeUi.Text("Automatisches Abrufintervall", 13, true));
                panel.Children.Add(picker); panel.Children.Add(notify);
                if (!EditAccountValue(owner, "Abruf und Hinweise", panel)) return current.Id;
                changed.RefreshMinutes = (int)(picker.SelectedValue ?? -1);
                changed.NotifyOnNewMail = notify.IsChecked == true;
            }
            else if (command == AccountCommand.TogglePause) changed.Paused = !current.Paused;
            else if (command == AccountCommand.Default && !current.Paused) changed.DefaultSender = true;
            else return current.Id;

            // These controls only edit local presentation and scheduling. Legacy server details remain usable.
            var changedList = _accounts.Select(item => item.Id == changed.Id ? changed : changed.DefaultSender && item.DefaultSender
                ? ClearDefault(item) : item).ToArray();
            if (string.IsNullOrWhiteSpace(changed.DisplayName) || changed.DisplayName.Any(char.IsControl))
                throw new InvalidOperationException("Gib einen gültigen Anzeigenamen ein.");
            await SaveAccountsAsync(changedList);
            if (changed.Paused != current.Paused)
            {
                ClearRuleBaseline(changed.Id);
                _lastAttempt[changed.Id] = DateTimeOffset.UtcNow;
            }
            await ApplyAccountListAsync(changedList);
            return current.Id;
        }
        finally { _accountEdits.Release(); }
    }

    private static AccountConfig ClearDefault(AccountConfig account)
    {
        var copy = account.Copy();
        copy.DefaultSender = false;
        return copy;
    }

    private async Task MoveAccountAsync(string source, string destination)
    {
        if (_refreshInProgress || !await _accountEdits.WaitAsync(0)) return;
        try { await MoveAccountCoreAsync(source, destination); }
        finally { _accountEdits.Release(); }
    }

    private async Task MoveAccountCoreAsync(string source, string destination)
    {
        var next = _accounts.ToList();
        var from = next.FindIndex(account => account.Id == source);
        var to = next.FindIndex(account => account.Id == destination);
        if (from < 0 || to < 0 || to == from) return;
        var item = next[from];
        next.RemoveAt(from);
        next.Insert(to, item);
        await SaveAccountsAsync(next.ToArray());
        await ApplyAccountListAsync(next);
    }

    private Task SaveAccountsAsync(AccountConfig[] accounts) => _accountStore.SaveAsync(accounts);

    private async Task ApplyAccountListAsync(IReadOnlyList<AccountConfig> next, string? changedLogin = null)
    {
        var previous = _selectedAccount;
        var wasLoading = _loadingAccountFolders;
        _loadingAccountFolders = true;
        try
        {
            _accounts.Clear();
            foreach (var account in next) _accounts.Add(account);
            foreach (var unused in _accountNavigationItems.Where(item => !next.Any(account => account.Id == item.Account.Id)).ToArray())
                _accountNavigationItems.Remove(unused);
            for (var index = 0; index < next.Count; index++)
            {
                var account = next[index];
                var navigation = FindNavigationItem(account);
                if (navigation is null)
                {
                    _lastAttempt.TryAdd(account.Id, DateTimeOffset.UtcNow);
                    _accountNavigationItems.Insert(index, new(account));
                }
                else
                {
                    navigation.UpdateAccount(account);
                    var currentIndex = _accountNavigationItems.IndexOf(navigation);
                    if (index != currentIndex) _accountNavigationItems.Move(currentIndex, index);
                    if (account.Id == changedLogin) navigation.Folders.Clear();
                }
            }
        }
        finally { _loadingAccountFolders = wasLoading; }
        RefreshFavoriteNavigationItems();
        ConfigureAutoRefresh(_mailPreferences.AutoRefreshMinutes);
        if (_smartFolder is { } smart)
        {
            if (changedLogin is not null)
            {
                _smartCatalog.Remove(changedLogin);
                foreach (var source in _smartSources.Where(source => source.Key.AccountId == changedLogin))
                {
                    _smartIndex.Remove(source.Key);
                    _smartServerIndex?.Remove(source.Key);
                }
            }
            SetSmartSources(BuildSmartSources(smart, server: _smartServerIndex is not null));
            ApplySmartRows();
            await SaveNavigationStateAsync();
            return;
        }
        var active = _accountNavigationItems.FirstOrDefault(item => !item.Account.Paused && item.Account.Id == previous?.Id)
            ?? _accountNavigationItems.FirstOrDefault(item => !item.Account.Paused);
        if (active is null)
        {
            ShowNoAccountState();
            if (next.Count > 0) InfoBanner.Text = "Alle Konten sind pausiert. In der Kontenverwaltung kannst du sie wieder aktivieren.";
        }
        else if (active.Account.Id != previous?.Id || changedLogin == active.Account.Id)
        {
            ResetMailboxView();
            await OpenMailboxAsync(active, active.SelectedFolder ?? "INBOX", refreshFolders: true);
        }
        else
        {
            _selectedAccount = active.Account;
            UpdateMailboxSelection();
        }
        await SaveNavigationStateAsync();
    }

    private string DescribeAccount(AccountConfig account)
    {
        var status = _mail.LastConnectionCheck(account.Id, "IMAP");
        var smtp = _mail.LastConnectionCheck(account.Id, "SMTP");
        var latestIssue = _mail.LastConnectionFailure(account.Id);
        var interval = AccountManagement.RefreshPeriod(account, _mailPreferences.AutoRefreshMinutes);
        var imapSecurity = account.ImapSecurity == MailEncryption.Tls ? "TLS" : "STARTTLS";
        var smtpSecurity = account.SmtpSecurity == MailEncryption.Tls ? "TLS" : "STARTTLS";
        var auth = account.Authentication switch { AccountAuthentication.Password => "Kennwort", AccountAuthentication.AppPassword => "App-Kennwort", _ => "OAuth 2.0" };
        var color = AccountManagement.Colors.GetValueOrDefault(account.Color ?? "") ?? "Standard";
        return $"{account.DisplayName} <{account.Email}>\n{(account.Paused ? "Pausiert" : "Aktiv")}" +
            (account.DefaultSender ? " · Standard-Absender" : "") + $" · Kontenfarbe: {color}\n" +
            $"IMAP {account.ImapHost}:{account.ImapPort} · {imapSecurity}\nSMTP {account.SmtpHost}:{account.SmtpPort} · {smtpSecurity}\n" +
            $"Anmeldeverfahren: {auth}\nAutomatischer Abruf: {(interval == 0 ? "Aus" : $"{interval} Min.")} · Hinweise: {(account.NotifyOnNewMail ? "Ein" : "Aus")}\n" +
            $"Letzter erfolgreicher Nachrichtenabruf: {LastFetchLabel(account)}\n" +
            (status?.Summary("IMAP") ?? "IMAP-Anmeldung ungeprüft.") + "\n" +
            (smtp?.Summary("SMTP") ?? "SMTP-Anmeldung ungeprüft.") +
            (latestIssue is null ? "" : $"\nLetzter bekannter Verbindungsfehler: {latestIssue.Detail}");
    }

    private string LastFetchLabel(AccountConfig account) => _lastFetched.TryGetValue(account.Id, out var time)
        ? time.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "Noch nicht bestätigt";

    private async Task<ConnectionCheck> CheckExistingAccountAsync(AccountConfig account, bool smtp, CancellationToken token)
    {
        var report = await _accountEndpointCheck(account, smtp, null, token, true);
        if (report.Authenticated != true)
            _diagnostics.Warning(smtp ? "SMTP-Diagnose" : "IMAP-Diagnose", report.Detail);
        FindNavigationItem(account)?.SetConnectionIssue(report.Authenticated == true ? _mail.LastConnectionFailure(account.Id)?.Detail ?? "" : report.Detail);
        return report;
    }

    private static bool ConfirmAccountRemoval(Window owner, string detail)
    {
        var dialog = ComposeUi.Dialog(owner, "Konto lokal entfernen", 530, 350);
        var root = new DockPanel { Margin = new Thickness(15) };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Das Konto und seine Zugangsdaten behalten.", () => dialog.DialogResult = false);
        cancel.IsDefault = cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ComposeUi.Button("Konto lokal entfernen", "Nur die aufgeführten lokalen Kontodaten und Zugangsdaten entfernen.",
            () => dialog.DialogResult = true));
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = ComposeUi.Text(detail, 14) });
        dialog.Content = root;
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    private static bool EditAccountValue(Window owner, string title, FrameworkElement control)
    {
        var window = new Window { Title = title, Owner = owner, Width = 470, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(15) };
        panel.Children.Add(control);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Eingaben verwerfen.", () => window.DialogResult = false);
        cancel.IsCancel = true;
        var save = ComposeUi.Button("Speichern", "Die lokale Einstellung übernehmen.", () => window.DialogResult = true, primary: true);
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        panel.Children.Add(buttons); window.Content = panel;
        window.Loaded += (_, _) => control.Focus();
        return window.ShowDialog() == true;
    }

    private void PopulateAccountMenu(ContextMenu menu, AccountNavigationItem navigation)
    {
        var account = navigation.Account;
        var index = _accounts.IndexOf(account);
        var canWork = !_refreshInProgress && !_accountsDialogOpen;
        Menu(menu, "Konto abrufen", account.Paused ? "Aktiviere dieses Konto zuerst." : "Ordner und Nachrichten des aktiven Kontos abrufen.",
            async () => await OpenMailboxAsync(navigation, navigation.SelectedFolder ?? "INBOX", refreshFolders: true), canWork && !account.Paused);
        Add(AccountCommand.Edit, "Konto bearbeiten …", "Serverdaten und Zugangseinstellungen bearbeiten.");
        Menu(menu, "Verbindung prüfen …", "Kontenverwaltung mit IMAP- und SMTP-Diagnose für dieses Konto öffnen.",
            () => ManageAccountSettingsAsync(account), canWork);
        Add(AccountCommand.Default, "Als Standard-Absenderkonto festlegen", "Dieses aktive Konto für neue Nachrichten vorauswählen.", !account.Paused && !account.DefaultSender);
        Add(AccountCommand.Color, "Kontenfarbe ändern …", "Die Farbe dieses Kontos in der Seitenleiste ändern.");
        Add(AccountCommand.Up, "Konto nach oben verschieben", "Das Konto eine Position nach oben verschieben.", index > 0);
        Add(AccountCommand.Down, "Konto nach unten verschieben", "Das Konto eine Position nach unten verschieben.", index >= 0 && index < _accounts.Count - 1);
        Add(AccountCommand.TogglePause, account.Paused ? "Konto aktivieren" : "Konto pausieren", account.Paused
            ? "Das Konto für Abruf und Versand freigeben." : "Regulären Abruf und Versand dieses Kontos aussetzen.");
        Menu(menu, "Kontoeigenschaften …", "Einstellungen, Verbindungszustände und letzten Abruf anzeigen.",
            () => ManageAccountSettingsAsync(account), canWork);
        Menu(menu, "Offline-Speicherung für dieses Konto …", "Das Offline-Zentrum mit dem Posteingang dieses Kontos öffnen.",
            () => OpenOfflineCenter(this, new OfflineFolder(account.Id, "INBOX", MailboxRole.Inbox)), canWork);
        Menu(menu, "Regel-Zentrum für dieses Konto …", "Nachrichten des ausgewählten Kontos im Regel-Zentrum prüfen.",
            async () => await OpenRulesAsync(this, RuleInputScope.ConfirmedInboxes, onlyAccount: account.Id), canWork);
        Add(AccountCommand.Remove, "Konto entfernen …", "Die lokale Entfernung dieses Kontos ausdrücklich bestätigen.");
        void Add(AccountCommand command, string title, string tip, bool enabled = true) => Menu(menu, title, tip,
            async () =>
            {
                try { await ExecuteAccountCommandAsync(this, command, account); }
                catch (Exception error) { SetStatus(UserMessageFormatter.ToGerman(error), false); }
            }, canWork && enabled);
    }

    private void MarkFetchSuccess(AccountConfig account)
    {
        if (!_accounts.Any(current => ReferenceEquals(current, account))) return;
        _lastAttempt[account.Id] = _lastFetched[account.Id] = DateTimeOffset.UtcNow;
        FindNavigationItem(account)?.SetConnectionIssue("");
    }

    private int ObserveInbox(AccountConfig account, string path, MailSummaryPage page) => ObserveInbox(account, path, page.UidValidity, page.Messages);

    private int ObserveInbox(AccountConfig account, string path, uint validity, IEnumerable<MailSummary> messages)
    {
        if (validity == 0) return 0;
        var candidates = messages.Where(message => message.AccountId == account.Id && message.FolderPath == path && message.UidValidity == validity).ToArray();
        var newest = candidates.Select(message => message.Uid).DefaultIfEmpty().Max();
        var key = new SmartSourceKey(account.Id, path);
        var changed = _inboxBaseline.TryGetValue(key, out var previous) && previous.Generation == validity && newest > previous.Newest;
        _inboxBaseline[key] = (validity, previous.Generation == validity ? Math.Max(previous.Newest, newest) : newest);
        if (changed) _ = ObserveRuleArrivalsAsync(account, validity, previous.Newest, candidates.Where(message => message.Uid > previous.Newest).ToArray());
        return changed && account.NotifyOnNewMail ? 1 : 0;
    }

    private async Task PersistFetchTimesAsync()
    {
        try { await _accountStore.SaveFetchTimesAsync(new Dictionary<string, DateTimeOffset>(_lastFetched)); }
        catch (Exception) { _diagnostics.Warning("Kontenverwaltung", "Die Abrufzeit konnte lokal nicht gespeichert werden."); }
    }
}

