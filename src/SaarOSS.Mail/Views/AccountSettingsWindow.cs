// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal enum AccountCommand { Add, Edit, Remove, Rename, TogglePause, Default, Color, Up, Down, Signature, Options }

public sealed class AccountSettingsWindow : Window
{
    private sealed record AccountRow(AccountConfig Account)
    {
        public string Label => $"{Account.DisplayName} · {Account.Email}" +
            (Account.Paused ? " · Pausiert" : Account.DefaultSender ? " · Standard-Absender" : "");
    }

    private const string DragFormat = "SaarOSS.Mail.Kontenreihenfolge";
    private readonly Func<IReadOnlyList<AccountConfig>> _accounts;
    private readonly Func<Window, AccountCommand, AccountConfig?, Task<string?>> _manage;
    private readonly Func<string, string, Task> _move;
    private readonly Func<AccountConfig, string> _describe;
    private readonly Func<AccountConfig, bool, CancellationToken, Task<ConnectionCheck>> _check;
    private readonly ListBox _list = new() { AllowDrop = true, DisplayMemberPath = nameof(AccountRow.Label) };
    private readonly TextBlock _properties = ComposeUi.Text("", 13), _status = ComposeUi.Text("", 13);
    private readonly List<(AccountCommand Command, Button Button)> _commands = [];
    private readonly StackPanel _actions = new();
    private readonly Button _imap, _smtp, _both, _abort;
    private readonly AccountConnectionResultView _receiving = new("IMAP · Posteingang"), _sending = new("SMTP · Postausgang");
    private readonly ProgressBar _progress = new() { Height = 4, IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? _work;
    private Point _dragStart;
    private AccountRow? _dragItem;

    internal AccountSettingsWindow(Func<IReadOnlyList<AccountConfig>> accounts, string? selected,
        Func<Window, AccountCommand, AccountConfig?, Task<string?>> manage, Func<string, string, Task> move,
        Func<AccountConfig, string> describe, Func<AccountConfig, bool, CancellationToken, Task<ConnectionCheck>> check)
    {
        _accounts = accounts; _manage = manage; _move = move; _describe = describe; _check = check;
        Title = "SaarOSS Mail – Kontenverwaltung";
        Width = 920; Height = 585; MinWidth = 615; MinHeight = 390;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");

        var root = new DockPanel { Margin = new Thickness(18) };
        var heading = ComposeUi.Text("E-Mail-Konten verwalten", 23, true);
        DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        bottom.Children.Add(_progress);
        bottom.Children.Add(new ScrollViewer { Content = _status, MaxHeight = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _abort = ComposeUi.Button("Prüfung abbrechen", "Eine laufende Netzwerkprüfung beenden.", () => _work?.Cancel());
        _abort.Visibility = Visibility.Collapsed;
        var close = ComposeUi.Button("Schließen", "Zurück zum Hauptfenster.", Close);
        close.IsCancel = true;
        footer.Children.Add(_abort); footer.Children.Add(close); bottom.Children.Add(footer);

        var split = new Grid { Margin = new Thickness(0, 8, 0, 7) };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star), MinWidth = 185 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7, GridUnitType.Star), MinWidth = 225 });
        _list.Margin = new Thickness(0, 0, 12, 0);
        _list.ToolTip = "Konten auswählen oder ziehen, um die Reihenfolge zu ändern. Mit den Schaltflächen geht das auch per Tastatur.";
        AutomationProperties.SetName(_list, "E-Mail-Konten");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        split.Children.Add(_list);
        var right = new ScrollViewer { Content = _actions, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(right, 1); split.Children.Add(right);
        root.Children.Add(split);
        var buttons = new WrapPanel();
        Add(buttons, AccountCommand.Add, "Konto hinzufügen …", "Die Kontoeinrichtung öffnen.");
        Add(buttons, AccountCommand.Edit, "Bearbeiten …", "Serverdaten und Anmeldung des Kontos bearbeiten.");
        Add(buttons, AccountCommand.Rename, "Umbenennen …", "Den lokalen Anzeigenamen dieses Kontos ändern.");
        Add(buttons, AccountCommand.TogglePause, "Pausieren", "Automatische und normale Kontozugriffe aussetzen.");
        Add(buttons, AccountCommand.Default, "Standard-Absender", "Dieses aktive Konto für neue Nachrichten vorauswählen.");
        Add(buttons, AccountCommand.Color, "Kontenfarbe …", "Die Markierungsfarbe in der Kontennavigation ändern.");
        Add(buttons, AccountCommand.Up, "Nach oben", "Das gewählte Konto um eine Position nach oben verschieben.");
        Add(buttons, AccountCommand.Down, "Nach unten", "Das gewählte Konto um eine Position nach unten verschieben.");
        Add(buttons, AccountCommand.Options, "Abruf & Hinweise …", "Individuelles Abrufintervall und lokale Hinweise einstellen.");
        Add(buttons, AccountCommand.Signature, "Signatur …", "Die verschlüsselt gespeicherte Nurtextsignatur bearbeiten.");
        var encryption = ComposeUi.Button("OpenPGP-Schlüssel …", "Persönliche OpenPGP-Schlüssel für eingerichtete Absenderkonten verwalten.");
        encryption.Click += async (_, _) => await OpenPgpDesktop.OpenAsync(this);
        buttons.Children.Add(encryption);
        buttons.Children.Add(ComposeUi.Button("Offline-Zentrum", "Offline-Synchronisierung nach Konto und Ordner verwalten.",
            () => OfflineDesktop.Open(this)));
        Add(buttons, AccountCommand.Remove, "Konto entfernen …", "Nach ausdrücklicher Bestätigung die lokale Kontokonfiguration und Zugangsdaten entfernen.");
        _actions.Children.Add(buttons);
        var checks = new WrapPanel();
        _imap = ComposeUi.Button("IMAP prüfen", "DNS, TLS, Zertifikat und Anmeldung des Posteingangsservers prüfen.");
        _smtp = ComposeUi.Button("SMTP prüfen", "DNS, TLS, Zertifikat und Anmeldung des Postausgangsservers prüfen, ohne eine Nachricht zu senden.");
        _both = ComposeUi.Button("IMAP und SMTP prüfen", "Posteingang und Postausgang prüfen. Die Ergebnisse werden getrennt angezeigt.");
        _imap.Click += async (_, _) => await CheckAsync([false]);
        _smtp.Click += async (_, _) => await CheckAsync([true]);
        _both.Click += async (_, _) => await CheckAsync([false, true]);
        checks.Children.Add(_imap); checks.Children.Add(_smtp); checks.Children.Add(_both); _actions.Children.Add(checks);
        _receiving.Retry.Visibility = _sending.Retry.Visibility = Visibility.Collapsed;
        _receiving.Visibility = _sending.Visibility = Visibility.Collapsed;
        _actions.Children.Add(_receiving);
        _actions.Children.Add(_sending);
        _actions.Children.Add(ComposeUi.Text("Kontoeigenschaften", 16, true));
        _actions.Children.Add(_properties);

        _list.SelectionChanged += (_, _) =>
        {
            _status.Text = "";
            _receiving.Visibility = _sending.Visibility = Visibility.Collapsed;
            UpdateState();
        };
        _list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(_list);
            _dragItem = RowAt(e.OriginalSource as DependencyObject);
        };
        _list.PreviewMouseMove += StartDrag;
        _list.DragOver += (_, e) =>
        {
            e.Effects = _work is null && e.Data.GetDataPresent(DragFormat) && RowAt(e.OriginalSource as DependencyObject) is not null
                ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        _list.Drop += DropAccount;
        Closing += (_, _) => _work?.Cancel();
        Content = root;
        Reload(selected);
    }

    private AccountConfig? Selected => (_list.SelectedItem as AccountRow)?.Account;

    private void Reload(string? id)
    {
        var rows = _accounts().Select(item => new AccountRow(item)).ToArray();
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(row => row.Account.Id == id) ?? rows.FirstOrDefault();
        if (_list.SelectedItem is { } current) _list.ScrollIntoView(current);
        UpdateState();
    }

    private void Add(Panel panel, AccountCommand command, string name, string tooltip)
    {
        var button = ComposeUi.Button(name, tooltip, primary: command == AccountCommand.Add);
        ToolTipService.SetShowOnDisabled(button, true);
        _commands.Add((command, button)); panel.Children.Add(button);
        button.Click += async (_, _) =>
        {
            var account = Selected;
            try
            {
                var id = await _manage(this, command, account);
                Reload(id ?? account?.Id);
            }
            catch (Exception error)
            {
                _status.Text = error is InvalidOperationException or System.IO.InvalidDataException ? error.Message : UserMessageFormatter.ToGerman(error);
            }
        };
    }

    private void UpdateState()
    {
        var account = Selected;
        foreach (var (command, button) in _commands)
        {
            button.IsEnabled = _work is null && command switch
            {
                AccountCommand.Add => _accounts().Count < AccountManagement.Limit,
                AccountCommand.Up => _list.SelectedIndex > 0,
                AccountCommand.Down => _list.SelectedIndex >= 0 && _list.SelectedIndex < _list.Items.Count - 1,
                AccountCommand.Default => account is { Paused: false, DefaultSender: false },
                _ => account is not null
            };
            if (command == AccountCommand.TogglePause)
            {
                button.Content = account?.Paused == true ? "Aktivieren" : "Pausieren";
                button.ToolTip = account?.Paused == true ? "Regulären Abruf und Versand für dieses Konto freigeben." : "Regulären Abruf und Versand für dieses Konto aussetzen.";
            }
        }
        _imap.IsEnabled = _smtp.IsEnabled = _both.IsEnabled = account is not null && _work is null;
        _list.IsEnabled = _work is null;
        _properties.Text = account is null ? "Es ist noch kein Konto eingerichtet." : _describe(account);
    }

    private async Task CheckAsync(bool[] endpoints)
    {
        if (Selected is not { } account || _work is not null) return;
        using var session = new CancellationTokenSource();
        _work = session; UpdateState();
        _progress.Visibility = _abort.Visibility = Visibility.Visible;
        _status.Text = "Verbindungsprüfung läuft …";
        var active = _receiving;
        try
        {
            foreach (var smtp in endpoints)
            {
                active = smtp ? _sending : _receiving;
                active.Visibility = Visibility.Visible;
                active.Working();
                try { active.Show(await _check(account, smtp, session.Token)); }
                catch (Exception error) when (!session.IsCancellationRequested) { active.Reset(UserMessageFormatter.ToGerman(error)); }
            }
            _status.Text = "Verbindungsprüfung abgeschlossen.";
        }
        catch (OperationCanceledException) { active.Reset("Prüfung abgebrochen."); _status.Text = "Verbindungsprüfung abgebrochen."; }
        catch (Exception error) { _status.Text = UserMessageFormatter.ToGerman(error); }
        finally
        {
            _work = null;
            _progress.Visibility = _abort.Visibility = Visibility.Collapsed;
            UpdateState();
        }
    }

    private AccountRow? RowAt(DependencyObject? element) => element is not null &&
        ItemsControl.ContainerFromElement(_list, element) is ListBoxItem { DataContext: AccountRow row } ? row : null;

    private void StartDrag(object sender, MouseEventArgs e)
    {
        if (_dragItem is not { } row || e.LeftButton != MouseButtonState.Pressed || _work is not null) return;
        var movement = e.GetPosition(_list) - _dragStart;
        if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragItem = null;
        DragDrop.DoDragDrop(_list, new DataObject(DragFormat, row.Account.Id), DragDropEffects.Move);
    }

    private async void DropAccount(object sender, DragEventArgs e)
    {
        if (_work is not null || e.Data.GetData(DragFormat) is not string source || RowAt(e.OriginalSource as DependencyObject) is not { } target ||
            target.Account.Id == source || !_accounts().Any(account => account.Id == source)) return;
        e.Handled = true;
        try { await _move(source, target.Account.Id); Reload(source); }
        catch (Exception error) { _status.Text = UserMessageFormatter.ToGerman(error); }
    }
}

