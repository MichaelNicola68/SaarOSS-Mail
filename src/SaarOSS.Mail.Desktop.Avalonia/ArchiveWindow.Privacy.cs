// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private bool _profileRestoreQueued;

    internal Task ShowRestoreResultAsync(RestoreResult result) => ComposeMessageAsync(this, "Profilwiederherstellung", result switch
    {
        RestoreResult.Applied => "Die bestätigten Profilbereiche wurden wiederhergestellt.",
        RestoreResult.Recovered => "Eine unterbrochene Wiederherstellung wurde auf den vorherigen Stand zurückgesetzt.",
        _ => "Das Profil wurde nach der Vorschau geändert. Die Wiederherstellung wurde verworfen. Die Vorsicherung bleibt verfügbar."
    });

    private async Task ShowPrivacyAsync(Window owner)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Datenschutz-Zentrum", 850, 700);
        var inventory = new StackPanel { Spacing = 7 };
        var status = Text("Speicherorte werden lokal geprüft …", 12, "Muted", wrap: true);
        var trust = Text("", 12, "Info", wrap: true);
        var name = OperatingSystem.IsWindows() ? "Windows Hello" : "Sichere Linux-Authentifizierung";
        var authentication = false;
        var busy = false;
        var idleValues = new[] { 0, 1, 5, 10, 15, 30 };
        var idle = new ComboBox { ItemsSource = idleValues.Select(value => value == 0 ? "Aus" : $"{value} Min.").ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(idleValues, _mailPreferences.IdleLockMinutes)), IsEnabled = false };
        Configure(idle, "Automatische Programmsperre", "Leerlaufzeit festlegen. Diese Einstellung setzt eine sichere Systemauthentifizierung voraus.");
        var close = Button("Schließen", "Das Datenschutz-Zentrum schließen.", () => Run(dialog.Close));
        close.IsCancel = true;
        var lockNow = Button("Programm sperren", "Hauptfenster sperren und mit der sicheren Systemauthentifizierung freigeben.", () => Run(() => dialog.Close(true)));
        var refresh = DescribedButton("Speicher prüfen", "Nur die Metadaten bekannter Profilpfade erneut lesen.");
        var backup = DescribedButton("Verschlüsselt sichern …", "Ausgewählte Profilbereiche in eine geschützte SaarOSS-Datei schreiben.");
        var restore = DescribedButton("Wiederherstellungsassistent …", "Eine verschlüsselte Sicherungsdatei prüfen und Änderungen vorab anzeigen.");
        var cleanup = Button("Temporäre Dateien …", "Ältere, bekannte temporäre Profildateien prüfen und kontrolliert verschieben.", CleanAsync);
        var diagnose = Button("Diagnosebericht …", "Den letzten anonymisierten Absturzbericht lokal lesen.", () => ShowLocalDiagnosticsAsync(dialog));
        refresh.Classes.Add("primary");
        refresh.Click += async (_, _) => await ReloadAsync();
        backup.Click += async (_, _) => await TransferAsync(false);
        restore.Click += async (_, _) => await TransferAsync(true);
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        dialog.Opened += async (_, _) =>
        {
            authentication = await _userVerification.IsAvailableAsync();
            trust.Text = authentication ? $"{name} ist in dieser Sitzung verfügbar. Die Programmsperre schützt das sichtbare Hauptfenster."
                : $"{name} ist in dieser Sitzung nicht verfügbar. Die Programmsperre und automatische Sperrung stehen deshalb nicht zur Verfügung.";
            Availability();
            await ReloadAsync();
        };
        idle.SelectionChanged += (_, _) =>
        {
            if (!authentication || idle.SelectedIndex < 0) return;
            _mailPreferences = _mailPreferences with { IdleLockMinutes = idleValues[idle.SelectedIndex] };
            _lastUserInput = System.Diagnostics.Stopwatch.GetTimestamp();
            TrySaveMailPreferences();
        };
        var intro = Text("Die Anwendung verarbeitet Sicherheitsbefunde lokal. Die Speicherübersicht liest Dateimetadaten. Sie öffnet keine Kennwörter, OAuth-Token oder Nachrichten.", wrap: true);
        dialog.Content = StackGrid("Auto,*,Auto,Auto", intro, ComposeScroll(inventory),
            new StackPanel { Spacing = 4, Children = { trust, ComposeBar(Text("Automatische Sperre", 12), idle, lockNow), status } },
            ComposeBar(refresh, backup, restore, cleanup, diagnose, close));
        ((Control)dialog.Content).Margin = new Thickness(14);
        Availability();
        var locking = await dialog.ShowDialog<bool>(owner);
        if (locking && ReferenceEquals(owner, this)) await LockProgramAsync();
        else if (locking) { _lockAfterSecurityDialog = true; owner.Close(); }
        if (_profileRestoreQueued && ReferenceEquals(owner, this)) Close();

        void Availability()
        {
            refresh.IsEnabled = cleanup.IsEnabled = diagnose.IsEnabled = close.IsEnabled = !busy;
            backup.IsEnabled = restore.IsEnabled = !busy && !_changingAccounts && _mailboxMutation is null && !_hasProfileFailure;
            idle.IsEnabled = lockNow.IsEnabled = authentication && !busy;
            if (!authentication) ToolTip.SetTip(lockNow, "Die sichere Systemauthentifizierung ist derzeit nicht verfügbar.");
            ToolTip.SetShowOnDisabled(lockNow, true);
        }

        async Task ReloadAsync()
        {
            if (busy) return;
            busy = true;
            Availability();
            try
            {
                var report = await Task.Run(() => DesktopPrivacy.Inspect(_profile));
                inventory.Children.Clear();
                foreach (var item in report)
                {
                    var presence = item.Bytes is { } bytes ? $"{bytes:N0} Byte erfasst" : item.Status;
                    inventory.Children.Add(Panel(new StackPanel { Spacing = 3, Children =
                    {
                        Text(item.Title + " · " + presence, 13, weight: Avalonia.Media.FontWeight.SemiBold, wrap: true),
                        Text(item.Description, 12, "Muted", wrap: true)
                    } }));
                }
                status.Text = "Die Übersicht umfasst bekannte lokale Profilpfade. Nicht erreichbare und verlinkte Pfade bleiben ungeprüft.";
            }
            catch (Exception error) when (ComposeProblem(error)) { status.Text = "Die lokalen Metadaten konnten nicht vollständig geprüft werden."; }
            finally { busy = false; Availability(); }
        }

        async Task TransferAsync(bool importing)
        {
            if (busy) return;
            busy = true;
            Availability();
            byte[]? secret = null;
            var closeAfterQueue = false;
            try
            {
                var service = new DesktopProfileBackup(_profile);
                if (service.Pending) throw new InvalidOperationException("Eine Wiederherstellung wartet bereits auf den Neustart.");
                var path = importing ? await PickContactPathAsync(dialog, "Verschlüsselte Profilsicherung öffnen", ContactsBackup) :
                    await SaveContactPathAsync(dialog, "Neue verschlüsselte Profilsicherung", "SaarOSS-Mail-Profil", "saarbak", ContactsBackup);
                if (path is null) return;
                path = ContactTransferFiles.CheckedLocalPath(path);
                secret = await BackupPasswordAsync(dialog, importing);
                if (secret is null) return;
                if (!importing)
                {
                    var chosen = await SelectBackupAreasAsync(dialog, DesktopProfileBackup.Supported, false);
                    if (chosen == BackupAreas.None) return;
                    CaptureLayout();
                    _profile.SaveLayout(_layout);
                    TrySaveMailPreferences();
                    var hash = await Task.Run(() => ProfileBackupFile.SaveNew(path, service.Capture(chosen), secret));
                    status.Text = "Verschlüsselte Sicherung geschrieben und geprüft. SHA-256 " + hash;
                    return;
                }
                var saved = await Task.Run(() => ProfileBackupFile.Read(path, secret));
                var selected = await SelectBackupAreasAsync(dialog, saved.Areas & DesktopProfileBackup.Supported, true);
                if (selected == BackupAreas.None) return;
                CaptureLayout();
                _profile.SaveLayout(_layout);
                TrySaveMailPreferences();
                var plan = await Task.Run(() => service.Prepare(saved, selected));
                if (plan.Changes.Length == 0)
                {
                    await ComposeMessageAsync(dialog, "Konfliktvorschau", "Die Auswahl verursacht keine Änderungen.\n\n" + string.Join("\n\n", plan.Summary));
                    return;
                }
                if (!await ComposeConfirmAsync(dialog, "Wiederherstellung vorbereiten",
                    string.Join("\n\n", plan.Summary) +
                    "\n\nVor der Wiederherstellung wird der aktuelle Stand verschlüsselt gesichert. SaarOSS Mail beendet sich anschließend. Die ausgewählten Änderungen werden beim nächsten Start angewendet.",
                    "Sichern und Wiederherstellung vormerken")) return;
                var previous = await SaveContactPathAsync(dialog, "Vorsicherung vor der Wiederherstellung speichern",
                    "SaarOSS-Mail-Profil-vor-Wiederherstellung", "saarbak", ContactsBackup);
                if (previous is null) return;
                previous = ContactTransferFiles.CheckedLocalPath(previous);
                _ = await Task.Run(() => service.Queue(plan, previous, secret));
                _profileRestoreQueued = true;
                closeAfterQueue = true;
            }
            catch (CryptographicException) { status.Text = "Die Sicherung konnte nicht entschlüsselt werden. Prüfe Kennwort und Dateiintegrität."; }
            catch (Exception error) when (ComposeProblem(error)) { status.Text = UserMessageFormatter.ToGerman(error); }
            finally
            {
                if (secret is not null) CryptographicOperations.ZeroMemory(secret);
                busy = false;
                Availability();
                if (closeAfterQueue) dialog.Close();
            }
        }

        async Task CleanAsync()
        {
            try
            {
                var candidate = await Task.Run(() => DesktopPrivacy.TemporaryFiles(_profile));
                if (candidate.Length == 0)
                {
                    status.Text = "Keine älteren, bekannten temporären Dateien gefunden.";
                    return;
                }
                if (!await ComposeConfirmAsync(dialog, "Temporäre Profildateien verwalten",
                    $"{candidate.Length} bekannte temporäre Dateien sind älter als 14 Tage. Sie werden zur Kontrolle in einen eigenen lokalen Ordner verschoben.",
                    "Dateien verschieben")) return;
                var moved = await Task.Run(() => DesktopPrivacy.Quarantine(_profile, candidate));
                status.Text = $"{moved} von {candidate.Length} Dateien in „Sicherungen / temporaere-dateien“ verschoben.";
            }
            catch (Exception error) when (ComposeProblem(error)) { status.Text = UserMessageFormatter.ToGerman(error); }
        }
    }

    private async Task<byte[]?> BackupPasswordAsync(Window owner, bool existing)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Sicherungskennwort", 500, 300);
        var password = new TextBox { PasswordChar = '●', MaxLength = 256 };
        var repeat = new TextBox { PasswordChar = '●', MaxLength = 256, IsVisible = !existing };
        Configure(password, "Sicherungskennwort", "Kennwort dieser Sicherung eingeben.");
        Configure(repeat, "Sicherungskennwort wiederholen", "Das neue Sicherungskennwort wiederholen.");
        var ok = Button(existing ? "Sicherung prüfen" : "Kennwort verwenden", "Mit diesem Kennwort fortfahren.", () => Run(() => dialog.Close(true)));
        var fields = new StackPanel { Spacing = 8, Children =
        {
            Text(existing ? "Gib das Sicherungskennwort ein." : "Verwende ein eigenständiges Sicherungskennwort mit mindestens zwölf Zeichen.", wrap: true),
            Field("Kennwort", password), Field("Bestätigen", repeat)
        } };
        fields.Children[2].IsVisible = !existing;
        void Validate() => ok.IsEnabled = existing ? !string.IsNullOrEmpty(password.Text) :
            password.Text is { Length: >= 12 } && password.Text == repeat.Text;
        password.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        Validate();
        dialog.Content = StackGrid("*,Auto", fields, Actions(Cancel(dialog), ok));
        ((Control)dialog.Content).Margin = new Thickness(14);
        try { return await dialog.ShowDialog<bool>(owner) ? Encoding.UTF8.GetBytes(password.Text ?? "") : null; }
        finally { password.Text = repeat.Text = ""; }
    }

    private async Task<BackupAreas> SelectBackupAreasAsync(Window owner, BackupAreas available, bool restoring)
    {
        if (available == BackupAreas.None)
        {
            await ComposeMessageAsync(owner, "Profilsicherung", "Diese Datei enthält keine hier unterstützten Bereiche.");
            return BackupAreas.None;
        }
        var dialog = ComposeDialog("SaarOSS Mail · Bereiche der Profilsicherung", 600, 465);
        var choices = new (BackupAreas Area, string Label)[]
        {
            (BackupAreas.Accounts, "Kontokonfiguration"), (BackupAreas.Settings, "Editor und gespeicherte Leerlaufzeit"),
            (BackupAreas.Layout, "Fenster, Designs, Spalten und aufgeklappte Konten"), (BackupAreas.Favorites, "Favoriten"),
            (BackupAreas.Drafts, "Entwürfe und Versandzustände"), (BackupAreas.Signatures, "Signaturen und Standardzuordnungen"),
            (BackupAreas.Contacts, "Kontakte und Kontaktgruppen")
        };
        var checks = choices.Where(item => available.HasFlag(item.Area)).Select(item =>
        {
            var check = new CheckBox { Content = item.Label, IsChecked = true };
            Configure(check, item.Label, "Diesen Bereich in den Vorgang einbeziehen.");
            return (item.Area, Check: check);
        }).ToArray();
        var entries = new StackPanel { Spacing = 4 };
        entries.Children.Add(Text("Kennwörter, OAuth-Token und Mailserver-Nachrichten brauchen getrennte Wege. Die Profilsicherung enthält keine lokalen Anhangspfade.", wrap: true));
        foreach (var check in checks) entries.Children.Add(check.Check);
        var confirm = Button(restoring ? "Konfliktvorschau öffnen" : "Verschlüsselte Sicherung erstellen", "Die gewählten Bereiche übernehmen.", () => Run(() => dialog.Close(true)));
        dialog.Content = StackGrid("*,Auto", ComposeScroll(entries), Actions(Cancel(dialog), confirm));
        ((Control)dialog.Content).Margin = new Thickness(14);
        if (!await dialog.ShowDialog<bool>(owner)) return BackupAreas.None;
        return checks.Where(check => check.Check.IsChecked == true).Aggregate(BackupAreas.None, (areas, check) => areas | check.Area);
    }

    private async Task ShowLocalDiagnosticsAsync(Window owner)
    {
        string report;
        try { report = await Task.Run(() => DesktopPrivacy.Diagnostics(_profile)); }
        catch (Exception error) when (ComposeProblem(error) || error is KeyNotFoundException)
        { report = "Der lokale Diagnosebericht ist nicht verfügbar oder ungültig."; }
        await ShowProtectionDialogAsync(owner, "Lokale Systemdiagnose", ComposeScroll(Text(report, 12, "Ink", wrap: true)));
    }
}
