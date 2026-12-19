// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class ProfileBackupWindow : Window
{
    private static readonly (BackupAreas Area, string Label)[] Sections =
    [
        (BackupAreas.Accounts, "Kontokonfigurationen"), (BackupAreas.Settings, "Programmeinstellungen und Smart-Ordner"),
        (BackupAreas.Layout, "Fenster und Ansichten"), (BackupAreas.Favorites, "Favoriten"),
        (BackupAreas.Drafts, "Lokale Entwürfe und Versandverlauf"), (BackupAreas.Signatures, "Kontosignaturen"),
        (BackupAreas.Contacts, "Adressbuch mit Fotos und Gruppen"), (BackupAreas.Rules, "Nachrichtenregeln und Protokollgrenzen")
    ];
    private readonly TextBlock _status = ComposeUi.Text("Wähle eine Aktion.", 13);
    private readonly ProfileBackupService _service;
    private readonly BackupAreas _available;
    private readonly WrapPanel _actions = new();
    private readonly Button _abort;
    private CancellationTokenSource? _current;
    public bool RestoreQueued { get; private set; }

    public ProfileBackupWindow(string profile, BackupAreas available = BackupAreas.All)
    {
        _available = available;
        _service = new ProfileBackupService(profile);
        Title = available == BackupAreas.Accounts ? "SaarOSS Mail – Kontokonfigurationen sichern" : "SaarOSS Mail – Sicherung und Wiederherstellung";
        Width = 680; Height = 410; MinWidth = 530; MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");
        var root = new DockPanel { Margin = new Thickness(16) };
        var top = new StackPanel();
        top.Children.Add(ComposeUi.Text(available == BackupAreas.Accounts ? "Kontokonfigurationen sichern" : "Sicherung und Wiederherstellung", 22, true));
        top.Children.Add(ComposeUi.Text("Wähle Datenbereiche für eine verschlüsselte, portable Sicherung. Kontokennwörter und Zugangstoken gehören nicht zur Sicherung.", 13));
        top.Children.Add(ComposeUi.Text("Dateianhänge außerhalb des Profils werden nach der Wiederherstellung erneut ausgewählt.", 12));
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        var bottom = new StackPanel();
        var save = ComposeUi.Button("Sicherung erstellen …", "Daten und Ziel auswählen. Der Assistent prüft die verschlüsselte Datei vor der Erfolgsmeldung.");
        save.Click += async (_, _) => await RunAsync(BackupAsync);
        var restore = ComposeUi.Button("Wiederherstellen …", "Eine Sicherung entschlüsseln, Konflikte ansehen und ausgewählte Bereiche übernehmen.");
        restore.Click += async (_, _) => await RunAsync(RestoreAsync);
        _actions.Children.Add(save); _actions.Children.Add(restore);
        _actions.Children.Add(ComposeUi.Button("Schließen", "Den Assistenten schließen.", Close));
        bottom.Children.Add(_actions);
        _abort = ComposeUi.Button("Vorgang abbrechen", "Den laufenden Vorgang an der nächsten sicheren Stelle abbrechen.", () => _current?.Cancel());
        _abort.Visibility = Visibility.Collapsed;
        bottom.Children.Add(_abort);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        root.Children.Add(new ScrollViewer { Content = _status, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(2, 12, 2, 6) });
        Closing += (_, e) => { if (_current is not null) { e.Cancel = true; _current.Cancel(); } };
        Content = root;
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (_current is not null) return;
        using var cancel = new CancellationTokenSource();
        _current = cancel;
        _actions.IsEnabled = false;
        _abort.Visibility = Visibility.Visible;
        try { await work(cancel.Token); }
        catch (OperationCanceledException) { _status.Text = "Abgebrochen. Eine begonnene Sicherungsdatei bleibt gegebenenfalls als unvollständig gekennzeichnet."; }
        catch (AuthenticationTagMismatchException) { _status.Text = "Kennwort falsch oder Sicherung verändert."; }
        catch (InvalidDataException) { _status.Text = "Dateiformat, Inhalt oder Größe ist ungültig. Prüfe die ausgewählte Sicherungsdatei."; }
        catch (Exception)
        {
            _status.Text = "Der Vorgang konnte nicht abgeschlossen werden. Prüfe Dateizugriff, Kontozuordnung, Speicherplatz und bereits vorhandene Dateinamen.";
        }
        finally { _current = null; _actions.IsEnabled = true; _abort.Visibility = Visibility.Collapsed; }
        if (RestoreQueued)
        {
            MessageBox.Show(this, _status.Text + "\n\nSaarOSS Mail wird geschlossen. Beim nächsten Start wird der geprüfte Zustand angewendet.",
                "Wiederherstellung vorbereitet", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }
    }

    private async Task BackupAsync(CancellationToken token)
    {
        var areas = SelectAreas(_available, "Daten für die Sicherung auswählen");
        if (areas == BackupAreas.None) return;
        var path = Destination("SaarOSS-Sicherung");
        if (path is null) return;
        var password = AskPassword(confirm: true);
        if (password is null) return;
        try
        {
            _status.Text = "Die ausgewählten Daten werden verschlüsselt und geprüft …";
            var hash = await Task.Run(() => ProfileBackupFile.SaveNew(path, _service.Capture(areas), password, token), token);
            _status.Text = ReportHash(path, hash, "Sicherung erstellt und geprüft.");
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private async Task RestoreAsync(CancellationToken token)
    {
        var dialog = new OpenFileDialog { Filter = "SaarOSS-Sicherung (*.smbak)|*.smbak", CheckFileExists = true, DereferenceLinks = false };
        if (dialog.ShowDialog(this) != true) return;
        var password = AskPassword(confirm: false);
        if (password is null) return;
        try
        {
            var backup = await Task.Run(() => ProfileBackupFile.Read(dialog.FileName, password), token);
            if ((backup.Areas & _available) == BackupAreas.None) { _status.Text = "Die Sicherung enthält keine Kontokonfigurationen."; return; }
            var areas = SelectAreas(backup.Areas & _available, $"Sicherung vom {backup.Created.ToLocalTime():dd.MM.yyyy HH:mm} · {backup.Accounts?.Length ?? 0} Konten · {backup.Drafts?.Entries.Length ?? 0} Entwürfe");
            if (areas == BackupAreas.None) return;
            var plan = await Task.Run(() => _service.Plan(backup, areas), token);
            var affected = string.Join("\n", Sections.Where(section => areas.HasFlag(section.Area)).Select(section => "• " + section.Label));
            var message = $"Ausgewählte Bereiche:\n{affected}\n\nAusgewählte Einstellungen und Ansichten können ersetzt werden. Konten, Entwürfe und Signaturen mit Konflikten bleiben erhalten. Zugangsdaten werden nicht importiert.";
            if (plan.Warnings.Length > 0) message += "\n\n" + string.Join("\n", plan.Warnings);
            if (plan.Changes.Length == 0)
            {
                _status.Text = "Die Auswahl ergibt keine Änderungen." + (plan.Warnings.Length == 0 ? "" : "\n" + string.Join("\n", plan.Warnings));
                return;
            }
            if (!ConfirmRestore(message)) return;
            var before = Destination("SaarOSS-vor-Wiederherstellung");
            if (before is null) return;
            _status.Text = "Der aktuelle Zustand wird vor der Wiederherstellung gesichert …";
            var hash = await Task.Run(() => _service.Queue(plan, before, password, token), token);
            RestoreQueued = true;
            _status.Text = ReportHash(before, hash, "Wiederherstellung vorbereitet. Die vorherigen Daten wurden gesichert.");
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private bool ConfirmRestore(string message)
    {
        var dialog = ComposeUi.Dialog(this, "Wiederherstellung bestätigen", 650, 435);
        var root = new DockPanel { Margin = new Thickness(14) };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Die Vorschau schließen, ohne vorhandene Konten zu ändern.", () => dialog.DialogResult = false);
        cancel.IsDefault = cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ComposeUi.Button("Sichern und vorbereiten …", "Den vorhandenen Zustand sichern und die ausgewählten Änderungen für den Neustart vorbereiten.",
            () => dialog.DialogResult = true));
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = ComposeUi.Text(message + "\n\nAktuellen Zustand sichern und Wiederherstellung für den nächsten Start vorbereiten?", 13) });
        dialog.Content = root;
        return dialog.ShowDialog() == true;
    }

    private BackupAreas SelectAreas(BackupAreas available, string heading)
    {
        var dialog = ComposeUi.Dialog(this, "Datenbereiche", 630, 465);
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(ComposeUi.Text(heading, 15, true));
        var items = Sections.Where(section => available.HasFlag(section.Area)).Select(section =>
            (section.Area, Box: new CheckBox { Content = section.Label, IsChecked = true, Margin = new Thickness(0, 5, 0, 5),
                ToolTip = "Diesen Datenbereich einbeziehen." })).ToArray();
        foreach (var item in items) panel.Children.Add(item.Box);
        panel.Children.Add(ComposeUi.Button("Weiter", "Nur die markierten Bereiche verwenden.", () => dialog.DialogResult = true));
        panel.Children.Add(ComposeUi.Button("Abbrechen", "Zurückkehren, ohne eine Sicherung oder Wiederherstellung zu starten.", dialog.Close));
        dialog.Content = panel;
        return dialog.ShowDialog() == true ? items.Where(item => item.Box.IsChecked == true)
            .Aggregate(BackupAreas.None, (areas, item) => areas | item.Area) : BackupAreas.None;
    }

    private byte[]? AskPassword(bool confirm)
    {
        var dialog = ComposeUi.Dialog(this, "Sicherungskennwort", 520, 320);
        var fields = new StackPanel { Margin = new Thickness(14) };
        var password = new PasswordBox { MaxLength = 256, ToolTip = "Kennwort für die verschlüsselte Sicherungsdatei." };
        var again = new PasswordBox { MaxLength = 256, ToolTip = "Das Sicherungskennwort zur Kontrolle wiederholen." };
        fields.Children.Add(ComposeUi.Field("Kennwort", password));
        if (confirm) fields.Children.Add(ComposeUi.Field("Wiederholung", again));
        var warning = ComposeUi.Text(confirm ? "Mindestens zwölf Zeichen. Ohne Kennwort kann die Sicherung nicht geöffnet werden." : "Kennwort der ausgewählten Sicherung eingeben.", 12);
        fields.Children.Add(warning);
        byte[]? result = null;
        fields.Children.Add(ComposeUi.Button("Weiter", "Das Kennwort für diesen Vorgang verwenden.", () =>
        {
            using var secret = password.SecurePassword;
            if (secret.Length < (confirm ? 12 : 1)) { warning.Text = "Das Kennwort ist zu kurz."; return; }
            var bytes = ReadSecret(secret);
            if (confirm)
            {
                using var repeat = again.SecurePassword;
                var other = ReadSecret(repeat);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(bytes, other))
                    { CryptographicOperations.ZeroMemory(bytes); warning.Text = "Die Kennwörter stimmen nicht überein."; return; }
                }
                finally { CryptographicOperations.ZeroMemory(other); }
            }
            result = bytes;
            dialog.DialogResult = true;
        }));
        fields.Children.Add(ComposeUi.Button("Abbrechen", "Kennworteingabe schließen.", dialog.Close));
        dialog.Content = fields;
        try { dialog.ShowDialog(); return result; }
        finally { password.Clear(); again.Clear(); }
    }

    private static byte[] ReadSecret(System.Security.SecureString secret)
    {
        var address = Marshal.SecureStringToGlobalAllocUnicode(secret);
        var chars = new char[secret.Length];
        try { Marshal.Copy(address, chars, 0, chars.Length); return Encoding.UTF8.GetBytes(chars); }
        finally { Array.Clear(chars); Marshal.ZeroFreeGlobalAllocUnicode(address); }
    }

    private string? Destination(string prefix)
    {
        var dialog = new SaveFileDialog { Filter = "SaarOSS-Sicherung (*.smbak)|*.smbak", DefaultExt = ".smbak", AddExtension = true,
            OverwritePrompt = false, FileName = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.smbak" };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private static string ReportHash(string path, string hash, string status)
    {
        try
        {
            using var output = new FileStream(path + ".sha256", FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(output, Encoding.UTF8);
            writer.WriteLine($"{hash}  {Path.GetFileName(path)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status += " Die Prüfsummendatei konnte nicht angelegt werden.";
        }
        return status + "\n" + path + "\nSHA-256: " + hash;
    }
}
