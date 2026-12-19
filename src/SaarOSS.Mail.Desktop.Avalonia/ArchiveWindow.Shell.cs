// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    internal static readonly Uri SupportPage = new("https://www.saaross.de");
    internal static readonly Uri DiscordInvite = new("https://discord.gg/VK8K5bbJy2");
    private const string DiscordLabel = "SaarOSS auf Discord …";
    private const string DiscordTip = "Einladung zur SaarOSS-Community ansehen. Der Browser öffnet sich erst nach Bestätigung.";
    private const string SupportLabel = "SaarOSS unterstützen";
    private const string SupportTooltip = "Die SaarOSS-Projektseite im Standardbrowser öffnen.";

    private Menu BuildMainMenu()
    {
        var menu = new Menu();
        AutomationProperties.SetName(menu, "Hauptmenü");
        var file = Heading("Datei", "Nachrichten erstellen, Konten verwalten und Offline-Sicherungen öffnen.",
            ShellItem(_composeNew!), ShellItem(_accountButton), ShellItem(_composeDrafts!), new Separator(),
            ShellItem(_open), ShellItem(_close), new Separator(),
            Menu("Beenden", "SaarOSS Mail regulär schließen und die Ansicht speichern.", Close));
        var edit = Heading("Bearbeiten", "Die Auswahl in der Nachrichtenliste bearbeiten.",
            Menu("Alle geladenen Nachrichten markieren", "Alle Nachrichten der aktuellen Seite markieren.", () => SetAll(true)),
            Menu("Nachrichtenmarkierungen aufheben", "Markierungen dieser Seite aufheben.", () => SetAll(false)));
        edit.SubmenuOpened += (_, _) =>
        {
            ((MenuItem)edit.Items[0]!).IsEnabled = _rows.Count > 0;
            ((MenuItem)edit.Items[1]!).IsEnabled = _selection.Count > 0;
        };
        var view = Heading("Ansicht", "Lesebereich, Design, Schrift und Tabellenspalten einstellen.",
            ReaderPositionMenu(), AppearanceMenu(),
            AsyncItem("Darstellung …", "Schriftgrößen, Akzent und Dichte der Nachrichtenliste anpassen.", EditAppearance),
            AsyncItem("Nachrichtenspalten …", "Sichtbarkeit, Breite, Reihenfolge und Sortierung der Spalten einstellen.", EditMessageColumnsAsync));
        var messages = Heading("Nachrichten", "Abrufen, antworten und ausgewählte Nachrichten bearbeiten.",
            ShellItem(_fetch), ShellItem(_fetchAll), ShellItem(_cancelFetch), new Separator(),
            ShellItem(_composeReply!), ShellItem(_composeReplyAll!), ShellItem(_composeForward!), new Separator());
        AddMainMessageMenu(messages, folderOnly: false);
        var folders = Heading("Ordner", "Favoriten und Aktionen für den aktuellen Serverordner.",
            ShellItem(_favorite));
        AddMainMessageMenu(folders, folderOnly: true);
        var security = Heading("Sicherheit", "Lokale Sicherheitsfunktionen und geschützte Profildaten verwalten.",
            AsyncItem("Sicherheitszentrum", "Verbindungen, Zertifikate und lokale Sicherheits-Wächter öffnen.", ShowSecurityCenterAsync),
            AsyncItem("Datenschutz-Zentrum", "Lokale Speicherung, Diagnosen und verschlüsselte Sicherungen verwalten.", () => ShowPrivacyAsync(this)),
            AsyncItem("Verschlüsselungszentrum", "OpenPGP-Schlüssel und verschlüsselte Schlüsselsicherungen verwalten.", ShowOpenPgpAsync));
        var extras = Heading("Extras", "Adressbuch, Signaturen, Offline-Speicher und Regeln verwalten.",
            AsyncItem("Adressbuch …", "Gemeinsame und kontobezogene lokale Kontakte verwalten.", () => OpenContactsAsync(this)),
            ShellItem(_composeSignatures!),
            AsyncItem("Offline-Zentrum", "Verschlüsselte lokale Mailkopien und Synchronisierung verwalten.", ShowOfflineCenterAsync),
            AsyncItem("Regel-Zentrum", "Lokale Nachrichtenregeln verwalten, simulieren oder bestätigt ausführen.", ShowRulesAsync),
            new Separator(), ShellItem(_networkButton),
            AsyncItem("Nachrichtenoptionen …", "Startabruf, Standardintervall und Lesestatus festlegen.", EditMailPreferencesAsync));
        var support = AsyncItem(SupportLabel, SupportTooltip, () => ShowSupportAsync(includeAbout: false));
        support.Icon = SupportHeart();
        var help = Heading("Hilfe", "Version, Projektangaben und Funktionsumfang anzeigen.",
            AsyncItem("Funktionsumfang …", "Die verfügbaren und noch nicht übernommenen Funktionen anzeigen.", ShowCapabilities),
            AsyncItem("Lokale Aktualisierung …", "Ein signiertes Avalonia-Update auf diesem Computer prüfen.", CheckLocalUpdateAsync),
            new Separator(),
            AsyncItem(DiscordLabel, DiscordTip, () => ShowDiscordAsync(this)),
            support,
            AsyncItem("Über SaarOSS Mail …", "Version, Projektseite und Lizenz anzeigen.",
                () => ShowSupportAsync(includeAbout: true)));
        foreach (var category in new[] { file, edit, view, messages, folders, security, extras, help })
        {
            category.Header = "_" + category.Header;
            menu.Items.Add(category);
        }

        return menu;
    }

    private async Task ShowDiscordAsync(Window owner)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Discord", 500, 300);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(Text("SaarOSS auf Discord", weight: FontWeight.SemiBold));
        content.Children.Add(Text("Fragen stellen, Erfahrungen austauschen und Ideen für SaarOSS Mail vorschlagen.", wrap: true));
        content.Children.Add(new SelectableTextBlock { Text = DiscordInvite.AbsoluteUri, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(Text("Discord ist ein externer Dienst. SaarOSS Mail übergibt nur den Link. Bitte teile dort keine Zugangsdaten oder privaten Nachrichten.", wrap: true));
        var error = Text("Der Browser konnte nicht geöffnet werden. Kopiere den Link oben in deinen Browser.", wrap: true);
        error.IsVisible = false;
        content.Children.Add(error);
        var open = Button("Im Browser öffnen", "Die Einladung auf discord.gg im Standardbrowser öffnen.", async () =>
        {
            try
            {
                if (await dialog.Launcher.LaunchUriAsync(DiscordInvite))
                {
                    dialog.Close();
                    return;
                }
            }
            catch (Exception ex) when (ComposeProblem(ex) || ex is NotSupportedException or System.ComponentModel.Win32Exception) { }
            error.IsVisible = true;
        });
        var close = Button("Schließen", "Zurück zu SaarOSS Mail.", () => Run(dialog.Close));
        close.IsCancel = close.IsDefault = true;
        var layout = StackGrid("*,Auto", ComposeScroll(content), Actions(open, close));
        layout.Margin = new Thickness(15);
        dialog.Content = layout;
        await dialog.ShowDialog(owner);
    }

    private async Task ShowSupportAsync(bool includeAbout)
    {
        var title = includeAbout ? "Über SaarOSS Mail" : SupportLabel;
        var dialog = ComposeDialog("SaarOSS Mail · " + title, 540, includeAbout ? 410 : 240);
        var content = new StackPanel { Spacing = 10 };
        if (includeAbout)
            content.Children.Add(Text(
                $"SaarOSS Mail Avalonia {Program.Version}\nSaarOSS.de\nMichael Nicola – Projektinitiator und Projektleitung\nChatGPT (OpenAI) – KI-Programmierassistenz\nGNU GPL Version 3.0",
                wrap: true));

        if (includeAbout)
            content.Children.Add(Button(DiscordLabel, DiscordTip, () => ShowDiscordAsync(dialog)));

        content.Children.Add(Text("Gefällt Ihnen das Programm?", weight: FontWeight.SemiBold));
        content.Children.Add(Text(
            "Wenn Ihnen das Programm gefällt und Sie die Weiterentwicklung unterstützen möchten, freuen wir uns über eine freiwillige Spende. Das Programm bleibt selbstverständlich kostenlos und uneingeschränkt nutzbar.",
            wrap: true));
        var status = Text("", wrap: true);
        status.IsVisible = false;
        content.Children.Add(status);

        var support = Button(SupportLabel, SupportTooltip, async () =>
        {
            try
            {
                if (await dialog.Launcher.LaunchUriAsync(SupportPage))
                {
                    status.IsVisible = false;
                    return;
                }
            }
            catch (Exception error) when (ComposeProblem(error)) { }

            status.Text = "Die Projektseite konnte nicht im Standardbrowser geöffnet werden. Adresse: https://www.saaross.de";
            status.IsVisible = true;
        });
        var buttonContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        buttonContent.Children.Add(SupportHeart());
        buttonContent.Children.Add(Text(SupportLabel));
        support.Content = buttonContent;
        AutomationProperties.SetName(support, SupportLabel);

        var close = Button("Schließen", "Das Fenster schließen.", () => Run(dialog.Close));
        close.IsCancel = close.IsDefault = true;
        var layout = StackGrid("*,Auto", ComposeScroll(content), Actions(support, close));
        layout.Margin = new Thickness(15);
        dialog.Content = layout;
        await dialog.ShowDialog(this);
    }

    private static Control SupportHeart()
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M10,17 L3,10 C-1,5 5,0 10,5 C15,0 21,5 17,10 Z"),
            Width = 14, Height = 14, Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };
        BindBrush(icon, Avalonia.Controls.Shapes.Shape.StrokeProperty, "Accent");
        return icon;
    }

    private MenuItem ReaderPositionMenu()
    {
        (string Label, string Position)[] options = [("Unten", "Bottom"), ("Rechts", "Right"), ("Ausblenden", "Hidden")];
        var entries = options.Select(option => Menu(option.Label, "Position des Lesebereichs einstellen.", () =>
        {
            CaptureLayout();
            _layout = _layout with { ReaderPosition = option.Position };
            ArrangeReader();
        })).ToArray();
        return OptionMenu("Lesebereich", "Den Lesebereich unten, rechts oder ausgeblendet anordnen.", entries,
            index => _layout.ReaderPosition == options[index].Position);
    }

    private MenuItem AppearanceMenu()
    {
        var labels = new[] { "Hell", "Dunkel", "Systemautomatik", "Hoher Kontrast" };
        var entries = labels.Select((label, index) => Menu(label, "Dieses Design anwenden.",
            () => ChangeAppearance(_layout.Appearance with { Mode = (AppearanceMode)index }))).ToArray();
        return OptionMenu("Design", "Zwischen den vier Designs wechseln.", entries, index => index == (int)_layout.Appearance.Mode);
    }

    private static MenuItem OptionMenu(string title, string help, MenuItem[] entries, Func<int, bool> selected)
    {
        var parent = Heading(title, help, entries);
        foreach (var entry in entries) entry.ToggleType = MenuItemToggleType.Radio;
        parent.SubmenuOpened += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, parent)) return;
            for (int index = 0; index < entries.Length; index++) entries[index].IsChecked = selected(index);
        };
        return parent;
    }

    private void AddMainMessageMenu(MenuItem parent, bool folderOnly)
    {
        var actions = Enum.GetValues<MessageAction>().Where(action => WholeFolder(action) == folderOnly).ToArray();
        var entries = actions.Select(action => _messageActions.TryGetValue(action, out var button) ?
            ShellItem(button) : AsyncItem(ActionTitle(action), ActionHelp(action), () => RunMessageActionAsync(action))).ToArray();
        foreach (var entry in entries) parent.Items.Add(entry);
        parent.SubmenuOpened += (_, _) =>
        {
            for (int index = 0; index < entries.Length; index++)
            {
                if (_messageActions.ContainsKey(actions[index])) continue;
                var reason = MessageActionRestriction(actions[index]);
                entries[index].IsEnabled = reason is null;
                ToolTip.SetTip(entries[index], reason ?? ActionHelp(actions[index]));
            }
        };
    }

    private Control BuildToolbar()
    {
        // Einheitliche Vektoren vermeiden von Emoji-Schriften abhängige Symbole.
        (Button Button, string Path, string? Label)[] commands =
        [
            (_composeNew!, "M2,4 H18 V15 H2 Z M2,4 L10,10 L18,4 M15,15 H20 M17.5,12.5 V17.5", "Neue Nachricht"),
            (_fetch, "M17,7 A7,7 0 1 0 17,13 M17,2 V7 H12", "Abrufen"),
            (_composeReply!, "M8,3 L2,9 L8,15 M3,9 H11 Q18,9 18,16", "Antworten"),
            (_composeReplyAll!, "M7,3 L1,9 L7,15 M12,3 L6,9 L12,15 M7,9 H14 Q19,9 19,16", "Allen antworten"),
            (_composeForward!, "M12,3 L18,9 L12,15 M17,9 H9 Q2,9 2,16", "Weiterleiten"),
            (_messageActions[MessageAction.Read], "M2,11 L7,16 L18,5", "Gelesen"),
            (_messageActions[MessageAction.Unread], "M2,5 H18 V16 H2 Z M2,5 L10,11 L18,5", "Ungelesen"),
            (_messageActions[MessageAction.Flag], "M4,19 V2 H17 L14,6 L17,10 H4", "Kennzeichnen"),
            (_messageActions[MessageAction.Archive], "M2,3 H18 V7 H2 Z M4,7 V17 H16 V7 M8,11 H12", "Archivieren"),
            (_messageActions[MessageAction.Move], "M2,15 V5 H8 L10,7 H18 V16 H2 M8,12 H16 M13,9 L16,12 L13,15", "Verschieben"),
            (_messageActions[MessageAction.Trash], "M3,5 H17 M7,5 V2 H13 V5 M5,5 L6,18 H14 L15,5 M8,8 V15 M12,8 V15", "Papierkorb")
        ];
        var more = DescribedButton("Weitere Befehle …", "Bei wenig Platz die übrigen Werkzeugleistenbefehle öffnen.");
        var overflow = new ContextMenu();
        var list = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, ClipToBounds = true };
        AutomationProperties.SetName(list, "Symbolleiste");
        foreach (var (button, path, label) in commands)
        {
            var icon = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(path), Width = 17, Height = 17, Stretch = Stretch.Uniform, StrokeThickness = 1.7,
                StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, button.GetObservable(ForegroundProperty));
            button.Padding = new Thickness(9, 5);
            button.MinHeight = 34;
            if (list.Children.Count is 2 or 5 or 8) button.Margin = new Thickness(9,0,0,0);
            if (button == _fetch) BindBrush(button, BackgroundProperty, "InfoFill");
            button.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5, Children = { icon, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } }
            };
            list.Children.Add(button);
        }

        list.Children.Add(more);
        more.ContextMenu = overflow;
        more.Click += (_, _) => overflow.Open(more);
        var overflowItems = commands.Select(command => ShellItem(command.Button)).ToArray();
        void Arrange(double width)
        {
            // Reserve bei kleinen Fenstern Platz für das Überlaufmenü. Die Befehle behalten ihre Reihenfolge.
            var occupied = 0d;
            foreach (var (command, _, _) in commands)
            {
                command.Measure(Size.Infinity);
                occupied += command.DesiredSize.Width + list.Spacing;
            }
            var needOverflow = occupied > width;
            more.Measure(Size.Infinity);
            var remaining = needOverflow ? Math.Max(0, width - more.DesiredSize.Width - list.Spacing) : width;
            overflow.Items.Clear();
            for (var index = 0; index < commands.Length; index++)
            {
                var command = commands[index].Button;
                var visible = command.DesiredSize.Width + list.Spacing <= remaining;
                command.IsVisible = visible;
                if (visible) remaining -= command.DesiredSize.Width + list.Spacing;
                else
                {
                    overflow.Items.Add(overflowItems[index]);
                    remaining = 0;
                }
            }
            more.IsVisible = overflow.Items.Count != 0;
        }
        // Unsichtbare Buttons melden beim Messen keine Breite. Vor einer neuen Messung kurz wieder einbeziehen.
        void Reflow(double width)
        {
            if (width <= 0) return;
            foreach (var (button, _, _) in commands) button.IsVisible = true;
            more.IsVisible = true;
            Arrange(width);
        }
        list.SizeChanged += (_, e) => { if (e.WidthChanged) Reflow(e.NewSize.Width); };
        ActualThemeVariantChanged += (_, _) => Reflow(list.Bounds.Width);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == FontSizeProperty || e.Property == FontFamilyProperty)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Reflow(list.Bounds.Width));
        };
        return list;
    }

    private static MenuItem Heading(string title, string help, params Control[] children)
    {
        var item = new MenuItem { Header = title };
        Configure(item, title, help);
        foreach (var child in children) item.Items.Add(child);
        return item;
    }

    private static MenuItem ShellItem(Button button)
    {
        var title = AutomationProperties.GetName(button) ?? button.Content?.ToString() ?? "";
        var item = Menu(title, ToolTip.GetTip(button)?.ToString() ?? title, () =>
        {
            if (button.IsEffectivelyEnabled) button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        });
        item.Bind(MenuItem.IsEnabledProperty, button.GetObservable(IsEnabledProperty));
        item.Bind(MenuItem.HeaderProperty, button.GetObservable(AutomationProperties.NameProperty));
        item.Bind(ToolTip.TipProperty, button.GetObservable(ToolTip.TipProperty));
        return item;
    }

    private static MenuItem AsyncItem(string name, string help, Func<Task> command)
    {
        var item = new MenuItem { Header = name };
        Configure(item, name, help);
        item.Click += async (_, _) => await command();
        return item;
    }

    private static void SetContext(Control owner, ContextMenu menu)
    {
        owner.ContextMenu = menu;
        owner.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.F10 || e.KeyModifiers != KeyModifiers.Shift || menu.IsOpen) return;
            if (e.Source is Control source &&
                !ReferenceEquals(NearestContextOwner(source), owner)) return;
            menu.Open(owner);
            e.Handled = true;
        }, RoutingStrategies.Bubble);
    }

    private static void SetActionContext(Control owner, params Button[] actions)
    {
        var menu = new ContextMenu();
        var entries = actions.Select(ShellItem).ToArray();
        foreach (var item in entries) menu.Items.Add(item);
        menu.Opening += (_, e) =>
        {
            for (int index = 0; index < entries.Length; index++) entries[index].IsVisible = actions[index].IsEffectivelyEnabled;
            e.Cancel = entries.All(item => !item.IsVisible);
        };
        SetContext(owner, menu);
    }

    private static void SelectContextRow(ListBox list)
    {
        list.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(list).Properties.IsRightButtonPressed || e.Source is not Visual source ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } row) return;
            var index = list.IndexFromContainer(row);
            if (index >= 0) list.SelectedIndex = index;
        }, RoutingStrategies.Tunnel);
    }

    private static Control? NearestContextOwner(Control source) => source.GetSelfAndVisualAncestors()
        .OfType<Control>().FirstOrDefault(control => control.ContextMenu is not null);
}
