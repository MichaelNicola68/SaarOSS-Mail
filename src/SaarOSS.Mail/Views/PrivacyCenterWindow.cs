// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class PrivacyCenterWindow : Window
{
    private readonly StackPanel _storageRows = new();
    private readonly StackPanel _offlineRows = new();
    private readonly string _profileDirectory;
    public bool RestoreQueued { get; private set; }

    public PrivacyCenterWindow(string profileDirectory, int accountCount, MailPreferences preferences,
        IUserVerification verification, Func<int, Task> saveIdle)
    {
        _profileDirectory = profileDirectory;
        Title = "SaarOSS Mail – Datenschutz-Zentrum";
        Width = 790;
        Height = 695;
        MinWidth = 550;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");

        var shell = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(ComposeUi.Text("Datenschutz-Zentrum", 23, true));
        header.Children.Add(ComposeUi.Text("Welche Daten SaarOSS Mail auf diesem PC speichert und wann die Anwendung Verbindungen öffnet.", 12));
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(ComposeUi.Button("Sicherung und Wiederherstellung", "Den Assistenten für verschlüsselte Profilsicherungen öffnen.", () =>
        {
            var wizard = new ProfileBackupWindow(_profileDirectory) { Owner = this };
            wizard.ShowDialog();
            if (wizard.RestoreQueued) { RestoreQueued = true; Close(); }
        }));
        actions.Children.Add(ComposeUi.Button("Kontokonfigurationen sichern", "Kontoeinstellungen mit Konfliktvorschau exportieren oder importieren. Kennwörter und OAuth-Token bleiben getrennt.", () =>
        {
            var wizard = new ProfileBackupWindow(_profileDirectory, BackupAreas.Accounts) { Owner = this };
            wizard.ShowDialog();
            if (wizard.RestoreQueued) { RestoreQueued = true; Close(); }
        }));
        var encryption = ComposeUi.Button("OpenPGP-Schlüsselsicherung …", "Private Schlüssel gesondert sichern oder wiederherstellen. Normale Profilsicherungen enthalten keine privaten OpenPGP-Schlüssel.");
        encryption.Click += async (_, _) => await OpenPgpDesktop.OpenAsync(this);
        actions.Children.Add(encryption);
        var offline = ComposeUi.Button("Offline-Zentrum", "Speicherort, Verschlüsselung, Umfang und Bereinigung lokaler Nachrichten ansehen.");
        offline.Click += async (_, _) => { OfflineDesktop.Open(this); await RefreshOfflineAsync(); };
        actions.Children.Add(offline);
        actions.Children.Add(ComposeUi.Button("Lokale Bereinigung", "Alte bekannte Programmdateien ansehen und ausgewählte Dateien in die Ablage verschieben.", () =>
            new ProfileCleanupWindow(_profileDirectory) { Owner = this }.ShowDialog()));
        actions.Children.Add(ComposeUi.Button("Dateistatus aktualisieren", "Die Existenz der bekannten Profilpfade erneut prüfen. Dateiinhalte werden dabei nicht geöffnet.", RefreshStorage));
        actions.Children.Add(ComposeUi.Button("Schließen", "Zum vorherigen Fenster zurückkehren.", Close));
        DockPanel.SetDock(actions, Dock.Bottom);
        shell.Children.Add(actions);

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Lokale Daten", Content = Scroll(BuildStorage()) });
        tabs.Items.Add(new TabItem { Header = "Verbindungen", Content = Scroll(BuildConnections(accountCount, preferences)) });
        tabs.Items.Add(new TabItem { Header = "Schutz und Grenzen", Content = Scroll(BuildBoundaries()) });
        tabs.Items.Add(new TabItem { Header = "Programmsperre", Content = Scroll(BuildLock(preferences, verification, saveIdle)) });
        shell.Children.Add(tabs);
        Content = shell;
        RefreshStorage();
        AddCard(_offlineRows, "Offline-Nachrichtenspeicher", "Noch nicht geprüft", "Der gespeicherte lokale Bestand wird eingelesen.");
        Loaded += async (_, _) => await RefreshOfflineAsync();
    }

    private StackPanel BuildStorage()
    {
        var panel = new StackPanel();
        panel.Children.Add(ComposeUi.Text("Profilordner", 15, true));
        var path = new TextBox
        {
            Text = _profileDirectory,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 4, 7, 4),
            ToolTip = "Der Pfad kann ausgewählt und kopiert werden."
        };
        AutomationProperties.SetName(path, "Pfad des lokalen SaarOSS-Mail-Profils");
        panel.Children.Add(path);
        panel.Children.Add(ComposeUi.Text("„Vorhanden“ bezieht sich auf den Pfad. Inhalt, Anzahl der Dateien und Zustand einer Sicherung bleiben ungeprüft.", 12));
        panel.Children.Add(_offlineRows);
        panel.Children.Add(_storageRows);
        return panel;
    }

    private async Task RefreshOfflineAsync()
    {
        var store = OfflineDesktop.Store;
        var path = store.DatabasePath;
        string state, details;
        try
        {
            var (exists, stats, folders, preferences) = await Task.Run(async () =>
                (store.Exists, store.Statistics(), store.Folders(), await new MailPreferencesStore().LoadAsync()));
            var last = folders.Select(item => item.LastComplete).Max();
            var accounts = folders.Where(item => item.Enabled).Select(item => item.AccountId).Distinct(StringComparer.Ordinal).Count();
            var retention = preferences.OfflineStorage?.RetentionDays ?? new SaarOSS.Mail.Models.OfflineLimits().RetentionDays;
            state = exists ? "Geschützte Metadaten gelesen · AES-256-GCM und Windows-DPAPI" : "Noch nicht eingerichtet";
            details = $"{path}\nNachrichten: {stats.Messages:N0} · Anhänge: {stats.Attachments:N0} · Speicher: {OfflineDesktop.FormatBytes(stats.DiskBytes)}\n" +
                $"Konten mit Offline-Ordnern: {accounts:N0} · Letzter bestätigter Abgleich: {last?.ToLocalTime().ToString("g") ?? "Keiner"}\n" +
                (retention == 0 ? "Keine Sichtungsfrist festgelegt." : $"Frist für manuelle Sichtung: {retention:N0} Tage.");
        }
        catch (Exception)
        {
            state = "Offline-Speicher konnte nicht geprüft werden";
            details = $"{path}\nPrüfe die geschützte Schlüsseldatei und die Speicherstruktur im Offline-Zentrum.";
        }
        _offlineRows.Children.Clear();
        AddCard(_offlineRows, "Offline-Nachrichtenspeicher", state, details);
    }

    private void RefreshStorage()
    {
        _storageRows.Children.Clear();
        foreach (var item in PrivacyInventory.Inspect(_profileDirectory))
        {
            var state = item.Presence switch
            {
                PrivacyPresence.Present => "Vorhanden",
                PrivacyPresence.Missing => "Nicht vorhanden",
                _ => "Nicht geprüft"
            };
            AddCard(_storageRows, item.Title, $"{state} · {item.Location}", item.Description);
        }
    }

    private static StackPanel BuildConnections(int accounts, MailPreferences preferences)
    {
        var panel = new StackPanel();
        var interval = preferences.AutoRefreshMinutes switch
        {
            0 => "Regelmäßiger Abruf aus",
            1 => "Regelmäßiger Abruf jede Minute",
            var minutes => $"Regelmäßiger Abruf alle {minutes} Minuten"
        };
        AddCard(panel, "Postfach und IMAP", $"{accounts} in dieser Sitzung geladene Konten · {interval}",
            "Aktive Konten können beim Start, beim Wechsel und beim Abruf verbunden werden. Kontospezifische Abrufintervalle haben Vorrang. Beim Lesen kann Inhalt nachgeladen werden. " +
            (preferences.MarkReadAfterDisplay ? "Automatisches Markieren als gelesen ist eingeschaltet." : "Automatisches Markieren als gelesen ist ausgeschaltet."));
        AddCard(panel, "Versand und SMTP", "Verbindung bei Freigabe oder ausdrücklichem Verbindungstest",
            "Beim Versand gehen Nachricht und ausgewählte Anhänge an den SMTP-Server des Absenderkontos. Die Gesendet-Kopie kann über IMAP gespeichert werden.");
        AddCard(panel, "Programmaktualisierungen", "Manuell im Fehler- und Aktualisierungszentrum",
            "Eine angeforderte Prüfung kann bei eingerichtetem Update-Endpunkt und vorhandenem öffentlichen Prüfschlüssel Daten vom Aktualisierungsserver abrufen.");
        AddCard(panel, "Kontoeinrichtung", "Serverermittlung und Browseranmeldung nach Benutzerentscheidung",
            "Die Serverermittlung fragt die E-Mail-Domain über HTTPS ab. OAuth verwendet die Microsoft-Anmeldung im Systembrowser. Ein bereits freigegebenes Konto kann seine Zugangstoken bei Microsoft verschlüsselt erneuern.");
        AddCard(panel, "Browser und Links", "Browseröffnung durch Benutzeraktion",
            "Die Programmeinstellungen des Browsers gelten, wenn du die Projektseite oder nach Bestätigung einen Link öffnest.");
        AddCard(panel, "Windows und Virenschutz", "Systemdienste können eigene Verbindungen öffnen",
            "Windows kann bei der Zertifikatsprüfung Sperrdienste kontaktieren. Beim Speichern von Anhängen kann die Windows-Anlagenverwaltung den örtlich eingerichteten Virenschutz einbeziehen.");
        return panel;
    }

    private static StackPanel BuildBoundaries()
    {
        var panel = new StackPanel();
        AddCard(panel, "Lokale Analyse", "Phishing-, Link-, Anhang- und Versand-Wächter",
            "SaarOSS Mail enthält keine Telemetrie und sendet Nachrichten nicht zur Analyse an KI-Dienste. Linkziele werden für lokale Hinweise ohne Abruf untersucht.");
        AddCard(panel, "Nachrichten und exportierte Dateien", "Server, Arbeitsspeicher und gewählte Speicherorte",
            "Abgerufene Nachrichten werden im Arbeitsspeicher verarbeitet. Ausdrücklich gespeicherte Anhänge können außerhalb des Profilordners liegen. Es gibt hier kein Verzeichnis aller dieser Dateien.");
        AddCard(panel, "Was diese Übersicht aussagt", "Bekannte Speicherpfade und Verbindungsarten",
            "Die Anzeige ist keine laufende Netzwerküberwachung. Systemdienste, andere Programme und Einstellungen deines Mailanbieters werden hier nicht ausgewertet.");
        panel.Children.Add(new Expander
        {
            Header = "Technische Einzelheiten zu Sicherungen",
            ToolTip = "Format, Verschlüsselungsverfahren und Grenzen des Imports anzeigen.",
            Content = ComposeUi.Text("SaarOSS-Sicherungsformat Version 1 mit AES-256-GCM und PBKDF2-HMAC-SHA-256. " +
                "Die Wiederherstellung verwendet feste Profilbereiche und bezieht keine Pfade für externe Anhänge ein.", 12),
            Margin = new Thickness(0, 7, 0, 0)
        });
        return panel;
    }

    private StackPanel BuildLock(MailPreferences preferences, IUserVerification verification, Func<int, Task> save)
    {
        var panel = new StackPanel();
        panel.Children.Add(ComposeUi.Text("Programmsperre", 19, true));
        panel.Children.Add(ComposeUi.Text("Manuell unter „Ansicht → Programm sperren“. Die Sperre blendet das Hauptfenster aus und pausiert den regelmäßigen Abruf. " +
            "Offene Dialoge müssen vorher geschlossen sein. Die Sperre gilt für diese Sitzung und verschlüsselt keine zusätzlichen Daten.", 12));
        var status = ComposeUi.Text("Windows Hello wurde noch nicht geprüft.", 12, true);
        panel.Children.Add(status);
        var options = new ComboBox { IsEnabled = false, SelectedValuePath = "Tag", ToolTip = "Zeitspanne ohne Eingaben in SaarOSS Mail auswählen." };
        foreach (var minutes in new[] { 0, 1, 5, 10, 15, 30 })
            options.Items.Add(new ComboBoxItem { Content = minutes == 0 ? "Automatische Sperre aus" : $"Nach {minutes} Min. Inaktivität", Tag = minutes });
        options.SelectedValue = preferences.IdleLockMinutes is 1 or 5 or 10 or 15 or 30 ? preferences.IdleLockMinutes : 0;
        panel.Children.Add(ComposeUi.Field("Inaktivität", options));
        var apply = ComposeUi.Button("Sperrzeit speichern", "Die automatische Sperrzeit für dieses Profil speichern.");
        apply.IsEnabled = false;
        apply.Click += async (_, _) =>
        {
            if (options.SelectedValue is not int value) return;
            apply.IsEnabled = false;
            try { await save(value); status.Text = "Sperrzeit gespeichert. Windows Hello ist verfügbar."; }
            catch (Exception) { status.Text = "Die Sperrzeit konnte nicht gespeichert werden."; }
            finally { apply.IsEnabled = true; }
        };
        panel.Children.Add(apply);
        var check = ComposeUi.Button("Windows Hello prüfen", "Verfügbarkeit des Systemdienstes prüfen, ohne eine Anmeldung anzufordern.");
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            try
            {
                var available = await verification.IsAvailableAsync();
                options.IsEnabled = apply.IsEnabled = available;
                status.Text = available ? "Windows Hello ist verfügbar." : "Windows Hello ist in dieser Sitzung nicht verfügbar. Die Programmsperre kann nicht verwendet werden.";
            }
            finally { check.IsEnabled = true; }
        };
        panel.Children.Add(check);
        return panel;
    }

    private static ScrollViewer Scroll(Panel content)
    {
        content.Margin = new Thickness(12, 10, 12, 6);
        return new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private static void AddCard(Panel target, string title, string state, string description)
    {
        var text = new StackPanel();
        text.Children.Add(ComposeUi.Text(title, 15, true));
        text.Children.Add(ComposeUi.Text(state, 11, true, ComposeUi.Brush("Info")));
        text.Children.Add(ComposeUi.Text(description, 12));
        target.Children.Add(new Border { Child = text, Background = AppearanceTheme.Brush("Panel"), BorderBrush = ComposeUi.Brush("Line"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 5, 0, 0) });
    }
}
