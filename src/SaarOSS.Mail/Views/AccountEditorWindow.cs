// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class AccountEditorWindow : Window
{
    private readonly AccountConfig? _original;
    private readonly AccountConfig _draft;
    private readonly Func<AccountConfig, bool, AccountLogin?, CancellationToken, Task<ConnectionCheck>> _check;
    private readonly Func<AccountConfig, CancellationToken, Task<OAuthMailToken>> _authorize;
    private readonly Func<AccountConfig, bool> _duplicate;
    private readonly TextBox _name = new() { MaxLength = 120 }, _email = new() { MaxLength = 254 },
        _imap = new() { MaxLength = 253 }, _imapPort = new() { MaxLength = 5 }, _smtp = new() { MaxLength = 253 },
        _smtpPort = new() { MaxLength = 5 }, _clientId = new() { MaxLength = 36 },
        _imapLogin = new() { MaxLength = 254 }, _smtpLogin = new() { MaxLength = 254 };
    private readonly PasswordBox _password = new() { MaxLength = 1024 };
    private readonly ComboBox _provider = new(), _imapTls = new(), _smtpTls = new(), _auth = new();
    private readonly TextBlock _status = ComposeUi.Text("", 13), _providerHint = ComposeUi.Text("", 12);
    private readonly StackPanel _content = new(), _passwordFields = new(), _oauthFields = new(), _help = new();
    private readonly CheckBox _saveWithoutLogin = new()
    {
        Content = "Nur Konfiguration speichern und das Konto pausieren",
        ToolTip = "Speichert keine Zugangsdaten. Das Konto kann nach einer erfolgreichen Prüfung aktiviert werden."
    };
    private readonly Button _save, _abortWork, _checkBoth;
    private readonly AccountConnectionResultView _imapResult = new("IMAP · Posteingang");
    private readonly AccountConnectionResultView _smtpResult = new("SMTP · Postausgang");
    private readonly ProgressBar _progress = new() { Height = 4, IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? _work;
    private OAuthMailToken? _newToken;
    private bool _testedImap, _testedSmtp, _applying, _manualProvider;
    private string? _automaticProvider;

    public AccountConfig? Result { get; private set; }
    public AccountLogin? Login { get; private set; }

    internal AccountEditorWindow(AccountConfig? original,
        Func<AccountConfig, bool, AccountLogin?, CancellationToken, Task<ConnectionCheck>> check,
        Func<AccountConfig, CancellationToken, Task<OAuthMailToken>> authorize, Func<AccountConfig, bool> duplicate)
    {
        _original = original;
        _draft = original?.Copy() ?? new AccountConfig();
        _check = check;
        _authorize = authorize;
        _duplicate = duplicate;
        Title = original is null ? "SaarOSS Mail – Konto einrichten" : "SaarOSS Mail – Konto bearbeiten";
        Width = 1040;
        Height = 665;
        MinWidth = 725;
        MinHeight = 475;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");

        var root = new DockPanel { Margin = new(18) };
        var heading = ComposeUi.Text(original is null ? "E-Mail-Konto einrichten" : "E-Mail-Konto bearbeiten", 23, true);
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _abortWork = ComposeUi.Button("Prüfung abbrechen", "Laufende Netzwerkprüfung oder OAuth-Anmeldung beenden.", () => _work?.Cancel());
        _abortWork.Visibility = Visibility.Collapsed;
        var cancel = ComposeUi.Button("Abbrechen", "Das Fenster schließen und die ungespeicherten Eingaben verwerfen.", () => DialogResult = false);
        cancel.IsCancel = true;
        _save = ComposeUi.Button("Konto speichern", "Speichert erst nach zwei bestätigten Anmeldungen, unveränderter Anmeldung oder ausdrücklich pausierter Einrichtung.", Save, primary: true);
        buttons.Children.Add(_abortWork);
        buttons.Children.Add(cancel);
        buttons.Children.Add(_save);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        _name.Text = _draft.DisplayName;
        _email.Text = _draft.Email;
        _email.IsReadOnly = original is not null;
        _provider.ItemsSource = new[] { "Eigener oder weiterer Anbieter" }.Concat(MailProviderCatalog.Providers.Select(item => item.Name));
        _imapTls.ItemsSource = _smtpTls.ItemsSource = new[] { "TLS ab Verbindungsbeginn", "STARTTLS erforderlich" };
        _auth.ItemsSource = new[] { "Kennwort", "App-Kennwort", "OAuth 2.0 im Systembrowser" };
        SetFields(_draft);

        _content.Children.Add(ComposeUi.Text("Konto und Anmeldung", 16, true));
        _content.Children.Add(Field("Anzeigename", _name, "So erscheint das Konto in der linken Seitenleiste."));
        _content.Children.Add(Field("E-Mail-Adresse", _email, original is null ? "Vollständige E-Mail-Adresse. Bekannte Anbieter werden lokal erkannt." :
            "Die Adresse bleibt mit Entwürfen und Favoriten verknüpft. Für eine andere Adresse richte ein separates Konto ein."));
        _content.Children.Add(Field("Anbieter", _provider, $"Lokal geprüfte Serverprofile, Stand {MailProviderCatalog.DataVersion}. Bei bewusst gewähltem Anbieter gilt dessen Vorgabe."));
        _content.Children.Add(Field("Anmeldeverfahren", _auth, "App-Kennwörter werden im Webkonto erstellt. OAuth verwendet den Standardbrowser."));
        _passwordFields.Children.Add(Field("Neues Kennwort oder App-Kennwort", _password, "Leer lassen, um unveränderte gespeicherte Zugangsdaten weiterzuverwenden."));
        _oauthFields.Children.Add(ComposeUi.Text("Outlook.com und Microsoft 365 benötigen eine registrierte öffentliche Desktop-Anwendung.", 12));
        _oauthFields.Children.Add(Field("Microsoft-Anwendungs-ID", _clientId, "Öffentliche Client-ID, kein Client-Secret."));
        var browser = ComposeUi.Button("OAuth-Anmeldung im Browser …", "Die ausgewählte Microsoft-Anmeldung nach deiner Bestätigung im Standardbrowser öffnen.");
        browser.Click += async (_, _) => await ObtainTokenAsync();
        _oauthFields.Children.Add(browser);
        _content.Children.Add(_passwordFields);
        _content.Children.Add(_oauthFields);
        _content.Children.Add(_providerHint);
        _content.Children.Add(_help);

        var advanced = new StackPanel { Margin = new(0, 5, 0, 0) };
        var options = new WrapPanel();
        options.Children.Add(ComposeUi.Button("Anbietervorgabe übernehmen", "Die dokumentierten Server des gewählten Anbieters eintragen.", () => ApplyProfile(SelectedProvider)));
        var discover = ComposeUi.Button("Online ermitteln …", "Nach ausdrücklicher Freigabe nur nach Servern für die E-Mail-Domain suchen.");
        discover.Click += async (_, _) => await DiscoverAsync();
        options.Children.Add(discover);
        advanced.Children.Add(options);
        advanced.Children.Add(Field("IMAP-Server", _imap, "Vollständiger DNS-Name des Posteingangsservers."));
        advanced.Children.Add(Field("IMAP-Port", _imapPort, "Port aus der offiziellen Anbieterhilfe."));
        advanced.Children.Add(Field("IMAP-Verschlüsselung", _imapTls, "TLS ab Verbindungsbeginn oder verpflichtendes STARTTLS."));
        advanced.Children.Add(Field("SMTP-Server", _smtp, "Vollständiger DNS-Name des Postausgangsservers."));
        advanced.Children.Add(Field("SMTP-Port", _smtpPort, "Port aus der offiziellen Anbieterhilfe."));
        advanced.Children.Add(Field("SMTP-Verschlüsselung", _smtpTls, "TLS ab Verbindungsbeginn oder verpflichtendes STARTTLS."));
        advanced.Children.Add(Field("IMAP-Anmeldename (optional)", _imapLogin, "Leer verwendet die vollständige E-Mail-Adresse."));
        advanced.Children.Add(Field("SMTP-Anmeldename (optional)", _smtpLogin, "Leer verwendet die vollständige E-Mail-Adresse."));
        _content.Children.Add(new Expander { Header = "Erweiterte Servereinstellungen", Content = advanced, IsExpanded = false,
            Margin = new(0, 7, 0, 0), ToolTip = "IMAP, SMTP und optionale Anmeldenamen einblenden." });
        if (original is null) _content.Children.Add(_saveWithoutLogin);

        _checkBoth = ComposeUi.Button("IMAP und SMTP prüfen", "Beide Server einzeln prüfen. Es werden keine Nachrichten gelesen, gesendet oder verändert.");
        _checkBoth.Click += async (_, _) => await CheckAsync([false, true]);
        _imapResult.Retry.Click += async (_, _) => await CheckAsync([false]);
        _smtpResult.Retry.Click += async (_, _) => await CheckAsync([true]);
        var right = new StackPanel();
        right.Children.Add(ComposeUi.Text("Verbindungsprüfung", 16, true));
        right.Children.Add(_checkBoth);
        right.Children.Add(_progress);
        right.Children.Add(_status);
        right.Children.Add(_imapResult);
        right.Children.Add(_smtpResult);
        var columns = new Grid { Margin = new(0, 8, 0, 8) };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star), MinWidth = 320 });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star), MinWidth = 320 });
        columns.Children.Add(Scroll(_content));
        var results = Scroll(right);
        results.Margin = new(12, 0, 0, 0);
        Grid.SetColumn(results, 1);
        columns.Children.Add(results);
        root.Children.Add(columns);
        Content = root;

        _email.TextChanged += (_, _) => { AutoProvider(); InvalidateChecks(); };
        _name.TextChanged += (_, _) => UpdateSave();
        _provider.SelectionChanged += (_, _) =>
        {
            if (_applying) return;
            _manualProvider = true;
            if (original is null && SelectedProvider is { } profile) ApplyProfile(profile);
            else { UpdateProviderHint(); InvalidateChecks(); }
        };
        foreach (var field in new[] { _imap, _imapPort, _smtp, _smtpPort, _imapLogin, _smtpLogin, _clientId })
            field.TextChanged += (_, _) => InvalidateChecks();
        foreach (var field in new[] { _auth, _imapTls, _smtpTls })
            field.SelectionChanged += (_, _) => { UpdateLoginFields(); InvalidateChecks(); };
        _password.PasswordChanged += (_, _) => InvalidateChecks();
        _saveWithoutLogin.Checked += (_, _) => UpdateSave();
        _saveWithoutLogin.Unchecked += (_, _) => UpdateSave();
        Closing += (_, args) =>
        {
            if (_work is not null) { _work.Cancel(); args.Cancel = true; }
        };
        Closed += (_, _) => { _password.Clear(); _newToken = null; };
        UpdateProviderHint();
        UpdateLoginFields();
        UpdateSave();
    }

    private MailProvider? SelectedProvider => MailProviderCatalog.Providers.FirstOrDefault(item => item.Name == _provider.SelectedItem as string);

    private void AutoProvider()
    {
        if (_original is not null || _manualProvider || _applying) return;
        try
        {
            var profile = MailProviderCatalog.Detect(_email.Text.Trim());
            if (profile is not null && (_automaticProvider != profile.Name || _imap.Text.Length == 0 && _smtp.Text.Length == 0))
            {
                _automaticProvider = profile.Name;
                ApplyProfile(profile);
            }
            else if (profile is null && _automaticProvider is not null)
            {
                _automaticProvider = null;
                _applying = true;
                try { SetFields(_draft); }
                finally { _applying = false; }
                UpdateProviderHint();
            }
        }
        catch (InvalidDataException) { }
    }

    private AccountConfig Identity()
    {
        var candidate = _draft.Copy();
        candidate.DisplayName = _name.Text.Trim();
        if (candidate.DisplayName.Length is 0 or > 120 || candidate.DisplayName.Any(char.IsControl))
            throw new InvalidDataException("Gib einen Anzeigenamen mit höchstens 120 Zeichen ein.");
        candidate.Email = AccountManagement.Address(_email.Text);
        if (_duplicate(candidate)) throw new InvalidDataException("Diese E-Mail-Adresse ist bereits eingerichtet.");
        return candidate;
    }

    private AccountConfig ReadSettings()
    {
        var candidate = Identity();
        candidate.Provider = SelectedProvider?.Name ?? (_original is not null && !_manualProvider ? _original.Provider : "Andere");
        candidate.ImapHost = AccountManagement.Host(_imap.Text);
        candidate.SmtpHost = AccountManagement.Host(_smtp.Text);
        if (!int.TryParse(_imapPort.Text, out var imap) || !int.TryParse(_smtpPort.Text, out var smtp) ||
            imap is < 1 or > 65535 || smtp is < 1 or > 65535)
            throw new InvalidDataException("IMAP- und SMTP-Ports müssen zwischen 1 und 65535 liegen.");
        candidate.ImapPort = imap;
        candidate.SmtpPort = smtp;
        candidate.ImapSecurity = (MailEncryption)_imapTls.SelectedIndex;
        candidate.SmtpSecurity = (MailEncryption)_smtpTls.SelectedIndex;
        candidate.Authentication = (AccountAuthentication)_auth.SelectedIndex;
        candidate.OAuthClientId = candidate.Authentication == AccountAuthentication.OAuth ? _clientId.Text.Trim() : "";
        candidate.ImapLogin = candidate.Authentication == AccountAuthentication.OAuth ? "" : _imapLogin.Text.Trim();
        candidate.SmtpLogin = candidate.Authentication == AccountAuthentication.OAuth ? "" : _smtpLogin.Text.Trim();
        AccountManagement.Validate(candidate);
        return candidate;
    }

    private void SetFields(AccountConfig account)
    {
        _provider.SelectedItem = MailProviderCatalog.Providers.Any(item => item.Name == account.Provider) ? account.Provider : "Eigener oder weiterer Anbieter";
        _imap.Text = account.ImapHost; _smtp.Text = account.SmtpHost;
        _imapPort.Text = account.ImapPort.ToString(); _smtpPort.Text = account.SmtpPort.ToString();
        _imapTls.SelectedIndex = (int)account.ImapSecurity; _smtpTls.SelectedIndex = (int)account.SmtpSecurity;
        _auth.SelectedIndex = (int)account.Authentication;
        _imapLogin.Text = account.ImapLogin; _smtpLogin.Text = account.SmtpLogin;
        _clientId.Text = account.OAuthClientId;
    }

    private void ApplyProfile(MailProvider? profile)
    {
        if (profile is null) { _status.Text = "Trage IMAP und SMTP in den erweiterten Servereinstellungen ein."; return; }
        var preset = _draft.Copy();
        try { preset.Email = AccountManagement.Address(_email.Text); }
        catch (InvalidDataException) { preset.Email = ""; }
        _applying = true;
        try { profile.Apply(preset); SetFields(preset); }
        finally { _applying = false; }
        UpdateProviderHint();
        UpdateLoginFields();
        InvalidateChecks();
    }

    private void UpdateProviderHint()
    {
        _help.Children.Clear();
        var profile = SelectedProvider;
        _providerHint.Text = profile?.Name is "GMX" or "WEB.DE"
            ? "Aktiviere POP3/IMAP im Webpostfach. Der Anbieter beschreibt für externe Programme ein eigenes App-Passwort. Erstelle es unter „Account verwalten → Login & Sicherheit → App-Passwörter verwalten“ und verwende es für IMAP und SMTP."
            : profile?.Authentication == AccountAuthentication.AppPassword ? "Der Anbieter sieht für diese Einrichtung ein App-Kennwort vor. Erstelle es in deinem Webkonto." : "";
        if (profile is null) return;
        var links = new WrapPanel();
        AddHelp(links, "Offizielle Serverdaten", profile.Source);
        if (profile.Name is "GMX" or "WEB.DE")
        {
            var official = profile.Name == "GMX" ? "https://hilfe.gmx.net" : "https://hilfe.web.de";
            AddHelp(links, "App-Kennwort erstellen", official + "/account/logindaten/app-passwort.html");
            AddHelp(links, "Hilfe zum IMAP-Empfang", official + "/pop-imap/kein-empfang-mailprogramm.html");
        }
        _help.Children.Add(links);
    }

    private void AddHelp(Panel panel, string label, string address) => panel.Children.Add(ComposeUi.Button(label,
        $"Offizielle Anbieterhilfe bewusst im Standardbrowser öffnen: {address}", () =>
        {
            try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            { _status.Text = "Die Anbieterhilfe konnte nicht im Standardbrowser geöffnet werden."; }
        }));

    private void UpdateLoginFields()
    {
        var oauth = _auth.SelectedIndex == (int)AccountAuthentication.OAuth;
        _passwordFields.Visibility = oauth ? Visibility.Collapsed : Visibility.Visible;
        _oauthFields.Visibility = oauth ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InvalidateChecks()
    {
        if (_applying) return;
        _testedImap = _testedSmtp = false;
        _newToken = null;
        _imapResult.Reset();
        _smtpResult.Reset();
        _status.Text = "";
        UpdateSave();
    }

    private async Task DiscoverAsync()
    {
        AccountConfig candidate;
        try { candidate = Identity(); }
        catch (InvalidDataException error) { _status.Text = error.Message; return; }
        var targets = AccountDiscovery.Addresses(candidate.Email);
        if (MessageBox.Show(this, $"Die Domains {targets[0].Host} und {targets[1].Host} erhalten gegebenenfalls HTTPS-Anfragen. Der DNS-Dienst erhält die Domain. Vollständige E-Mail-Adresse und Zugangsdaten werden nicht übermittelt. Abfrage starten?",
                "Server online ermitteln", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync("Ermittle die Server deiner Domain …", async token =>
        {
            var result = await AccountDiscovery.LookupAsync(candidate.Email, token) ?? await AccountDnsDiscovery.LookupAsync(candidate.Email, token);
            if (result is null) { _status.Text = "Keine eindeutigen verschlüsselten Server gefunden. Prüfe die Anbieterhilfe."; return; }
            _manualProvider = true;
            _applying = true;
            try
            {
                _provider.SelectedIndex = 0;
                _imap.Text = result.Imap.Host; _imapPort.Text = result.Imap.Port.ToString(); _imapTls.SelectedIndex = (int)result.Imap.Security;
                _smtp.Text = result.Smtp.Host; _smtpPort.Text = result.Smtp.Port.ToString(); _smtpTls.SelectedIndex = (int)result.Smtp.Security;
                _imapLogin.Text = result.Imap.Login; _smtpLogin.Text = result.Smtp.Login; _auth.SelectedIndex = 0;
            }
            finally { _applying = false; }
            UpdateProviderHint();
            InvalidateChecks();
            _status.Text = "Servervorschläge übernommen. Prüfe die Servernamen vor der Eingabe eines Kennworts.";
        });
    }

    private async Task ObtainTokenAsync()
    {
        AccountConfig candidate;
        try { candidate = ReadSettings(); }
        catch (Exception error) when (error is InvalidDataException or OAuthMailException) { _status.Text = error.Message; return; }
        if (MessageBox.Show(this, $"SaarOSS Mail öffnet den Systembrowser für {candidate.Provider}. Gib Zugangsdaten ausschließlich auf der offiziellen Microsoft-Seite ein. Fortfahren?",
                "OAuth-Anmeldung", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        InvalidateChecks();
        await RunAsync("Warte auf die Rückmeldung aus dem Systembrowser …", async token =>
        {
            _newToken = await _authorize(candidate, token);
            _status.Text = "OAuth-Freigabe empfangen. Prüfe jetzt IMAP und SMTP.";
        });
    }

    private async Task CheckAsync(bool[] endpoints)
    {
        AccountConfig candidate;
        try { candidate = ReadSettings(); }
        catch (Exception error) when (error is InvalidDataException or OAuthMailException) { _status.Text = error.Message; return; }
        var attempt = CaptureLogin();
        if (attempt is null && (_original is null || !AccountManagement.SameLogin(_original, candidate)))
        { _status.Text = "Gib ein Kennwort oder App-Kennwort ein oder melde das Konto zunächst im Browser an."; return; }
        foreach (var smtp in endpoints)
        {
            if (smtp) _testedSmtp = false; else _testedImap = false;
            (smtp ? _smtpResult : _imapResult).Reset();
        }
        await RunAsync("Prüfung läuft … Es werden keine Nachrichten übertragen.", async token =>
        {
            foreach (var smtp in endpoints)
            {
                var view = smtp ? _smtpResult : _imapResult;
                view.Working();
                try
                {
                    var report = await _check(candidate, smtp, attempt, token);
                    if (smtp) _testedSmtp = report.Authenticated == true; else _testedImap = report.Authenticated == true;
                    view.Show(report);
                    if (!smtp && report is { Reached: true, Tls: false, CertificateDetails: null } &&
                        candidate.ImapPort == 993 && candidate.Provider is "GMX" or "WEB.DE")
                        view.AddHint("Der Anbieter dokumentiert als Alternative Port 143 mit verpflichtendem STARTTLS. Prüfe vor einem Wechsel die offiziellen Serverdaten. Die Zertifikatsprüfung bleibt aktiv.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                { view.Reset("Prüfung abgebrochen."); throw; }
                catch (Exception error) { view.Reset(Explain(error)); }
            }
            _status.Text = _testedImap && _testedSmtp ? "Beide Anmeldungen bestätigt. Du kannst das Konto speichern." :
                "Prüfung beendet. Details und gezielte Wiederholung stehen beim jeweiligen Server.";
        });
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> action)
    {
        if (_work is not null) return;
        using var session = new CancellationTokenSource();
        _work = session;
        _status.Text = status;
        _progress.Visibility = _abortWork.Visibility = Visibility.Visible;
        _content.IsEnabled = false;
        UpdateSave();
        try { await action(session.Token); }
        catch (OperationCanceledException) { _status.Text = "Vorgang abgebrochen."; }
        catch (Exception error) { _status.Text = Explain(error); }
        finally
        {
            _work = null;
            _progress.Visibility = _abortWork.Visibility = Visibility.Collapsed;
            _content.IsEnabled = true;
            UpdateSave();
        }
    }

    private AccountLogin? CaptureLogin() => _auth.SelectedIndex == (int)AccountAuthentication.OAuth
        ? _newToken is null ? null : new(token: _newToken)
        : string.IsNullOrEmpty(_password.Password) ? null : new(password: _password.Password);

    private void UpdateSave()
    {
        var idle = _work is null;
        _checkBoth.IsEnabled = _imapResult.Retry.IsEnabled = _smtpResult.Retry.IsEnabled = idle;
        _save.IsEnabled = false;
        if (!idle) return;
        try
        {
            var candidate = ReadSettings();
            var hasLogin = _auth.SelectedIndex == (int)AccountAuthentication.OAuth ? _newToken is not null : _password.Password.Length != 0;
            _save.IsEnabled = _testedImap && _testedSmtp && hasLogin ||
                !hasLogin && _original is not null && AccountManagement.SameLogin(_original, candidate) ||
                _original is null && _saveWithoutLogin.IsChecked == true;
        }
        catch (Exception error) when (error is InvalidDataException or OAuthMailException) { }
    }

    private void Save()
    {
        if (!_save.IsEnabled) return;
        try
        {
            var candidate = ReadSettings();
            var login = _testedImap && _testedSmtp ? CaptureLogin() : null;
            candidate.Paused = candidate.Paused || _original is null && login is null;
            Result = candidate;
            Login = login;
            DialogResult = true;
        }
        catch (Exception error) { _status.Text = Explain(error); }
    }

    private static string Explain(Exception error) => error is InvalidDataException or OAuthMailException
        ? error.Message : UserMessageFormatter.ToGerman(error);

    private static ScrollViewer Scroll(Panel content) => new() { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new(0, 0, 5, 0) };

    internal static FrameworkElement Field(string label, Control field, string tooltip)
    {
        var row = new Grid { Margin = new(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new(146) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var caption = new Label { Target = field, Content = ComposeUi.Text(label, 12, true), VerticalAlignment = VerticalAlignment.Center, Padding = new(0, 3, 5, 3) };
        row.Children.Add(caption);
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        field.MinHeight = 28;
        field.ToolTip = tooltip;
        AutomationProperties.SetName(field, label);
        return row;
    }
}

