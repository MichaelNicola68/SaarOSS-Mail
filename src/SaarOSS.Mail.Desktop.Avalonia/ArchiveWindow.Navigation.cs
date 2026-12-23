// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private readonly HashSet<string> _expandedAccounts = new(StringComparer.Ordinal);

    private void RenderNavigation()
    {
        if (_archive is null) { RenderLiveNavigation(); return; }
        _accounts.Children.Clear();
        _favorites.Children.Clear();
        _smart.Children.Clear();
        foreach (var group in _folders.GroupBy(folder => folder.AccountId))
        {
            var list = new StackPanel { Spacing = 3, Margin = new Thickness(9, 0, 0, 0) };
            foreach (var folder in group) list.Children.Add(FolderButton(folder));
            var account = Section(_accountNames[group.Key], list);
            account.IsExpanded = _expandedAccounts.Contains(group.Key) || _currentFolder?.AccountId == group.Key;
            account.Expanded += (_, _) => _expandedAccounts.Add(group.Key);
            account.Collapsed += (_, _) => _expandedAccounts.Remove(group.Key);
            _accounts.Children.Add(account);
        }
        foreach (var folder in _folders.Where(folder => _pinned.Contains(new(folder.AccountId, folder.Path))))
            _favorites.Children.Add(FolderButton(folder, withAccount: true));
        if (_pinned.Count == 0) _favorites.Children.Add(Text("Wähle einen Ordner und füge ihn für diese Sitzung hinzu.", 12, "Muted", wrap: true));

        foreach (var smart in SmartFolder.BuiltIn)
        {
            var button = NavigationButton(smart.Title, "Ausgewählte Offline-Kopien für diesen Smart-Ordner anzeigen.", _currentSmart == smart, async () =>
            {
                _currentSmart = smart;
                _currentFolder = null;
                _search.Clear();
                RenderNavigation();
                await LoadPageAsync(false);
            }, wrapLabel: true);
            StyleSmart(button, smart, _currentSmart == smart);
            SetActionContext(button, button);
            _smart.Children.Add(button);
        }
    }

    private Button FolderButton(OfflineFolder folder, bool withAccount = false)
    {
        var title = FolderTitle(folder) + (withAccount ? " · " + _accountNames[folder.AccountId] : "");
        var help = folder.Path + (folder.LastComplete is { } time
            ? $" · Letzter bestätigter Stand: {time.ToLocalTime():dd.MM.yyyy HH:mm}" : " · Kein bestätigter Abgleich gespeichert");
        var action = NavigationButton(title, help, _currentFolder == folder, async () =>
        {
            _currentFolder = folder;
            _currentSmart = null;
            _expandedAccounts.Add(folder.AccountId);
            _search.Clear();
            RenderNavigation();
            await LoadPageAsync(false);
        });
        action.Content = FolderCaption(title, _currentFolder == folder, folder.Role switch
        {
            MailboxRole.Inbox => NavigationFolderRole.Inbox, MailboxRole.Sent => NavigationFolderRole.Sent,
            MailboxRole.Drafts => NavigationFolderRole.Drafts, MailboxRole.Archive => NavigationFolderRole.Archive,
            MailboxRole.Spam => NavigationFolderRole.Spam, MailboxRole.Trash => NavigationFolderRole.Trash,
            _ => null
        });
        var context = new ContextMenu();
        var scope = new OfflineFolderScope(folder.AccountId, folder.Path);
        context.Items.Add(Menu(_pinned.Contains(scope) ? "Aus Favoriten entfernen" : "Zu Favoriten hinzufügen",
            "Die Favoriten der aktuellen Sitzung ändern.", () => Pin(scope)));
        context.Items.Insert(0, ShellItem(action));
        SetContext(action, context);
        return action;
    }

    private static void StyleSmart(Button button, SmartFolder folder, bool active)
    {
        var title = folder.Kind switch
        {
            SmartFolderKind.Inbox => "Alle Posteingänge",
            SmartFolderKind.Unread => "Ungelesen",
            SmartFolderKind.Flagged => "Gekennzeichnet",
            SmartFolderKind.Sent => "Gesendet",
            SmartFolderKind.Drafts => "Entwürfe",
            SmartFolderKind.Archive => "Archiv",
            SmartFolderKind.Spam => "Spam",
            SmartFolderKind.Trash => "Papierkorb",
            _ => folder.Title
        };
        NavigationFolderRole? role = folder.Kind switch
        {
            SmartFolderKind.Inbox => NavigationFolderRole.Inbox, SmartFolderKind.Sent => NavigationFolderRole.Sent,
            SmartFolderKind.Drafts => NavigationFolderRole.Drafts, SmartFolderKind.Archive => NavigationFolderRole.Archive,
            SmartFolderKind.Trash => NavigationFolderRole.Trash, SmartFolderKind.Spam => NavigationFolderRole.Spam,
            _ => null
        };
        button.Content = FolderCaption(title, active, role, smart: folder.Kind);
        button.MinHeight = 27;
        button.Padding = new Thickness(8, 2);
        if (folder.Kind is SmartFolderKind.Sent or SmartFolderKind.All)
            button.Margin = new Thickness(0, 4, 0, 0);
    }

    private static Button NavigationButton(string label, string help, bool active, Func<Task> click, bool wrapLabel = false, string? symbol = null)
    {
        var button = Button(label, help, click);
        var caption = Text(label, wrap: wrapLabel, weight: active ? FontWeight.SemiBold : FontWeight.Normal);
        if (symbol is not null)
        {
            Grid.SetColumn(caption, 1);
            button.Content = new Grid { ColumnDefinitions = new("17,*"), Children = { Text(symbol, tone: "Muted"), caption } };
        }
        else button.Content = caption;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        BindBrush(button, BackgroundProperty, active ? "Selected" : "Raised");
        Configure(button, active ? label + " · ausgewählt" : label, help);
        return button;
    }

    private static string DisplayPath(OfflineFolder folder) => FolderSymbol(folder.Role) + " " + FolderTitle(folder);

    private static string FolderTitle(OfflineFolder folder) => folder.Role switch
    {
        MailboxRole.Inbox => "Posteingang",
        MailboxRole.Sent => "Gesendet",
        MailboxRole.Drafts => "Entwürfe",
        MailboxRole.Archive => "Archiv",
        MailboxRole.Spam => "Spam",
        MailboxRole.Trash => "Papierkorb",
        _ => folder.Path
    };

    private static string FolderSymbol(MailboxRole role) => role switch
    {
        MailboxRole.Inbox => "↓",
        MailboxRole.Sent => "↗",
        MailboxRole.Drafts => "✎",
        MailboxRole.Archive => "▣",
        MailboxRole.Spam => "⚠",
        MailboxRole.Trash => "⌫",
        _ => "▹"
    };

    private Task ToggleFavorite()
    {
        if (_archive is null)
        {
            if (_liveFolder is { } live) PinLive(live);
        }
        else if (_currentFolder is { } folder) Pin(new(folder.AccountId, folder.Path));
        return Task.CompletedTask;
    }

    private void Pin(OfflineFolderScope folder)
    {
        if (!_pinned.Remove(folder)) _pinned.Add(folder);
        RenderNavigation();
    }

    private async Task ShowCapabilities()
    {
        var dialog = CreateDialog("SaarOSS Mail · Funktionsumfang", 600);
        var info = Text("Verfügbar sind getrennte Konteneinrichtung mit IMAP-Prüfung, Nachrichtenabruf und Nachrichtenaktionen, Kontenverwaltung, Ordner, einfache Smart-Ordner, Favoriten, Suche und verschlüsselte Offline-Sicherungen.\n\n" +
            "Verfassen, lokale verschlüsselte Entwürfe, Signaturen und ausdrücklich bestätigter SMTP-Versand stehen in der Hauptwerkzeugleiste bereit.\n\n" +
            "Adressbuch, OpenPGP, Offline-Speicher, Nachrichtenregeln, Sicherheit und Datenschutz stehen im Avalonia-Profil zur Verfügung. OAuth-Anmeldung und ein aktiver Update-Feed sind in dieser Ausgabe noch nicht verfügbar.\n\n" +
            DesktopProfile.KeyStoreStatus + "\n\nSaarOSS.de · GNU GPL Version 3.0", wrap: true);
        var close = Button("Schließen", "Diese Übersicht schließen.", () => { dialog.Close(); return Task.CompletedTask; });
        close.IsCancel = true;
        dialog.Content = DialogContent(info, Actions(close));
        await dialog.ShowDialog(this);
    }

    private int DefaultRefreshMinutes => AccountManagement.RefreshChoices.Contains(_mailPreferences.RefreshMinutes)
        ? Math.Max(0, _mailPreferences.RefreshMinutes) : 0;

    private async Task EditMailPreferencesAsync()
    {
        var dialog = CreateDialog("SaarOSS Mail · Nachrichtenoptionen", 490);
        var choices = AccountManagement.RefreshChoices.Where(minutes => minutes >= 0).ToArray();
        var interval = new ComboBox
        {
            ItemsSource = choices.Select(minutes => minutes == 0 ? "Aus" : $"{minutes} min").ToArray(),
            SelectedIndex = Array.IndexOf(choices, DefaultRefreshMinutes)
        };
        Configure(interval, "Standardintervall", "Gilt ausschließlich für aktive Konten mit dem Abrufintervall „Standard“.");
        var startup = new CheckBox { Content = "Beim Start Ordner und Posteingänge abrufen",
            IsVisible = OperatingSystem.IsWindows(), IsChecked = _mailPreferences.FetchAtStartup };
        Configure(startup, "Startabruf", "Nur online und nur für aktive Konten mit einem Abrufintervall über null. Keine automatische Zertifikatsfreigabe.");
        var startupHelp = Text("Der Startabruf gilt nur für aktive Konten mit eingeschaltetem Abrufintervall. „Aus“ und der Offline-Modus haben Vorrang.", 13, "Muted", wrap: true);
        startupHelp.IsVisible = startup.IsVisible;
        var mark = new CheckBox { Content = "Beim Wechsel als gelesen markieren", IsChecked = _mailPreferences.MarkReadOnSwitch };
        Configure(mark, "Beim Wechsel als gelesen markieren", "Beim Öffnen einer anderen Nachricht die zuvor vollständig angezeigte Nachricht auf dem Server als gelesen markieren.");
        var note = Text("", 12, "Attention", wrap: true);
        var save = Button("Übernehmen", "Diese Optionen nur für das aktuelle Profil speichern.", () =>
        {
            if (!_profileLoaded || _hasProfileFailure || interval.SelectedIndex < 0) return Task.CompletedTask;
            var updated = _mailPreferences with { FetchAtStartup = startup.IsChecked == true, RefreshMinutes = choices[interval.SelectedIndex], MarkReadOnSwitch = mark.IsChecked == true };
            try { _mailStore.SavePreferences(updated); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                note.Text = "Die Optionen konnten nicht gespeichert werden. Die bisherigen Werte bleiben aktiv.";
                return Task.CompletedTask;
            }
            _mailPreferences = updated;
            dialog.Close();
            return Task.CompletedTask;
        });
        save.IsEnabled = _profileLoaded && !_hasProfileFailure;
        save.Classes.Add("primary");
        dialog.Content = DialogContent(Text("Standardintervall für den automatischen Abruf", wrap: true), interval,
            Text("Nur für Konten mit der Einstellung „Standard“. Der Offline-Modus hat Vorrang.", 13, "Muted", wrap: true),
            startup, startupHelp, mark, Text("Ändert den Lesestatus auf dem Server. Gilt nur für einzeln angezeigte Nachrichten ohne Sammelauswahl. Offline-Kopien und OpenPGP-verschlüsselte Nachrichten bleiben ausgenommen.", 13, "Muted", wrap: true),
            note, Actions(Cancel(dialog), save));
        await dialog.ShowDialog(this);
    }

    private async Task EditAppearance()
    {
        var dialog = CreateDialog("SaarOSS Mail · Darstellung", 460);
        var existing = _layout.Appearance;
        var font = new TextBox { Text = existing.Font ?? "", MaxLength = 100, PlaceholderText = "Systemschrift" };
        var accent = new TextBox { Text = existing.Accent, MaxLength = 7 };
        var size = new NumericUpDown { Minimum = 11, Maximum = 17, Value = existing.InterfaceSize };
        var reader = new NumericUpDown { Minimum = 11, Maximum = 22, Value = existing.ReaderSize };
        var rows = new ComboBox { ItemsSource = new[] { "Standard", "Kompakt", "Komfortabel", "Groß" }, SelectedIndex = (int)existing.Density };
        Configure(font, "Schriftfamilie", "Den Namen einer lokal installierten Schrift eingeben oder die Systemschrift verwenden.");
        Configure(accent, "Akzentfarbe", "Einen RGB-Farbwert wie #1769AA eingeben.");
        Configure(size, "Schriftgröße", "Schriftgröße für die Oberfläche einstellen.");
        Configure(reader, "Leseschriftgröße", "Schriftgröße des Nachrichtentextes einstellen.");
        Configure(rows, "Zeilenabstand", "Zeilenhöhe für die Nachrichtenliste wählen.");
        var notice = Text("", 11, "Attention", wrap: true);
        var apply = Button("Übernehmen", "Diese Darstellung im Avalonia-Profil speichern.", () =>
        {
            if (!RgbColor.TryParse(accent.Text, out _))
            {
                notice.Text = "Gib eine Farbe im Format #RRGGBB ein.";
                return Task.CompletedTask;
            }
            ChangeAppearance(existing with { Font = font.Text, Accent = accent.Text!, InterfaceSize = (int)(size.Value ?? 13),
                ReaderSize = (int)(reader.Value ?? 13), Density = (MessageDensity)rows.SelectedIndex });
            _messages.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<OfflineMailHeader>((item, _) => MakeRow(item), supportsRecycling: false);
            dialog.Close();
            return Task.CompletedTask;
        });
        apply.IsDefault = true;
        dialog.Content = DialogContent(Text("Schriftfamilie"), font, Text("Akzentfarbe"), accent, Text("Oberfläche"), size,
            Text("Nachrichtentext"), reader, Text("Nachrichtenliste"), rows, notice, Actions(Cancel(dialog), apply));
        await dialog.ShowDialog(this);
    }

    private Window CreateDialog(string title, double width)
    {
        var dialog = new Window
        {
            Title = title, Icon = Icon, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            FontFamily = FontFamily, FontSize = FontSize
        };
        foreach (var resource in Resources)
            dialog.Resources[resource.Key] = resource.Value;
        BindBrush(dialog, BackgroundProperty, "Canvas");
        BindBrush(dialog, ForegroundProperty, "Ink");
        dialog.Opened += (_, _) =>
        {
            if (dialog.Screens.ScreenFromWindow(dialog) is not { } screen) return;
            var area = screen.WorkingArea;
            dialog.MaxWidth = Math.Max(1, area.Width / dialog.RenderScaling - 16);
            dialog.MaxHeight = Math.Max(1, area.Height / dialog.RenderScaling - 48);
            dialog.MinWidth = Math.Min(dialog.MinWidth, dialog.MaxWidth);
            dialog.MinHeight = Math.Min(dialog.MinHeight, dialog.MaxHeight);
            dialog.Width = Math.Min(width, dialog.MaxWidth);
            if (dialog.SizeToContent == SizeToContent.Manual)
                dialog.Height = Math.Min(dialog.Height, dialog.MaxHeight);
        };
        return dialog;
    }

    private static Grid ListWithHint(ListBox list, string title, string hint)
    {
        var empty = new StackPanel
        {
            IsHitTestVisible = false, Margin = new Thickness(16), Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { Text(title, 16, wrap: true, weight: FontWeight.SemiBold), Text(hint, 13, "Muted", wrap: true) }
        };
        void Refresh() => empty.IsVisible = list.ItemsSource is not null && list.Items.Count == 0;
        list.Items.CollectionChanged += (_, _) => Refresh();
        list.PropertyChanged += (_, e) => { if (e.Property == ItemsControl.ItemsSourceProperty) Refresh(); };
        Refresh();
        return new Grid { Children = { list, empty } };
    }

    private static Button CloseDialog(Window dialog)
    {
        var close = Button("Schließen", "Das Fenster schließen. Tastatur Esc.", () => { dialog.Close(); return Task.CompletedTask; });
        close.IsCancel = true;
        return close;
    }

    private static ScrollViewer DialogContent(params Control[] controls)
    {
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 9 };
        foreach (var control in controls) content.Children.Add(control);
        return ComposeScroll(content);
    }

    private static WrapPanel Actions(params Button[] buttons)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 6 };
        foreach (var button in buttons) panel.Children.Add(button);
        return panel;
    }

    private static Button Cancel(Window dialog)
    {
        var button = Button("Abbrechen", "Den Dialog ohne Änderung schließen.", () => { dialog.Close(); return Task.CompletedTask; });
        button.IsCancel = true;
        return button;
    }
}
