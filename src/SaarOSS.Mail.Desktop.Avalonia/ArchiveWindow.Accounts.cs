// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private async Task ManageAccountsAsync()
    {
        if (!_profileLoaded || _hasProfileFailure || _changingAccounts || _mailboxMutation is not null) return;
        _changingAccounts = true;
        _refresh?.Cancel();
        _liveReader?.Cancel();
        RefreshAvailability();
        var dialog = CreateDialog("SaarOSS Mail · Konten", 760);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = 500;
        dialog.CanResize = true;
        dialog.MinWidth = 570;
        dialog.MinHeight = 380;
        var list = new ListBox();
        Configure(list, "Eingerichtete E-Mail-Konten", "Ein Konto für Eigenschaften, Pause oder Reihenfolge auswählen.");
        var status = Text(DesktopProfile.KeyStoreStatus, 12, "Muted", wrap: true);
        var busy = false;
        AccountConfig? selected = null;
        AccountConfig? firstFetch = null;
        Button add = null!, edit = null!, pause = null!, up = null!, down = null!, remove = null!, keyring = null!, close = null!;
        add = Button("Konto hinzufügen …", "Ein E-Mail-Konto im getrennten Avalonia-Profil einrichten.",
            () => Run(async () => firstFetch = await OpenAccountEditorAsync(dialog, null)));
        edit = Button("Kontoeigenschaften …", "Das ausgewählte Konto bearbeiten und seine Server prüfen.",
            () => Run(async () => { if (selected is { } account) await OpenAccountEditorAsync(dialog, account); }));
        pause = Button("Pausieren", "Für dieses Konto neue Serververbindungen und automatische Abrufe sperren.", () => Run(async () =>
        {
            if (selected is not { } account) return;
            var changed = account.Copy();
            changed.Paused = !changed.Paused;
            await SaveAccountAsync(changed, null);
            status.Text = changed.Paused ? "Konto pausiert." : "Konto aktiviert.";
        }));
        up = Button("Nach oben", "Das ausgewählte Konto in der Reihenfolge nach oben verschieben.", () => MoveAccount(-1));
        down = Button("Nach unten", "Das ausgewählte Konto in der Reihenfolge nach unten verschieben.", () => MoveAccount(1));
        remove = Button("Konto entfernen …", "Das Konto aus Avalonia entfernen. Nachrichten auf dem Mailserver und Offline-Sicherungen bleiben erhalten.", () => Run(async () =>
        {
            if (selected is not { } account) return;
            var confirm = CreateDialog("SaarOSS Mail · Konto entfernen", 520);
            var approve = Button("Konto entfernen", "Ausgewähltes Konto und seinen getrennten Zugangseintrag entfernen.", () =>
            {
                confirm.Close(true);
                return Task.CompletedTask;
            });
            confirm.Content = DialogContent(Text($"Entferne „{account.DisplayName}“ aus Avalonia? Nachrichten auf dem Server und vorhandene Sicherungen bleiben erhalten.",
                wrap: true), Actions(Cancel(confirm), approve));
            if (!await confirm.ShowDialog<bool>(dialog)) return;
            var current = _liveAccounts;
            _liveAccounts = await Task.Run(() => _accountChanges.RemoveAsync(current, account.Id, _mailStore.SaveAccounts));
            ForgetLiveAccount(account.Id);
            status.Text = "Das Konto wurde aus Avalonia entfernt.";
        }));
        keyring = Button("Schlüsselspeicher prüfen", "Verfügbarkeit des geschützten Systemspeichers prüfen. Es werden keine Kennwörter gelesen.", () => Run(async () =>
        {
            await Task.Run(() => DesktopSecrets.CheckAvailability(_credentials));
            status.Text = OperatingSystem.IsWindows() ? "Windows verwendet den getrennten Anmeldeinformationsspeicher beim Speichern." :
                "Der lokale Secret Service und die Standardsammlung sind erreichbar und entsperrt.";
        }));
        close = Button("Schließen", "Die Kontenverwaltung schließen.", () => { dialog.Close(); return Task.CompletedTask; });
        close.IsCancel = true;
        add.Classes.Add("primary");
        dialog.Content = StackGrid("Auto,Auto,*,Auto,Auto", status, ComposeBar(add, keyring),
            ListWithHint(list, "Noch kein Konto eingerichtet", "Über „Konto hinzufügen“ kannst du die Verbindung zuerst prüfen."),
            ComposeBar(edit, pause, up, down, remove), Actions(close));
        ((Grid)dialog.Content).Margin = new Thickness(16);
        list.SelectionChanged += (_, _) =>
        {
            selected = (list.SelectedItem as TextBlock)?.Tag as AccountConfig;
            UpdateButtons();
        };
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        Populate(null);
        try { await dialog.ShowDialog(this); }
        finally
        {
            _changingAccounts = false;
            RenderNavigation();
            ApplyLiveRows();
            RefreshAvailability();
        }
        if (firstFetch is not null) await OpenLiveAccountAsync(firstFetch);

        void Populate(string? id)
        {
            var items = _liveAccounts.Select(account =>
            {
                var label = account.DisplayName + " · " + account.Email + (account.Paused ? " · pausiert" : "");
                var row = Text(label, 13);
                row.Tag = account;
                ToolTip.SetTip(row, label);
                return row;
            }).ToArray();
            list.ItemsSource = items;
            list.SelectedItem = items.FirstOrDefault(item => (item.Tag as AccountConfig)?.Id == id) ?? items.FirstOrDefault();
            UpdateButtons();
        }

        void UpdateButtons()
        {
            var index = selected is null ? -1 : Array.FindIndex(_liveAccounts, account => account.Id == selected.Id);
            add.IsEnabled = !busy && _liveAccounts.Length < AccountManagement.Limit;
            edit.IsEnabled = pause.IsEnabled = remove.IsEnabled = !busy && index >= 0;
            up.IsEnabled = !busy && index > 0;
            down.IsEnabled = !busy && index >= 0 && index < _liveAccounts.Length - 1;
            keyring.IsEnabled = close.IsEnabled = !busy;
            pause.Content = selected?.Paused == true ? "Aktivieren" : "Pausieren";
        }

        async Task Run(Func<Task> action)
        {
            if (busy) return;
            busy = true;
            var id = selected?.Id;
            UpdateButtons();
            try { await action(); }
            catch (Exception error) when (AccountOperationFailure(error)) { status.Text = AccountError(error); }
            finally { busy = false; Populate(id); }
            if (firstFetch is not null) dialog.Close();
        }

        Task MoveAccount(int change) => Run(async () =>
        {
            var index = Array.FindIndex(_liveAccounts, account => account.Id == selected?.Id);
            var destination = index + change;
            if (index < 0 || destination < 0 || destination >= _liveAccounts.Length) return;
            var copy = _liveAccounts.ToArray();
            (copy[index], copy[destination]) = (copy[destination], copy[index]);
            await Task.Run(() => _mailStore.SaveAccounts(copy));
            _liveAccounts = copy;
        });
    }

    private async Task EditAccountAsync(AccountConfig account)
    {
        if (_changingAccounts || _hasProfileFailure || _mailboxMutation is not null) return;
        _changingAccounts = true;
        _refresh?.Cancel();
        _liveReader?.Cancel();
        try { await OpenAccountEditorAsync(this, account); }
        finally
        {
            _changingAccounts = false;
            RenderNavigation();
            ApplyLiveRows();
            RefreshAvailability();
        }
    }

    private async Task SaveAccountAsync(AccountConfig edited, string? password)
    {
        var previous = _liveAccounts.FirstOrDefault(account => account.Id == edited.Id);
        var login = password is null ? null : new AccountLogin(password);
        var current = _liveAccounts;
        var cleanupWarning = false;
        _liveAccounts = await Task.Run(() =>
        {
            if (login is not null) DesktopSecrets.CheckAvailability(_credentials);
            return _accountChanges.SaveAsync(current, edited, login, _mailStore.SaveAccounts, () => cleanupWarning = true);
        });
        if (previous is null || password is not null || !AccountManagement.SameLogin(previous, edited))
            ForgetLiveAccount(edited.Id);
        else
            foreach (var row in _livePages.Where(pair => pair.Key.AccountId == edited.Id).SelectMany(pair => pair.Value.Rows))
            {
                row.AccountName = edited.DisplayName;
                row.AccountColor = edited.Color;
            }
        if (previous is null) _expandedLive.Add(edited.Id);
        _selectedAccountId = edited.Id;
        _lastAttempt[edited.Id] = DateTimeOffset.UtcNow;
        if (cleanupWarning) _activity.Text = "Die Änderung ist gespeichert. Ein alter geschützter Zugangseintrag wartet auf Bereinigung beim Neustart.";
    }

    private void ForgetLiveAccount(string id)
    {
        _liveFolders.Remove(id);
        _lastFetched.Remove(id);
        _liveErrors.Remove(id);
        foreach (var key in _livePages.Keys.Where(key => key.AccountId == id).ToArray()) _livePages.Remove(key);
        foreach (var key in _cachedFolders.Keys.Where(key => key.AccountId == id).ToArray()) _cachedFolders.Remove(key);
        foreach (var key in _unread.Keys.Where(key => key.AccountId == id).ToArray()) _unread.Remove(key);
        if (_liveFolder?.AccountId == id) { ResetLiveScope(); _liveFolder = null; }
        if (_selectedAccountId == id) _selectedAccountId = _liveAccounts.FirstOrDefault(account => !account.Paused)?.Id;
        if (!_liveAccounts.Any(account => account.Id == id))
        {
            _liveFavorites.RemoveWhere(key => key.AccountId == id);
            _expandedLive.Remove(id);
            _lastAttempt.Remove(id);
            TrySaveMailPreferences();
        }
    }

    private async Task<AccountConfig?> OpenAccountEditorAsync(Window owner, AccountConfig? previous)
    {
        var original = previous?.Copy() ?? new AccountConfig { RefreshMinutes = 0 };
        var dialog = CreateDialog(previous is null ? "SaarOSS Mail · Konto einrichten" : "SaarOSS Mail · Kontoeigenschaften", 660);
        var workArea = owner.Screens.ScreenFromWindow(owner)?.WorkingArea;
        dialog.MaxWidth = (workArea?.Width ?? 1300) / owner.RenderScaling;
        dialog.MinWidth = Math.Min(540, dialog.MaxWidth);
        dialog.MaxHeight = (workArea?.Height ?? 760) / owner.RenderScaling;
        dialog.CanResize = true;
        BindBrush(dialog, BackgroundProperty, "Canvas");
        BindBrush(dialog, ForegroundProperty, "Ink");
        var name = Entry("Name", original.DisplayName, 120, "Anzeigename des Kontos in SaarOSS Mail.");
        var email = Entry("E-Mail-Adresse", original.Email, 254, "Vollständige E-Mail-Adresse des Postfachs.");
        email.IsReadOnly = previous is not null;
        var password = Entry("Kennwort oder App-Kennwort", "", 1024, "Für einen Anmeldetest das Kennwort oder App-Kennwort eingeben. Ein leerer Wert verwendet beim Bearbeiten den gespeicherten Zugang.");
        password.PasswordChar = '●';
        password.IsUndoEnabled = false;
        var imap = Entry("IMAP-Server", original.ImapHost, 253, "Servername für eingehende Nachrichten.");
        var smtp = Entry("SMTP-Server", original.SmtpHost, 253, "Servername für die optionale SMTP-Prüfung ohne Versand.");
        var imapLogin = Entry("IMAP-Anmeldename", original.ImapLogin, 254, "Optionaler Name. Leer verwendet die E-Mail-Adresse.");
        var smtpLogin = Entry("SMTP-Anmeldename", original.SmtpLogin, 254, "Optionaler Name. Leer verwendet die E-Mail-Adresse.");
        var imapPort = Number("IMAP-Port", original.ImapPort);
        var smtpPort = Number("SMTP-Port", original.SmtpPort);
        var imapTls = Choice("IMAP-Verschlüsselung", ["TLS ab Beginn", "STARTTLS erforderlich"], (int)original.ImapSecurity);
        var smtpTls = Choice("SMTP-Verschlüsselung", ["TLS ab Beginn", "STARTTLS erforderlich"], (int)original.SmtpSecurity);
        var providers = MailProviderCatalog.Providers.ToArray();
        var provider = Choice("E-Mail-Anbieter", ["Anderer Anbieter", .. providers.Select(item => item.Name)], Array.FindIndex(providers, item => item.Name == original.Provider) + 1);
        var auth = Choice("Anmeldeart", ["Kennwort", "App-Kennwort", "OAuth 2.0 erforderlich · noch nicht portiert"], (int)original.Authentication);
        var colors = AccountManagement.Colors.ToArray();
        var color = Choice("Kontenfarbe", colors.Select(pair => pair.Value).ToArray(), Math.Max(0, Array.FindIndex(colors, pair => pair.Key == original.Color)));
        var periods = AccountManagement.RefreshChoices;
        var interval = Choice("Abrufintervall", periods.Select(value => value <= 0 ? value == 0 ? "Aus" : DefaultRefreshMinutes == 0 ? "Standard (aus)" : $"Standard ({DefaultRefreshMinutes} min)" : $"{value} min").ToArray(),
            Math.Max(0, Array.IndexOf(periods, original.RefreshMinutes)));
        var networkStatus = Text("", 13, "Info", wrap: true, weight: FontWeight.SemiBold);
        var providerStatus = Text("", 13, weight: FontWeight.SemiBold, wrap: true);
        var hint = Text("", 12, "Muted", wrap: true);
        var progress = new ProgressBar { IsIndeterminate = true, IsVisible = false, Height = 4 };
        Configure(progress, "Verbindungsprüfung läuft", "Die aktuelle Mailserververbindung wird geprüft.");
        var message = Text(previous is null ? "" : AccountProperties(previous), 12, "Muted", wrap: true);
        message.IsVisible = !string.IsNullOrEmpty(message.Text);
        message.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBlock.TextProperty) message.IsVisible = !string.IsNullOrEmpty(message.Text);
        };
        var imapStatus = Text("○ IMAP · Noch ungeprüft", 13, wrap: true);
        var smtpStatus = Text("○ SMTP (optional) · Noch ungeprüft", 13, wrap: true);
        ConnectionCheck? imapResult = null, smtpResult = null;
        Button imapException = null!, smtpException = null!, openDiagnosis = null!, copyDiagnosis = null!;
        Expander details = null!;
        CancellationTokenSource? checking = null;
        (AccountConfig Account, string Password)? verified = null;
        var writing = false;
        var guided = false;
        AccountConfig? firstFetch = null;
        var certificateFailures = new HashSet<(bool Smtp, string Host, int Port, MailEncryption Encryption)>();
        Action updateResults = () => { };
        Expander settings = null!;
        Button setup = null!, helpPassword = null!;
        var automaticProvider = previous is null;
        var customEndpoints = previous is not null;
        var applyingProvider = false;
        var smtpOptional = new CheckBox { Content = "SMTP zusätzlich prüfen", IsVisible = previous is null };
        Configure(smtpOptional, "SMTP zusätzlich prüfen", "Optional den Postausgang prüfen. Die Prüfung sendet keine Nachricht.");
        var controls = new Control[] { name, email, password, imap, smtp, imapLogin, smtpLogin, imapPort, smtpPort, imapTls, smtpTls, provider, auth, color, interval, smtpOptional };
        Button togglePassword = null!;
        togglePassword = Button("Kennwort anzeigen", "Das eingegebene Kennwort sichtbar machen.", () =>
        {
            password.RevealPassword = !password.RevealPassword;
            var label = password.RevealPassword ? "Kennwort verbergen" : "Kennwort anzeigen";
            togglePassword.Content = label;
            Configure(togglePassword, label, password.RevealPassword ? "Das eingegebene Kennwort wieder verdecken." : "Das eingegebene Kennwort sichtbar machen.");
            return Task.CompletedTask;
        });
        var cancelTest = Button("Prüfung abbrechen", "Eine laufende DNS-, TLS- oder Anmeldeprüfung abbrechen.", () => { checking?.Cancel(); return Task.CompletedTask; });
        Button check = null!, checkImap = null!, checkSmtp = null!, online = null!, alternateImap = null!, help = null!, close = null!, save = null!;
        check = Button("IMAP und SMTP prüfen", "Beide Server getrennt prüfen. Es werden keine Nachrichten versendet.", () => StartEndpointCheckAsync(true, true));
        check.Classes.Add("primary");
        checkImap = Button("Nur IMAP prüfen", "Die erforderliche IMAP-Anmeldung gezielt prüfen.", () => StartEndpointCheckAsync(true, false));
        checkSmtp = Button("Nur SMTP prüfen", "Nur die optionale SMTP-Anmeldung ohne Nachrichtenversand prüfen.", () => StartEndpointCheckAsync(false, true));
        online = Button("Online gehen und Verbindung prüfen", "Zustimmung zum Online-Modus abfragen und danach nur IMAP prüfen.", () => StartEndpointCheckAsync(true, false));
        alternateImap = Button("IMAP 143 mit STARTTLS prüfen …", "Den vom Anbieter dokumentierten Anschluss ausdrücklich auswählen und vollständig prüfen.", StartAlternativeImapAsync);
        online.Classes.Add("primary");
        help = Button("Offizielle Anbieterhilfe", "Die offizielle HTTPS-Anleitung des ausgewählten Anbieters im Browser öffnen.",
            () => ShowHelp(SelectedProvider()?.Source));
        close = Cancel(dialog);
        save = Button("Konto speichern", "Diese Zuordnung nach bestätigter Prüfung im getrennten Avalonia-Profil speichern.", () => SaveAsync());
        setup = Button("Konto einrichten", "Kontodaten prüfen und nach deiner Zustimmung geschützt speichern.", SetupAccountAsync);
        setup.Classes.Add("primary");
        helpPassword = Button("App-Kennwort anlegen …", "Die offizielle Anleitung ohne Kontodaten im Browser öffnen.",
            () => ShowHelp(AccountSetupPolicy.AppPasswordHelp(SelectedProvider())));
        imapException = Button("IMAP-Sitzungsausnahme …", "Den ungeklärten Sperrstatus besprechen und bei Bedarf ausdrücklich nur für diese Sitzung bestätigen.", () => ApproveCertificateAsync(false));
        smtpException = Button("SMTP-Sitzungsausnahme …", "Den ungeklärten Sperrstatus für SMTP getrennt prüfen und gegebenenfalls ausdrücklich bestätigen.", () => ApproveCertificateAsync(true));
        openDiagnosis = Button("Vollständige Diagnose öffnen …", "Die vollständigen IMAP- und SMTP-Ergebnisse mit getrennten Bildlaufbereichen öffnen.", OpenDiagnosisAsync);
        copyDiagnosis = Button("Diagnosebericht kopieren", "Nur die technischen Statusangaben kopieren. Kontodaten und Zertifikatsidentitäten werden ausgeblendet.", () => CopyDiagnosisAsync(dialog));
        openDiagnosis.Margin = new Thickness(0, 0, 6, 3);
        copyDiagnosis.Margin = new Thickness(0, 0, 6, 3);
        details = Section("Technische Verbindungsdetails", new WrapPanel { Children = { openDiagnosis, copyDiagnosis } });
        details.IsExpanded = false;
        provider.SelectionChanged += (_, _) =>
        {
            if (applyingProvider) return;
            automaticProvider = false;
            customEndpoints = provider.SelectedIndex <= 0;
            if (!customEndpoints) ApplyProvider(providers[provider.SelectedIndex - 1]);
            Invalidate(true);
        };
        email.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty) DetectProvider();
        };
        Control[] serverInputs = [imap, smtp, imapLogin, smtpLogin, imapPort, smtpPort, imapTls, smtpTls, auth];
        foreach (var input in controls)
        {
            void Changed()
            {
                if (applyingProvider) return;
                if (serverInputs.Contains(input))
                {
                    automaticProvider = false;
                    customEndpoints = true;
                }
                Invalidate(ReferenceEquals(input, password) || ReferenceEquals(input, email) || serverInputs.Contains(input));
            }
            if (input is TextBox entry) entry.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.TextProperty) Changed();
            };
            if (input is ComboBox drop && !ReferenceEquals(drop, provider)) drop.SelectionChanged += (_, _) => Changed();
            if (input is NumericUpDown numeric) numeric.ValueChanged += (_, _) => Changed();
        }

        using var brand = AssetLoader.Open(BrandAsset(".png"));
        using var bitmap = new Bitmap(brand);
        var logo = new Image { Width = 36, Height = 36, Source = bitmap, Margin = new Thickness(0, 0, 9, 0) };
        var heading = new DockPanel
        {
            Children = { logo, new StackPanel { Children = { Text("SaarOSS Mail", 19, weight: FontWeight.SemiBold), Text(previous is null ? "Konto einrichten" : "Kontoeigenschaften", 12, "Muted") } } }
        };
        DockPanel.SetDock(logo, Dock.Left);
        var passwordRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, Children = { password, togglePassword } };
        Grid.SetColumn(togglePassword, 1);
        var checks = new WrapPanel { Children = { online, check, checkImap, checkSmtp, alternateImap, help } };
        if (previous is null) checks.Children.Add(save);
        foreach (var child in checks.Children) child.Margin = new Thickness(0, 0, 6, 3);
        settings = Section("Erweiterte Servereinstellungen", new StackPanel
        {
            Spacing = 6,
            Children = { Pair(Labeled("Anbieter", provider), Labeled("Anmeldeart", auth)),
                Pair(Labeled("IMAP-Server", imap), Labeled("SMTP-Server", smtp)),
                Pair(Labeled("IMAP-Port", imapPort), Labeled("SMTP-Port", smtpPort)),
                Pair(imapTls, smtpTls), Pair(Labeled("IMAP-Anmeldename", imapLogin), Labeled("SMTP-Anmeldename", smtpLogin)),
                Pair(Labeled("Kontenfarbe", color), Labeled("Abrufintervall", interval)), checks }
        });
        settings.IsExpanded = false;
        var results = Panel(new StackPanel { Spacing = 4, Children = { imapStatus, imapException, smtpStatus, smtpException, details } });
        results.IsVisible = false;
        updateResults = () => results.IsVisible = imapResult is not null || smtpResult is not null || checking is not null;
        var inputs = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 7,
                Children = { Panel(networkStatus, "InfoFill"), Pair(Labeled("Name", name), Labeled("E-Mail-Adresse", email)),
                    Labeled("Kennwort oder App-Kennwort", passwordRow), providerStatus, hint, helpPassword, smtpOptional, settings, progress,
                    cancelTest, results, message }
            }
        };
        dialog.Content = StackGrid("Auto,*,Auto", heading, inputs, Actions(close, previous is null ? setup : save));
        ((Grid)dialog.Content).Margin = new Thickness(14);
        dialog.Closing += (_, e) =>
        {
            if (writing || checking is not null) { checking?.Cancel(); e.Cancel = true; }
        };
        UpdateButtons();
        try { await dialog.ShowDialog(owner); }
        finally { verified = null; password.RevealPassword = false; password.Clear(); }
        return firstFetch;

        void ApplyProvider(MailProvider? suggestion)
        {
            var suggested = AccountSetupPolicy.Defaults(suggestion, email.Text?.Trim() ?? "");
            var wasApplying = applyingProvider;
            applyingProvider = true;
            imap.Text = suggested.ImapHost;
            smtp.Text = suggested.SmtpHost;
            imapPort.Value = suggested.ImapPort;
            smtpPort.Value = suggested.SmtpPort;
            imapTls.SelectedIndex = (int)suggested.ImapSecurity;
            smtpTls.SelectedIndex = (int)suggested.SmtpSecurity;
            auth.SelectedIndex = (int)suggested.Authentication;
            imapLogin.Text = suggested.ImapLogin;
            smtpLogin.Text = suggested.SmtpLogin;
            applyingProvider = wasApplying;
        }

        void DetectProvider()
        {
            if (!automaticProvider) return;
            MailProvider? match;
            try { match = MailProviderCatalog.Detect(email.Text?.Trim() ?? ""); }
            catch (InvalidDataException) { return; }
            var choice = Array.IndexOf(providers, match) + 1;
            if (choice == 0 && provider.SelectedIndex == 0) return;
            applyingProvider = true;
            provider.SelectedIndex = choice;
            ApplyProvider(match);
            applyingProvider = false;
        }

        AccountConfig CandidateMetadata()
        {
            var account = original.Copy();
            account.DisplayName = name.Text?.Trim() ?? "";
            account.Email = email.Text?.Trim() ?? "";
            account.Provider = provider.SelectedIndex > 0 ? providers[provider.SelectedIndex - 1].Name : "Andere";
            account.ImapHost = imap.Text ?? "";
            account.SmtpHost = smtp.Text ?? "";
            account.ImapPort = (int)(imapPort.Value ?? 993);
            account.SmtpPort = (int)(smtpPort.Value ?? 587);
            account.ImapSecurity = (MailEncryption)imapTls.SelectedIndex;
            account.SmtpSecurity = (MailEncryption)smtpTls.SelectedIndex;
            account.Authentication = (AccountAuthentication)auth.SelectedIndex;
            account.ImapLogin = imapLogin.Text?.Trim() ?? "";
            account.SmtpLogin = smtpLogin.Text?.Trim() ?? "";
            account.Color = colors[Math.Max(0, color.SelectedIndex)].Key;
            account.RefreshMinutes = periods[Math.Max(0, interval.SelectedIndex)];
            return account;
        }

        bool OauthOnly() => auth.SelectedIndex == (int)AccountAuthentication.OAuth ||
            provider.SelectedIndex > 0 && providers[provider.SelectedIndex - 1].Authentication == AccountAuthentication.OAuth;

        void Invalidate(bool loginChanged)
        {
            if (writing || checking is not null) return;
            if (loginChanged)
            {
                verified = null;
                if (details.IsVisible)
                {
                    imapStatus.Text = "○ IMAP · Eingaben geändert";
                    smtpStatus.Text = "○ SMTP (optional) · Eingaben geändert";
                    imapResult = smtpResult = null;
                    details.IsExpanded = false;
                    message.Text = "Geänderte Verbindungsdaten vor dem Speichern erneut prüfen.";
                }
            }
            UpdateButtons();
        }

        string? CheckBlocker()
        {
            if (writing || checking is not null) return "Warte, bis der laufende Vorgang abgeschlossen ist.";
            if (!CanChangeNetworkMode) return "Mailserverzugriff gesperrt. Schließe eine geöffnete Offline-Sicherung oder prüfe das Avalonia-Profil.";
            if (OauthOnly() && !string.IsNullOrEmpty(password.Text)) return "Entferne das Kennwort aus dem Eingabefeld, um bei diesem OAuth-Anbieter nur TLS zu prüfen.";
            return null;
        }

        void UpdateButtons()
        {
            var busy = writing || checking is not null || guided;
            foreach (var control in controls) control.IsEnabled = !busy;
            togglePassword.IsEnabled = !busy;
            close.IsEnabled = !busy;
            progress.IsVisible = writing || checking is not null;
            cancelTest.IsVisible = checking is not null;
            updateResults();
            details.IsVisible = imapResult is not null || smtpResult is not null;
            openDiagnosis.IsEnabled = copyDiagnosis.IsEnabled = !busy;
            imapException.IsVisible = imapResult?.CertificateDetails is { } incomingEvidence && SessionTlsApprovals.CanConfirm(incomingEvidence);
            smtpException.IsVisible = smtpResult?.CertificateDetails is { } outgoingEvidence && SessionTlsApprovals.CanConfirm(outgoingEvidence);
            imapException.IsEnabled = smtpException.IsEnabled = !busy && CanConnect;
            var plain = password.Text ?? "";
            var canUseSaved = previous is not null && AccountManagement.SameLogin(previous, CandidateMetadata()) && plain.Length == 0;
            var blocker = guided ? "Die automatische Einrichtung läuft." : CheckBlocker();
            var onlineHelp = "Nach deiner Zustimmung für Avalonia online gehen und nur IMAP prüfen.";
            online.IsVisible = _mailPreferences.Offline;
            UpdateAction(online, onlineHelp, blocker);
            UpdateAction(check, "Beide Server getrennt prüfen. Es werden keine Nachrichten versendet.", blocker);
            UpdateAction(checkImap, "Nur IMAP prüfen, etwa um die Anmeldung gezielt erneut zu testen.", blocker);
            UpdateAction(checkSmtp, "Nur SMTP prüfen. Es wird keine Nachricht versendet.", blocker);
            alternateImap.IsVisible = AccountSetupPolicy.DocumentedImapAlternative(SelectedProvider(), CandidateMetadata()) is not null;
            UpdateAction(alternateImap, "Port 143 nur mit verpflichtendem STARTTLS neu prüfen.", blocker);
            UpdateAction(cancelTest, "Die laufende Prüfung abbrechen.", checking is null ? "Es läuft keine Verbindungsprüfung." : null);
            UpdateAction(help, "Die offizielle Anleitung im Browser öffnen.", busy ? blocker :
                provider.SelectedIndex <= 0 ? "Für den gewählten Anbieter ist keine Anleitung hinterlegt." : null);
            UpdateAction(save, "Das Konto im getrennten Avalonia-Profil speichern.", busy ? blocker : OauthOnly() ?
                "Für dieses Konto ist eine OAuth-Einrichtung erforderlich." : canUseSaved || verified is not null ?
                    null : "Gib ein Kennwort ein und bestätige die IMAP-Anmeldung vor dem Speichern.");
            helpPassword.IsVisible = AccountSetupPolicy.AppPasswordHelp(SelectedProvider()) is not null;
            UpdateAction(helpPassword, "Die offizielle Anleitung ohne Kontodaten im Browser öffnen.", busy ? blocker : null);
            UpdateAction(setup, "Server und Anmeldung prüfen und das Konto nach deiner Bestätigung speichern.",
                blocker ?? (OauthOnly() ? "Dieser Anbieter setzt eine OAuth-Anmeldung voraus. Diese steht in der bisherigen Windows-Ausgabe zur Verfügung." : null));
            networkStatus.Text = CanConnect ? "● Online · Verschlüsselte Serverprüfung möglich" :
                _mailPreferences.Offline ? "○ Manuell offline · Mailserverzugriff gesperrt" : "○ Offline · Mailserverzugriff für diese Ansicht gesperrt";
            providerStatus.Text = provider.SelectedIndex <= 0 ? "Anbieter: manuelle Einrichtung" :
                $"{(automaticProvider ? "Erkannter Anbieter" : "Anbieter")}: {providers[provider.SelectedIndex - 1].Name}";
            hint.Text = OauthOnly() ? "Dieser Anbieter verlangt OAuth 2.0. Avalonia kann hier TLS ohne Zugangsdaten prüfen. Die bestehende WPF-Ausgabe bietet die OAuth-Einrichtung." :
                auth.SelectedIndex == (int)AccountAuthentication.AppPassword
                    ? AccountSetupPolicy.AppPasswordHelp(SelectedProvider()) is not null
                        ? "Aktiviere IMAP im Postfach. Verwende ein eigenes App-Kennwort aus den Sicherheitseinstellungen deines Anbieters. Es ist insbesondere bei der Zwei-Faktor-Anmeldung erforderlich und lässt sich separat widerrufen."
                        : "Für dieses Programm kann ein separates App-Kennwort erforderlich sein. Prüfe die Anleitung deines Anbieters."
                    : "Server und Anmeldeart kannst du bei Bedarf unter „Erweiterte Servereinstellungen“ ändern.";
        }

        static void UpdateAction(Button button, string helpText, string? blocker)
        {
            button.IsEnabled = blocker is null;
            Configure(button, (string)button.Content!, blocker ?? helpText);
        }

        async Task StartEndpointCheckAsync(bool incoming, bool outgoing)
        {
            if (CheckBlocker() is not null || !TryPrepareConnection(out _) || !await EnsureOnlineAsync(incoming, outgoing)) return;
            await CheckEndpointsAsync(incoming, outgoing);
        }

        async Task<bool> EnsureOnlineAsync(bool incoming, bool outgoing)
        {
            if (CanConnect) return true;
            if (!_mailPreferences.Offline || !CanChangeNetworkMode) return false;
            var confirm = CreateDialog("SaarOSS Mail · Online-Wechsel bestätigen", 475);
            BindBrush(confirm, BackgroundProperty, "Canvas");
            BindBrush(confirm, ForegroundProperty, "Ink");
            var stayOffline = Button("Offline bleiben", "Die Prüfung abbrechen und alle Eingaben behalten.", () =>
            {
                confirm.Close(false);
                return Task.CompletedTask;
            });
            stayOffline.IsCancel = stayOffline.IsDefault = true;
            var scope = incoming && outgoing ? "die eingestellten IMAP- und SMTP-Server" : incoming ? "den eingestellten IMAP-Server" : "den eingestellten SMTP-Server";
            var approve = Button("Online gehen und prüfen", "Online gehen und " + scope + " prüfen.", () =>
            {
                confirm.Close(true);
                return Task.CompletedTask;
            });
            approve.Classes.Add("primary");
            confirm.Content = DialogContent(
                Text($"Avalonia wechselt in den Online-Modus und prüft {scope}. Eine Anmeldung erfolgt erst nach bestätigter TLS- und Zertifikatsprüfung. Es werden keine Nachrichten versendet. Der Online-Modus bleibt anschließend aktiv.", wrap: true),
                Actions(stayOffline, approve));
            if (!await confirm.ShowDialog<bool>(dialog))
            {
                message.Text = "Online-Wechsel abgelehnt. Alle Eingaben bleiben erhalten.";
                return false;
            }
            var changed = TrySetOffline(false);
            UpdateButtons();
            return changed;
        }

        bool TryPrepareConnection(out AccountConfig account)
        {
            account = CandidateMetadata();
            try
            {
                if (!OauthOnly()) AccountManagement.Validate(account);
                else
                {
                    account.Email = AccountManagement.Address(account.Email);
                    account.ImapHost = AccountManagement.Host(account.ImapHost);
                    account.SmtpHost = AccountManagement.Host(account.SmtpHost);
                }
                AccountSetupPolicy.RequireSecureImapPort(account);
                if (AccountManagement.Duplicate(account, _liveAccounts))
                    throw new InvalidDataException("Diese E-Mail-Adresse ist bereits eingerichtet.");
                return true;
            }
            catch (InvalidDataException error)
            {
                message.Text = error.Message;
                if (string.IsNullOrWhiteSpace(account.ImapHost) || string.IsNullOrWhiteSpace(account.SmtpHost)) settings.IsExpanded = true;
                return false;
            }
        }

        async Task<bool> CheckEndpointsAsync(bool incoming, bool outgoing)
        {
            if (!CanConnect || CheckBlocker() is not null || !TryPrepareConnection(out var account)) return false;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token);
            checking = request;
            if (incoming)
            {
                verified = null;
                imapResult = null;
                imapStatus.Text = "… IMAP · Vorbereitung";
            }
            if (outgoing)
            {
                smtpResult = null;
                smtpStatus.Text = "… SMTP (optional) · Vorbereitung";
            }
            UpdateButtons();
            try
            {
                var entered = password.Text ?? "";
                string? secret = OauthOnly() || entered.Length == 0 ? null : entered;
                var useStoredLogin = !OauthOnly() && entered.Length == 0 && previous is not null && AccountManagement.SameLogin(previous, account);
                request.Token.ThrowIfCancellationRequested();

                message.Text = "DNS, TLS und Anmeldung werden getrennt geprüft. Es werden keine Nachrichten versendet.";
                if (incoming) await Probe(false, imapStatus);
                if (outgoing) await Probe(true, smtpStatus);
                message.Text = verified is not null
                    ? imapResult?.TemporaryCertificateApproval == true
                        ? "IMAP-Anmeldung mit Sitzungsausnahme bestätigt. Du kannst das Konto speichern. Die Ausnahme endet beim Programmende."
                        : "IMAP-Anmeldung bestätigt. Du kannst das Konto speichern. SMTP ist für den Abruf optional."
                    : "Verbindungsprüfung abgeschlossen. Die Ergebnisse stehen oben.";

                async Task Probe(bool isSmtp, TextBlock status)
                {
                    var protocol = isSmtp ? "SMTP (optional)" : "IMAP";
                    status.Text = $"… {protocol} · Wird geprüft";
                    try
                    {
                        var result = await _transport.CheckAsync(account, isSmtp, secret, request.Token, useStoredLogin,
                            CertificatePromptFor(dialog, account.Email));
                        if (isSmtp) smtpResult = result;
                        else imapResult = result;
                        if (result.Certificate == false) certificateFailures.Add(Endpoint(account, isSmtp));
                        status.Text = ConnectionStatus(protocol, result);
                        if (!isSmtp && result.Authenticated == true && result.Tls == true && result.Certificate == true && entered.Length > 0)
                            verified = (account, entered);
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested)
                    {
                        status.Text = $"○ {protocol} · Abgebrochen";
                        throw;
                    }
                    catch (Exception error) when (AccountOperationFailure(error))
                    {
                        status.Text = $"! {protocol} · Prüfung fehlgeschlagen";
                        message.Text = AccountError(error);
                    }
                }
                return true;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (incoming && imapStatus.Text == "… IMAP · Vorbereitung") imapStatus.Text = "○ IMAP · Abgebrochen";
                if (outgoing && smtpStatus.Text == "… SMTP (optional) · Vorbereitung") smtpStatus.Text = "○ SMTP (optional) · Abgebrochen";
                message.Text = verified is not null
                    ? "Die laufende Prüfung wurde abgebrochen. Die bereits bestätigte IMAP-Anmeldung bleibt gültig."
                    : "Die Prüfung wurde abgebrochen.";
                return false;
            }
            catch (Exception error) when (AccountOperationFailure(error))
            {
                if (incoming) imapStatus.Text = "! IMAP · Prüfung konnte nicht starten";
                if (outgoing) smtpStatus.Text = "! SMTP (optional) · Prüfung konnte nicht starten";
                message.Text = AccountError(error);
                return false;
            }
            finally { checking = null; UpdateButtons(); }
        }

        ConnectionCheck? LastResult(bool isSmtp) => isSmtp ? smtpResult : imapResult;

        Task ApproveCertificateAsync(bool isSmtp) => CheckEndpointsAsync(!isSmtp, isSmtp);

        async Task SetupAccountAsync()
        {
            if (guided || CheckBlocker() is not null || OauthOnly()) return;
            if (string.IsNullOrEmpty(password.Text))
            {
                message.Text = "Gib ein Kennwort oder App-Kennwort für dieses Postfach ein.";
                return;
            }
            if (!TryPrepareConnection(out _)) return;
            guided = true;
            UpdateButtons();
            try
            {
                var testSmtp = smtpOptional.IsChecked == true;
                if (!await EnsureOnlineAsync(incoming: true, outgoing: testSmtp)) return;
                if (!await CheckWithHelpAsync(false)) return;
                if (verified is null)
                {
                    if (imapResult?.Authenticated == false)
                        message.Text = "Die IMAP-Anmeldung wurde abgelehnt. Prüfe Kennwort oder App-Kennwort und die IMAP-Freigabe in der Anbieterhilfe.";
                    return;
                }
                if (testSmtp && !await CheckWithHelpAsync(true)) return;
                await ConfirmSetupAsync();
            }
            finally
            {
                guided = false;
                UpdateButtons();
            }
        }

        async Task<bool> CheckWithHelpAsync(bool isSmtp)
        {
            if (!await CheckEndpointsAsync(!isSmtp, isSmtp)) return false;
            if (LastResult(isSmtp) is not { } result) return true;
            if (customEndpoints || !TryPrepareConnection(out var account) ||
                certificateFailures.Contains(Endpoint(account, isSmtp)) ||
                AccountSetupPolicy.Alternative(SelectedProvider(), account, isSmtp, result) is not { } alternative)
                return true;

            return await SelectAndCheckAlternativeAsync(account, isSmtp, alternative);
        }

        async Task StartAlternativeImapAsync()
        {
            if (CheckBlocker() is not null || !TryPrepareConnection(out var account) ||
                AccountSetupPolicy.DocumentedImapAlternative(SelectedProvider(), account) is not { } alternative) return;
            await SelectAndCheckAlternativeAsync(account, false, alternative);
        }

        async Task<bool> SelectAndCheckAlternativeAsync(AccountConfig account, bool isSmtp, (int Port, MailEncryption Encryption) alternative)
        {
            var host = isSmtp ? account.SmtpHost : account.ImapHost;
            var port = isSmtp ? account.SmtpPort : account.ImapPort;
            var encryption = isSmtp ? account.SmtpSecurity : account.ImapSecurity;
            var protocol = isSmtp ? "SMTP" : "IMAP";
            var confirmation = CreateDialog("SaarOSS Mail · Alternative Verbindung prüfen", 545);
            BindBrush(confirmation, BackgroundProperty, "Canvas");
            BindBrush(confirmation, ForegroundProperty, "Ink");
            var skip = Cancel(confirmation);
            skip.IsDefault = true;
            var tryAlternative = Button("Alternative prüfen", "Den angezeigten Port und das TLS-Verfahren übernehmen und den Server vollständig neu prüfen.", () =>
            {
                confirmation.Close(true);
                return Task.CompletedTask;
            });
            confirmation.Content = DialogContent(
                Text($"Der Anbieter dokumentiert diese verschlüsselte Alternative für {protocol}. Die bisherige Verbindung wird dadurch nicht freigegeben.\n\n" +
                    $"Bisher: {host}:{port} · {EncryptionLabel(encryption)}\n" +
                    $"Vorschlag: {host}:{alternative.Port} · {EncryptionLabel(alternative.Encryption)}\n\nDie Anmeldung erfolgt erst nach der neuen TLS- und Zertifikatsprüfung.", wrap: true),
                Actions(skip, tryAlternative));
            if (!await confirmation.ShowDialog<bool>(dialog)) return true;
            if (!await EnsureOnlineAsync(!isSmtp, isSmtp)) return true;

            applyingProvider = true;
            try
            {
                (isSmtp ? smtpPort : imapPort).Value = alternative.Port;
                (isSmtp ? smtpTls : imapTls).SelectedIndex = (int)alternative.Encryption;
            }
            finally { applyingProvider = false; }
            return await CheckEndpointsAsync(!isSmtp, isSmtp);
        }

        async Task ConfirmSetupAsync()
        {
            var confirm = CreateDialog("SaarOSS Mail · Konto speichern", 535);
            BindBrush(confirm, BackgroundProperty, "Canvas");
            BindBrush(confirm, ForegroundProperty, "Ink");
            var fetch = new CheckBox { Content = "Jetzt erste Nachrichten abrufen" };
            Configure(fetch, "Jetzt erste Nachrichten abrufen", "Nach erfolgreichem Speichern Ordner und erste Nachrichten des neuen Kontos lesend abrufen.");
            var saveNow = Button("Konto speichern", "Konto und Zugang geschützt speichern. Ein Abruf startet nur mit gesetztem Häkchen.", () =>
            {
                confirm.Close(true);
                return Task.CompletedTask;
            });
            saveNow.Classes.Add("primary");
            var smtpNote = smtpResult is null ? "○ SMTP (optional) · Nicht geprüft. Prüfe den Postausgang vor dem ersten Versand." : ConnectionStatus("SMTP (optional)", smtpResult);
            var imapNote = imapResult?.TemporaryCertificateApproval == true
                ? "Die IMAP-Anmeldung wurde mit einer Sitzungsausnahme bestätigt. Sie endet beim Programmende."
                : "Die IMAP-Anmeldung wurde bestätigt.";
            confirm.Content = DialogContent(Text(imapNote, wrap: true), Text(smtpNote, wrap: true),
                Text("Für den lesenden Abruf genügt die bestätigte IMAP-Anmeldung.", 12, "Muted", wrap: true),
                fetch, Actions(Cancel(confirm), saveNow));
            if (!await confirm.ShowDialog<bool>(dialog)) return;
            await SaveAsync(fetch.IsChecked == true);
        }

        static string EncryptionLabel(MailEncryption encryption) =>
            encryption == MailEncryption.Tls ? "TLS ab Beginn" : "STARTTLS erforderlich";

        static (bool Smtp, string Host, int Port, MailEncryption Encryption) Endpoint(AccountConfig account, bool isSmtp) =>
            isSmtp ? (true, account.SmtpHost, account.SmtpPort, account.SmtpSecurity) :
                (false, account.ImapHost, account.ImapPort, account.ImapSecurity);

        MailProvider? SelectedProvider() => provider.SelectedIndex > 0 ? providers[provider.SelectedIndex - 1] : null;

        async Task CopyDiagnosisAsync(Window clipboardOwner)
        {
            try
            {
                if (clipboardOwner.Clipboard is not { } clipboard)
                {
                    message.Text = "Die Zwischenablage ist in dieser Sitzung nicht verfügbar.";
                    return;
                }
                await clipboard.SetTextAsync(ConnectionDiagnosis.Anonymized(imapResult, smtpResult));
                message.Text = "Anonymisierter Diagnosebericht kopiert.";
            }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                message.Text = "Der anonymisierte Diagnosebericht konnte nicht kopiert werden.";
            }
        }

        async Task OpenDiagnosisAsync()
        {
            var diagnosis = CreateDialog("SaarOSS Mail · Verbindungsdiagnose", 710);
            diagnosis.SizeToContent = SizeToContent.Manual;
            diagnosis.Height = Math.Min(630, dialog.MaxHeight);
            diagnosis.MaxWidth = dialog.MaxWidth;
            diagnosis.MinWidth = Math.Min(460, diagnosis.MaxWidth);
            diagnosis.CanResize = true;
            BindBrush(diagnosis, BackgroundProperty, "Canvas");
            BindBrush(diagnosis, ForegroundProperty, "Ink");
            var tabs = new TabControl
            {
                Items = { DiagnosisTab(false, imapResult), DiagnosisTab(true, smtpResult) },
                SelectedIndex = imapResult is not null ? 0 : 1
            };
            Configure(tabs, "Verbindungsdiagnose", "Die vollständigen Ergebnisse für IMAP oder SMTP auswählen.");
            var closeDetails = Button("Schließen", "Zur Kontoeinrichtung zurückkehren.", () =>
            {
                diagnosis.Close();
                return Task.CompletedTask;
            });
            closeDetails.IsCancel = true;
            var copyFeedback = Text("", 12, "Info", wrap: true);
            var copy = Button("Diagnosebericht kopieren", "Nur technische Statusangaben ohne Konto-, Adress- oder Zertifikatsidentitäten kopieren.", async () =>
            {
                await CopyDiagnosisAsync(diagnosis);
                copyFeedback.Text = message.Text;
            });
            var body = StackGrid("*,Auto,Auto", tabs, copyFeedback, Actions(copy, closeDetails));
            body.Margin = new Thickness(14);
            diagnosis.Content = body;
            await diagnosis.ShowDialog(dialog);
        }

        static TabItem DiagnosisTab(bool isSmtp, ConnectionCheck? result)
        {
            var label = isSmtp ? "SMTP" : "IMAP";
            var text = Text(ConnectionDiagnosis.Describe(result, isSmtp), 13, wrap: true);
            text.Margin = new Thickness(4, 8, 10, 4);
            var tab = new TabItem
            {
                Header = label,
                Content = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = text
                }
            };
            Configure(tab, label + "-Diagnose", "Das vollständige Ergebnis für " + label + " anzeigen.");
            return tab;
        }

        async Task SaveAsync(bool fetchAfterSave = false)
        {
            if (writing || checking is not null) return;
            var edited = CandidateMetadata();
            if (OauthOnly()) { message.Text = "Für dieses Konto ist eine OAuth-Einrichtung erforderlich."; return; }
            writing = true;
            UpdateButtons();
            try
            {
                AccountManagement.Validate(edited);
                AccountSetupPolicy.RequireSecureImapPort(edited);
                var plain = password.Text ?? "";
                if (plain.Length > 0 && (verified is not { } approval ||
                    !AccountSetupPolicy.SameImapLogin(approval.Account, edited) || !StringComparer.Ordinal.Equals(approval.Password, plain)))
                    throw new InvalidDataException("Prüfe zuerst die IMAP-Anmeldung mit diesen Zugangsdaten.");
                if (plain.Length == 0 && (previous is null || !AccountManagement.SameLogin(previous, edited)))
                    throw new InvalidDataException("Gib Zugangsdaten ein und bestätige die IMAP-Anmeldung vor dem Speichern.");
                await SaveAccountAsync(edited, plain.Length == 0 ? null : plain);
                if (fetchAfterSave) firstFetch = _liveAccounts.Single(account => account.Id == edited.Id);
                password.Clear();
                writing = false;
                dialog.Close();
            }
            catch (Exception error) when (AccountOperationFailure(error)) { message.Text = AccountError(error); }
            finally { writing = false; UpdateButtons(); }
        }

        Task ShowHelp(string? address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var link) || link.Scheme != "https")
                return Task.CompletedTask;
            try { using var process = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            { message.Text = "Der Browser konnte nicht geöffnet werden. Anbieterhilfe: " + link.AbsoluteUri; }
            return Task.CompletedTask;
        }
    }

    private string AccountProperties(AccountConfig account) =>
        _lastFetched.TryGetValue(account.Id, out var time) ? $"Letzter erfolgreicher Abruf: {time.ToLocalTime():dd.MM.yyyy HH:mm}." :
        _liveErrors.GetValueOrDefault(account.Id, "In dieser Sitzung ist noch kein erfolgreicher Abruf verzeichnet.");

    private static string ConnectionStatus(string protocol, ConnectionCheck result)
    {
        var (symbol, summary) = result switch
        {
            { Certificate: false, CertificateDetails: { } state } when SessionTlsApprovals.CanConfirm(state)
                => ("!", "Sperrstatus ungeklärt, Anmeldung ungeprüft"),
            { Certificate: false, CertificateDetails: { ChainErrors.Length: > 0 } failed }
                => ("!", "Zertifikat abgelehnt, Anmeldung ungeprüft · " + string.Join(" · ", failed.ChainErrors)),
            { Certificate: false } => ("!", "Zertifikat abgelehnt, Anmeldung ungeprüft"),
            { Dns: false } => ("!", "Servername konnte nicht aufgelöst werden. Prüfe Internetverbindung und Serveradresse."),
            { Reached: false } => ("!", "Server nicht erreichbar"),
            { Tls: false } => ("!", "Verschlüsselte Verbindung fehlgeschlagen, Anmeldung ungeprüft"),
            { Tls: true, TemporaryCertificateApproval: true, Authenticated: true } => ("!", "Anmeldung bestätigt · Sitzungsausnahme, Sperrstatus ungeklärt"),
            { Tls: true, TemporaryCertificateApproval: true, Authenticated: false } => ("!", "Anmeldung fehlgeschlagen · Sitzungsausnahme"),
            { Tls: true, TemporaryCertificateApproval: true } => ("!", "TLS mit Sitzungsausnahme · Sperrstatus und Anmeldung ungeprüft"),
            { Tls: true, Certificate: true, Authenticated: false } => ("!", "Anmeldung fehlgeschlagen"),
            { Tls: true, Certificate: true, Authenticated: true } => ("✓", "Anmeldung bestätigt"),
            { Tls: true, Certificate: true } => ("○", "TLS und Zertifikat bestätigt, Anmeldung ungeprüft"),
            _ => ("!", "Prüfung unvollständig, siehe technische Details")
        };
        return $"{symbol} {protocol} · {summary}";
    }

    private static bool AccountOperationFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
        System.Security.Cryptography.CryptographicException or JsonException or System.ComponentModel.Win32Exception;

    private static string AccountError(Exception error) => error switch
    {
        SecretServiceException or AccountCredentialMissingException or InvalidDataException => error.Message,
        InvalidOperationException when error.GetType() == typeof(InvalidOperationException) => error.Message,
        _ => "Das getrennte Konto oder der geschützte Zugang konnten nicht verarbeitet werden. Prüfe Zugriff, Schlüsselspeicher und Einstellungen."
    };

    private static TextBox Entry(string label, string value, int length, string help)
    {
        var input = new TextBox { Text = value, MaxLength = length };
        Configure(input, label, help);
        return input;
    }

    private static NumericUpDown Number(string label, int value)
    {
        var number = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = value };
        Configure(number, label, "Den Serveranschluss laut offizieller Anbieteranleitung einstellen.");
        return number;
    }

    private static ComboBox Choice(string label, string[] items, int selected)
    {
        var box = new ComboBox { ItemsSource = items, SelectedIndex = selected, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        Configure(box, label, label + " auswählen.");
        return box;
    }

    private static Control Labeled(string label, Control value) => new StackPanel
    { Spacing = 2, Children = { Text(label, 12, weight: Avalonia.Media.FontWeight.SemiBold), value } };

    private static Grid Pair(Control left, Control right)
    {
        Grid.SetColumn(right, 1);
        return new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 9, Children = { left, right } };
    }
}
