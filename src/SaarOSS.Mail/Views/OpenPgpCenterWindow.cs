// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class OpenPgpCenterWindow : Window
{
    private const string KeyFilter = "OpenPGP-Schlüssel (*.asc;*.pgp;*.gpg)|*.asc;*.pgp;*.gpg";
    private const string BackupFilter = "SaarOSS-Schlüsselsicherung (*.saarpgp)|*.saarpgp";
    private readonly OpenPgpVault _vault;
    private readonly AccountConfig[] _accounts;
    private readonly string? _email;
    private readonly TabControl _tabs = new();
    private readonly ListBox _mine = new();
    private readonly ListBox _contacts = new();
    private readonly StackPanel _details = new();
    private readonly TextBlock _status = ComposeUi.Text("", 12);
    private readonly DockPanel _shell = new() { Margin = new(18) };
    private readonly Border _busyCover = new() { Background = ComposeUi.Brush("Canvas"), Visibility = Visibility.Collapsed };
    private bool _busy;

    internal OpenPgpCenterWindow(OpenPgpVault vault, AccountConfig[] accounts, string? email)
    {
        _vault = vault;
        _accounts = accounts;
        _email = email;
        Title = "SaarOSS Verschlüsselungszentrum";
        Width = 990;
        Height = 680;
        MinWidth = 640;
        MinHeight = 460;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ComposeUi.Brush("Canvas");
        var heading = new StackPanel();
        heading.Children.Add(ComposeUi.Text("SaarOSS Verschlüsselungszentrum", 23, true));
        heading.Children.Add(ComposeUi.Text("OpenPGP-Schlüssel auf diesem Gerät verwalten. Nachrichtenkopf und Betreff bleiben beim verschlüsselten Versand sichtbar.", 13));
        if (email is not null) heading.Children.Add(ComposeUi.Text("Kontaktadresse · " + email, 12, true));
        heading.Margin = new(0, 0, 0, 10);
        DockPanel.SetDock(heading, Dock.Top);
        _shell.Children.Add(heading);
        var bottom = new StackPanel();
        _status.Margin = new(0, 7, 0, 0);
        bottom.Children.Add(_status);
        var commands = new WrapPanel();
        Add(commands, "Schlüssel erstellen …", "Einen neuen privaten Schlüssel für ein eingerichtetes Konto erzeugen.", CreateAsync);
        Add(commands, "Schlüssel importieren …", "Einen einzelnen öffentlichen oder geschützten privaten Schlüssel aus einer Datei prüfen.", ImportAsync);
        Add(commands, "Schlüsselsicherung wiederherstellen …", "Eine gesonderte passwortgeschützte OpenPGP-Schlüsselsicherung lesen.", RestoreAsync);
        commands.Children.Add(ComposeUi.Button("Schließen", "Das Verschlüsselungszentrum schließen.", Close));
        bottom.Children.Add(commands);
        DockPanel.SetDock(bottom, Dock.Bottom);
        _shell.Children.Add(bottom);

        PrepareList(_mine, "Eigene Schlüssel");
        PrepareList(_contacts, "Öffentliche Kontaktschlüssel");
        _tabs.Items.Add(new TabItem { Header = "Meine Schlüssel", Content = _mine });
        _tabs.Items.Add(new TabItem { Header = "Öffentliche Kontaktschlüssel", Content = _contacts });
        _tabs.SelectionChanged += (_, e) => { if (e.Source == _tabs) ShowDetails(); };
        if (email is not null) _tabs.SelectedIndex = 1;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new(2, GridUnitType.Star), MinWidth = 215 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new(3, GridUnitType.Star) });
        grid.Children.Add(_tabs);
        var scroll = new ScrollViewer { Content = _details, Margin = new(12, 0, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(scroll, 1);
        grid.Children.Add(scroll);
        _shell.Children.Add(grid);
        var surface = new Grid();
        surface.Children.Add(_shell);
        _busyCover.Child = new TextBlock { Text = "Lokale Verarbeitung läuft …", FontSize = 17,
            Foreground = ComposeUi.Brush("Ink"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        surface.Children.Add(_busyCover);
        Content = surface;
        Loaded += async (_, _) => await RunAsync(() => { Refresh(); return Task.CompletedTask; });
        Closing += (_, args) => args.Cancel = _busy;
    }

    private ListBox Active => _tabs.SelectedIndex == 1 ? _contacts : _mine;
    private OpenPgpEntry? Selected => (Active.SelectedItem as KeyRow)?.Entry;

    private void PrepareList(ListBox list, string name)
    {
        AutomationProperties.SetName(list, name);
        list.ToolTip = "Schlüssel auswählen. Das Kontextmenü enthält Export und Schlüsselbestätigung.";
        list.DisplayMemberPath = nameof(KeyRow.Label);
        list.SelectionChanged += (_, _) => ShowDetails();
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var menu = new ContextMenu();
        AddMenu("Öffentlichen Schlüssel kopieren", "Den öffentlichen Schlüssel in die Zwischenablage kopieren.", CopyPublicAsync);
        AddMenu("Öffentlichen Schlüssel exportieren …", "Den öffentlichen Schlüssel in einer neuen Datei speichern.", ExportPublicAsync);
        AddMenu("Fingerabdruck bestätigen …", "Den Fingerabdruck über einen unabhängigen Kontaktweg vergleichen.", ConfirmAsync);
        list.ContextMenu = menu;
        menu.Opened += (_, _) => menu.IsEnabled = list.SelectedIndex >= 0;
        void AddMenu(string title, string tip, Func<OpenPgpEntry, Task> action)
        {
            var item = new MenuItem { Header = title, ToolTip = tip };
            item.Click += async (_, _) => await RunSelectedAsync(action);
            menu.Items.Add(item);
        }
    }

    private void Refresh(string? focus = null)
    {
        var items = _vault.List();
        _mine.ItemsSource = items.Where(entry => entry.Private is not null).Select(Row).ToArray();
        _contacts.ItemsSource = items.Where(entry => entry.Private is null &&
            (_email is null || _email.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(address => OpenPgpKeys.HasIdentity(entry.Public, address))))
            .Select(Row).ToArray();
        var rows = Active.Items.Cast<KeyRow>().ToArray();
        Active.SelectedItem = rows.FirstOrDefault(row => row.Entry.Info.Fingerprint == focus) ?? rows.FirstOrDefault();
        ShowDetails();
    }

    private static KeyRow Row(OpenPgpEntry entry)
    {
        var info = entry.Info;
        return new(entry, (entry.Disabled ? "Deaktiviert · " : info.Revoked ? "Widerrufen · " : "") + info.Identities.First());
    }

    private void ShowDetails()
    {
        _details.Children.Clear();
        if (Selected is not { } entry)
        {
            _details.Children.Add(ComposeUi.Text("Hier sind noch keine passenden Schlüssel vorhanden.", 14, true));
            _details.Children.Add(ComposeUi.Text("Erstelle einen persönlichen Schlüssel oder importiere einen öffentlichen Kontaktschlüssel.", 12));
            return;
        }
        var info = entry.Info;
        _details.Children.Add(ComposeUi.Text(entry.Private is null ? "Öffentlicher Schlüssel" : "Eigener Schlüssel · privat und öffentlich", 17, true));
        _details.Children.Add(ComposeUi.Text(string.Join("\n", info.Identities), 13));
        _details.Children.Add(ComposeUi.Text(entry.Disabled ? "Deaktiviert" : info.Revoked ? "Widerrufen oder Widerruf nicht eindeutig prüfbar" :
            info.Expires <= DateTime.UtcNow ? "Abgelaufen" : "Lokal geprüft · Gültigkeit kann sich ändern", 13, true));
        _details.Children.Add(ComposeUi.Text("Lokal bestätigte Adressen · " + (entry.Confirmed.Length == 0 ? "Keine" : string.Join(", ", entry.Confirmed)), 12));
        _details.Children.Add(ComposeUi.Text("Bevorzugte Zuordnungen · " + (entry.Preferred.Length == 0 ? "Keine" : string.Join(", ", entry.Preferred)), 12));
        var code = new TextBox { Text = info.Fingerprint, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 5),
            ToolTip = "Vollständiger Fingerabdruck. Vergleiche ihn über einen unabhängig bekannten Kontaktweg." };
        AutomationProperties.SetName(code, "Vollständiger Schlüsselfingerabdruck");
        _details.Children.Add(code);
        var technical = ComposeUi.Text($"{info.Algorithm}\nErstellt · {info.Created.ToLocalTime():g}\n" +
            $"Ablauf · {info.Expires?.ToLocalTime().ToString("g") ?? "Kein Ablaufdatum"}\n" +
            $"Verschlüsselung · {(info.CanEncrypt ? "Möglich" : "Gesperrt")}\nSignatur · {(info.CanSign ? "Möglich" : "Gesperrt")}", 12);
        _details.Children.Add(new Expander { Header = "Technische Einzelheiten", Content = technical,
            ToolTip = "Schlüsseltyp, Gültigkeit und erlaubte Verwendungszwecke anzeigen." });
        var actions = new WrapPanel { Margin = new(0, 7, 0, 0) };
        _details.Children.Add(actions);
        Add(actions, "Kopieren", "Nur den öffentlichen Schlüssel kopieren.", () => CopyPublicAsync(entry));
        Add(actions, "Öffentlich exportieren …", "Nur den öffentlichen Schlüssel in einer neuen ASC-Datei speichern.", () => ExportPublicAsync(entry));
        Add(actions, "Zuordnung bestätigen …", "Fingerabdruck und Zieladresse prüfen und bei Bedarf bevorzugen.", () => ConfirmAsync(entry));
        if (entry.Confirmed.Length > 0) Add(actions, "Bestätigung entfernen …", "Eine lokale Adresszuordnung und deren Vorrang zurücknehmen.", () => ForgetAsync(entry));
        Add(actions, entry.Disabled ? "Aktivieren" : "Deaktivieren", "Die Nutzung für künftigen Versand umstellen. Private Schlüssel bleiben zum Lesen erhalten.", () =>
        {
            _vault.SetDisabled(info.Fingerprint, !entry.Disabled);
            Refresh(info.Fingerprint);
            return Task.CompletedTask;
        });
        Add(actions, "Widerruf importieren …", "Ein von diesem Schlüssel signiertes Widerrufszertifikat anwenden.", () => ImportRevocationAsync(entry));
        if (entry.Private is not null)
        {
            Add(actions, "Widerruf erstellen …", "Eine Widerrufssignatur ausdrücklich erzeugen und lokal exportieren.", () => CreateRevocationAsync(entry));
            Add(actions, "Privaten Schlüssel exportieren …", "Den vorhandenen passphrasengeschützten OpenPGP-Schlüssel lokal exportieren.", () => ExportPrivateAsync(entry));
            Add(actions, "Gesondert sichern …", "Den gewählten privaten Schlüssel mit einem separaten Sicherungskennwort schützen.", () => BackupAsync(entry));
        }
        Add(actions, "Entfernen …", "Den ausgewählten lokalen Schlüssel nach ausdrücklicher Bestätigung entfernen.", () =>
        {
            var question = entry.Private is null ? "Soll der öffentliche Schlüssel mit seinen lokalen Zuordnungen entfernt werden?"
                : "Den privaten Schlüssel dauerhaft aus der lokalen Ablage entfernen? Ohne verwendbare Kopie können ältere Nachrichten für immer unlesbar werden.";
            if (Confirm(question, "Schlüssel entfernen")) { _vault.Remove(info.Fingerprint); Refresh(); }
            return Task.CompletedTask;
        });
    }

    private async Task CreateAsync()
    {
        var account = new ComboBox { ItemsSource = _accounts.Select(item => new AccountRow(item)).ToArray(), DisplayMemberPath = nameof(AccountRow.Label),
            SelectedIndex = 0, ToolTip = "Konto auswählen, dessen Name und Adresse im öffentlichen Schlüssel stehen." };
        if (_accounts.Length == 0) { _status.Text = "Richte zuerst ein passendes E-Mail-Konto ein."; return; }
        var days = new ComboBox { ItemsSource = new[] { 90, 180, 365, 730, 1095 }, SelectedIndex = 2,
            ToolTip = "Gültigkeitsdauer in Tagen. Nach dem Ablauf bleibt der private Schlüssel zum Lesen älterer Nachrichten erhalten." };
        var password = PasswordBoxFor("Passphrase für den privaten Schlüssel");
        var repeated = PasswordBoxFor("Passphrase wiederholen");
        if (!Prompt(this, "OpenPGP-Schlüssel erstellen",
            "RSA 3072 · getrennte Schlüssel zum Signieren und Verschlüsseln. Der öffentliche Schlüssel darf weitergegeben werden. Der private Schlüssel und seine Passphrase bleiben geheim. Bei Verlust können frühere Nachrichten unlesbar werden. Ein Widerruf stellt einen verlorenen Schlüssel nicht wieder her.",
            "Schlüssel erstellen", ("Konto", account), ("Gültigkeit in Tagen", days), ("Passphrase (mindestens 16 Zeichen)", password), ("Passphrase wiederholen", repeated))) return;
        var passphrase = TakePassword(password);
        var confirmation = TakePassword(repeated);
        try
        {
            if (!passphrase.AsSpan().SequenceEqual(confirmation)) throw new InvalidDataException("Die Passphrasen stimmen nicht überein.");
            var selected = ((AccountRow)account.SelectedItem).Account;
            var duration = (int)days.SelectedItem;
            var material = await Task.Run(() =>
            {
                var created = OpenPgpKeys.Create(selected.DisplayName, selected.Email, duration, passphrase);
                _vault.Add(created, passphrase);
                return created;
            });
            _tabs.SelectedIndex = 0;
            Refresh(material.Info.Fingerprint);
            _status.Text = "Schlüssel lokal erstellt. Sichere ihn gesondert und verwahre ein Widerrufszertifikat.";
        }
        finally { Array.Clear(passphrase); Array.Clear(confirmation); }
    }

    private async Task ImportAsync()
    {
        var path = OpenFile(KeyFilter);
        if (path is null) return;
        var material = await Task.Run(() =>
        {
            var bytes = OpenPgpKeyBackup.ReadBounded(path);
            try { return OpenPgpKeys.Read(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        });
        await AcceptImportAsync(material);
    }

    private async Task AcceptImportAsync(OpenPgpKeyMaterial material)
    {
        var previous = _vault.List();
        var duplicate = previous.FirstOrDefault(entry => entry.Info.Fingerprint == material.Info.Fingerprint);
        var collision = previous.Any(entry => entry.Info.Fingerprint != material.Info.Fingerprint &&
            entry.Confirmed.Any(address => OpenPgpKeys.HasIdentity(material.Public, address)));
        var info = material.Info;
        var overview = string.Join("\n", info.Identities) + "\n" + info.Fingerprint + "\n" +
            (info.Revoked ? "Widerrufen. " : "") +
            (info.Expires is { } expiration ? $"Ablauf · {expiration.ToLocalTime():g}. " : "Kein Ablaufdatum. ") +
            (collision ? "\nFür eine dieser Adressen besteht bereits eine Bestätigung mit einem anderen Schlüssel. Vergleiche den neuen Fingerabdruck unabhängig. " : "") +
            (duplicate is null ? "\nDer Import bestätigt die Identität nicht." : "\nDieser Fingerabdruck ist bereits vorhanden. Vorhandene Schlüssel werden nicht überschrieben.");
        if (!Confirm(overview, material.Private is null ? "Öffentlichen Schlüssel übernehmen?" : "Geschützten privaten Schlüssel übernehmen?")) return;
        var pass = material.Private is not null ? AskSecret(this, "Privaten Schlüssel prüfen", "Gib die vorhandene OpenPGP-Passphrase ein.") : [];
        if (pass is null) return;
        try { await Task.Run(() => _vault.Add(material, pass)); }
        finally { Array.Clear(pass); }
        _tabs.SelectedIndex = material.Private is null ? 1 : 0;
        Refresh(info.Fingerprint);
        _status.Text = "Schlüssel lokal übernommen. Die Identität muss gesondert bestätigt werden.";
    }

    private Task ConfirmAsync(OpenPgpEntry entry)
    {
        var address = new TextBox { Text = _email?.Split(';').FirstOrDefault() ?? "", MaxLength = 254, ToolTip = "Die zu bestätigende Adresse muss in der Schlüsselidentität stehen." };
        var fingerprint = new TextBox { MaxLength = 60, ToolTip = "Den vollständigen, unabhängig überprüften Fingerabdruck eingeben." };
        var preferred = new CheckBox { Content = "Für diese Adresse bevorzugen",
            ToolTip = "Diesen Fingerabdruck bewusst als erste Wahl für künftige Nachrichten festlegen." };
        if (Prompt(this, "Zuordnung bestätigen", "Vergleiche den Fingerabdruck persönlich oder über einen bekannten, unabhängigen Kontaktweg. Eine Signaturprüfung allein bestätigt die Identität nicht.",
            "Zuordnung bestätigen", ("E-Mail-Adresse", address), ("Unabhängig überprüfter Fingerabdruck", fingerprint), ("Schlüsselauswahl", preferred)))
        {
            _vault.Confirm(entry.Info.Fingerprint, address.Text, fingerprint.Text.Trim(), preferred.IsChecked == true);
            Refresh(entry.Info.Fingerprint);
        }
        return Task.CompletedTask;
    }

    private Task ForgetAsync(OpenPgpEntry entry)
    {
        var address = new ComboBox { ItemsSource = entry.Confirmed, SelectedIndex = 0,
            ToolTip = "Diese Adresse verliert ihre lokale Bestätigung für den gewählten Schlüssel." };
        if (Prompt(this, "Bestätigung entfernen", "Der Schlüssel bleibt in der lokalen Ablage.", "Bestätigung entfernen", ("E-Mail-Adresse", address)) &&
            address.SelectedItem is string value)
        {
            _vault.ForgetConfirmation(entry.Info.Fingerprint, value);
            Refresh(entry.Info.Fingerprint);
        }
        return Task.CompletedTask;
    }

    private Task CopyPublicAsync(OpenPgpEntry entry)
    {
        System.Windows.Clipboard.SetText(System.Text.Encoding.ASCII.GetString(OpenPgpKeys.Armor(entry.Public)));
        _status.Text = "Öffentlicher Schlüssel in die Zwischenablage kopiert.";
        return Task.CompletedTask;
    }

    private Task ExportPublicAsync(OpenPgpEntry entry) => ExportAsync(OpenPgpKeys.Armor(entry.Public), KeyFilter, "oeffentlich-" + entry.Info.Fingerprint + ".asc");
    private Task ExportAsync(byte[] bytes, string filter, string name)
    {
        var path = SaveFile(filter, name);
        if (path is not null)
        {
            OpenPgpKeyBackup.SaveNewFile(path, bytes);
            _status.Text = "In einer neuen Datei gespeichert.";
        }
        return Task.CompletedTask;
    }

    private async Task ExportPrivateAsync(OpenPgpEntry entry)
    {
        if (!Confirm("Der Export enthält den privaten Schlüssel. Gib die Datei nur an dich selbst weiter und schütze die Passphrase.", "Privaten Schlüssel exportieren?")) return;
        var pass = AskSecret(this, "Privaten Schlüssel prüfen", "Bestätige seine OpenPGP-Passphrase.");
        if (pass is null) return;
        try { await Task.Run(() => OpenPgpKeys.CheckPassphrase(entry.Private!, pass)); }
        finally { Array.Clear(pass); }
        await ExportAsync(OpenPgpKeys.Armor(entry.Private!), KeyFilter, "privat-" + entry.Info.Fingerprint + ".asc");
    }

    private async Task CreateRevocationAsync(OpenPgpEntry entry)
    {
        var pass = AskSecret(this, "Widerrufszertifikat erstellen", "Wer dieses Zertifikat erhält, kann den zugehörigen Schlüssel widerrufen. Bewahre die Datei geschützt auf.");
        if (pass is null) return;
        try
        {
            var bytes = await Task.Run(() => OpenPgpKeys.CreateRevocation(entry.Material, pass));
            await ExportAsync(bytes, KeyFilter, "widerruf-" + entry.Info.Fingerprint + ".asc");
        }
        finally { Array.Clear(pass); }
    }

    private async Task ImportRevocationAsync(OpenPgpEntry entry)
    {
        var path = OpenFile(KeyFilter);
        if (path is null || !Confirm("Der geprüfte Widerruf sperrt den Schlüssel für künftigen Versand. Ältere private Schlüssel bleiben erhalten.", "Widerruf übernehmen?")) return;
        await Task.Run(() => _vault.ApplyRevocation(entry.Info.Fingerprint, OpenPgpKeyBackup.ReadBounded(path)));
        Refresh(entry.Info.Fingerprint);
    }

    private async Task BackupAsync(OpenPgpEntry entry)
    {
        var path = SaveFile(BackupFilter, entry.Info.Fingerprint + ".saarpgp");
        if (path is null) return;
        var first = PasswordBoxFor("Neues Sicherungskennwort");
        var second = PasswordBoxFor("Sicherungskennwort wiederholen");
        if (!Prompt(this, "Gesonderte Schlüsselsicherung", "Für die Wiederherstellung sind das Sicherungskennwort und die ursprüngliche OpenPGP-Passphrase erforderlich. Normale Profilsicherungen enthalten diesen Schlüssel nicht.",
            "Schlüsselsicherung schreiben", ("Sicherungskennwort (mindestens 16 Zeichen)", first), ("Sicherungskennwort wiederholen", second))) return;
        var password = TakePassword(first);
        var repeated = TakePassword(second);
        try
        {
            if (!password.AsSpan().SequenceEqual(repeated)) throw new InvalidDataException("Die Sicherungskennwörter stimmen nicht überein.");
            var hash = await Task.Run(() => OpenPgpKeyBackup.Save(path, entry.Material, password));
            _status.Text = "Schlüsselsicherung geprüft und gespeichert. SHA-256 · " + hash;
        }
        finally { Array.Clear(password); Array.Clear(repeated); }
    }

    private async Task RestoreAsync()
    {
        var path = OpenFile(BackupFilter);
        if (path is null) return;
        var password = AskSecret(this, "Schlüsselsicherung wiederherstellen", "Gib das gesonderte Sicherungskennwort ein.");
        if (password is null) return;
        OpenPgpKeyMaterial material;
        try { material = await Task.Run(() => OpenPgpKeyBackup.Read(path, password)); }
        finally { Array.Clear(password); }
        await AcceptImportAsync(material);
    }

    private string? OpenFile(string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true, Multiselect = false };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? SaveFile(string filter, string name)
    {
        var dialog = new SaveFileDialog { Filter = filter, FileName = name, AddExtension = true, OverwritePrompt = false };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool Confirm(string message, string title) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo,
        MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Add(Panel panel, string title, string tooltip, Func<Task> action)
    {
        var button = ComposeUi.Button(title, tooltip);
        button.Click += async (_, _) => await RunAsync(action);
        panel.Children.Add(button);
    }

    private Task RunSelectedAsync(Func<OpenPgpEntry, Task> action) => Selected is { } key ? RunAsync(() => action(key)) : Task.CompletedTask;

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _busyCover.Visibility = Visibility.Visible;
        _shell.IsEnabled = false;
        try { await action(); }
        catch (InvalidDataException error) { _status.Text = error.Message; }
        catch (Exception) { _status.Text = "Der Vorgang konnte lokal nicht abgeschlossen werden. Prüfe den Dateizugriff und die geschützte Schlüsselablage."; }
        finally { _shell.IsEnabled = true; _busyCover.Visibility = Visibility.Collapsed; _busy = false; }
    }

    internal static char[]? AskSecret(Window owner, string title, string description)
    {
        var box = PasswordBoxFor("Passphrase oder Sicherungskennwort");
        return Prompt(owner, title, description, "Weiter", ("Passphrase oder Sicherungskennwort", box)) ? TakePassword(box) : null;
    }

    internal static bool Prompt(Window owner, string title, string description, string action, params (string Name, FrameworkElement Input)[] fields)
    {
        var dialog = new Window { Owner = owner, Title = title, Icon = owner.Icon, Width = 510, MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = ComposeUi.Brush("Canvas"), ShowInTaskbar = false };
        var content = new StackPanel { Margin = new(16) };
        content.Children.Add(ComposeUi.Text(description, 13));
        foreach (var (name, input) in fields)
        {
            AutomationProperties.SetName(input, name);
            var label = new Label { Content = name, Target = input, Foreground = ComposeUi.Brush("Ink") };
            content.Children.Add(label);
            content.Children.Add(input);
        }
        var actions = new WrapPanel { Margin = new(0, 10, 0, 0) };
        var cancel = ComposeUi.Button("Abbrechen", "Zum vorherigen Fenster zurückkehren.", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(ComposeUi.Button(action, "Die Eingaben ausdrücklich für diesen Vorgang bestätigen.", () => dialog.DialogResult = true, primary: true));
        content.Children.Add(actions);
        dialog.Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        dialog.Loaded += (_, _) => fields.FirstOrDefault().Input?.Focus();
        return dialog.ShowDialog() == true;
    }

    private static PasswordBox PasswordBoxFor(string name) => new() { MaxLength = 256, ToolTip = name };

    private static char[] TakePassword(PasswordBox box)
    {
        using var secure = box.SecurePassword;
        box.Clear();
        var characters = new char[secure.Length];
        var address = Marshal.SecureStringToGlobalAllocUnicode(secure);
        try { Marshal.Copy(address, characters, 0, characters.Length); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(address); }
        return characters;
    }

    private sealed record KeyRow(OpenPgpEntry Entry, string Label);
    private sealed record AccountRow(AccountConfig Account)
    {
        public string Label => Account.DisplayName + " · " + Account.Email;
        public override string ToString() => Label;
    }
}
