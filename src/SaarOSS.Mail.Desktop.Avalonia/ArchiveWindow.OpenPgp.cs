// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static readonly FilePickerFileType PgpFiles = new("OpenPGP-Schlüssel oder Widerruf") { Patterns = ["*.asc", "*.pgp", "*.gpg"] };
    private static readonly FilePickerFileType PgpBackups = new("Verschlüsselte SaarOSS-Schlüsselsicherung") { Patterns = ["*.saarpgp"] };
    private OpenPgpVault OpenPgpStore => new(Path.Combine(_profile.Data, "openpgp"), ComposeProtection.ForOpenPgp(_profile));

    private async Task ShowOpenPgpAsync()
    {
        var dialog = ComposeDialog("SaarOSS Mail · Verschlüsselungszentrum", 900, 690);
        var vault = OpenPgpStore;
        var entries = Array.Empty<OpenPgpEntry>();
        var picker = new ListBox();
        Configure(picker, "OpenPGP-Schlüssel", "Einen Schlüssel anhand seiner Identität und seines Fingerabdrucks auswählen.");
        var info = Text("", 12, "Info", wrap: true);
        var details = Text("", 13, wrap: true);
        var buttons = new List<Button>();
        var busy = false;
        Action refreshActions = () => { };
        OpenPgpEntry? Selected() => picker.SelectedIndex >= 0 && picker.SelectedIndex < entries.Length ? entries[picker.SelectedIndex] : null;
        void Describe()
        {
            if (Selected() is not { } entry) { details.Text = "Kein Schlüssel ausgewählt."; return; }
            var key = entry.Info;
            details.Text = $"Fingerabdruck · {key.Fingerprint}\n{string.Join("\n", key.Identities)}\n{key.Algorithm} · Erstellt {key.Created:d} · Ablauf {key.Expires?.ToString("d") ?? "Kein Ablaufdatum"}\n" +
                $"Status · {(entry.Disabled ? "Deaktiviert" : key.Revoked ? "Widerrufen" : !key.CanSign && !key.CanEncrypt ? "Derzeit ungeeignet" : "Für mindestens einen Zweck verwendbar")}\n" +
                $"Material · {(entry.Private is null ? "Öffentlicher Schlüssel" : "Privater Schlüssel geschützt gespeichert")}\n" +
                $"Bestätigt · {string.Join(", ", entry.Confirmed.DefaultIfEmpty("Keine Adresse"))}\nBevorzugt · {string.Join(", ", entry.Preferred.DefaultIfEmpty("Keine Adresse"))}";
        }
        async Task ReloadAsync()
        {
            var fingerprint = Selected()?.Info.Fingerprint;
            var updated = await Task.Run(vault.List);
            foreach (var old in entries) if (old.Private is { } key) CryptographicOperations.ZeroMemory(key);
            entries = updated;
            picker.ItemsSource = entries.Select(entry => entry.Info.Identities.FirstOrDefault() + " · " + entry.Info.Fingerprint).ToArray();
            picker.SelectedIndex = entries.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(entries, entry => entry.Info.Fingerprint == fingerprint));
            Describe();
        }
        Button Command(string title, string tip, Func<OpenPgpEntry?, Task> work)
        {
            var control = Button(title, tip, async () =>
            {
                if (busy) return;
                busy = true;
                foreach (var button in buttons) button.IsEnabled = false;
                try { await work(Selected()); await ReloadAsync(); }
                catch (Exception error) when (ComposeProblem(error)) { info.Text = UserMessageFormatter.ToGerman(error); }
                finally { busy = false; foreach (var button in buttons) button.IsEnabled = true; refreshActions(); }
            });
            buttons.Add(control);
            return control;
        }

        var create = Command("Schlüssel erstellen …", "Ein eigenes passphrasengeschütztes Schlüsselpaar lokal erzeugen.", async _ =>
        {
            var account = _liveAccounts.FirstOrDefault(item => item.Id == _selectedAccountId);
            var name = new TextBox { Text = account?.DisplayName ?? "", MaxLength = 120 };
            var address = new TextBox { Text = account?.Email ?? "", MaxLength = 254 };
            var days = new NumericUpDown { Minimum = 30, Maximum = 1095, Value = 730 };
            if (!await Alpha6PromptAsync(dialog, "Persönlichen Schlüssel erstellen", "Der Schlüssel wird lokal erzeugt. Die Adresse wird nicht veröffentlicht.",
                "Weiter", [Field("Name", name), Field("Adresse", address), Field("Gültigkeit in Tagen", days)])) return;
            var secret = await PgpSecretAsync(dialog, "Neue OpenPGP-Passphrase", true);
            if (secret is null) return;
            try
            {
                var owner = name.Text ?? "";
                var email = address.Text ?? "";
                var validity = (int)(days.Value ?? 730);
                await Task.Run(() =>
                {
                    var material = OpenPgpKeys.Create(owner, email, validity, secret);
                    try { vault.Add(material, secret); }
                    finally { if (material.Private is { } privateData) CryptographicOperations.ZeroMemory(privateData); }
                });
                info.Text = "Persönlicher Schlüssel wurde geschützt gespeichert.";
            }
            finally { Array.Clear(secret); }
        });
        var import = Command("Schlüssel importieren …", "Öffentliche oder passphrasengeschützte private Schlüssel aus einer lokalen Datei lesen.", async _ =>
        {
            var path = await PickContactPathAsync(dialog, "OpenPGP-Schlüssel auswählen", PgpFiles);
            if (path is null) return;
            var raw = await Task.Run(() => OpenPgpKeyBackup.ReadBounded(ContactTransferFiles.CheckedLocalPath(path)));
            try { await ImportPgpAsync(OpenPgpKeys.Read(raw)); }
            finally { CryptographicOperations.ZeroMemory(raw); }
        });
        var export = Command("Öffentlichen Schlüssel exportieren …", "Ausschließlich den öffentlichen Schlüssel speichern.", async entry =>
        {
            if (entry is null) return;
            var path = await SaveContactPathAsync(dialog, "Öffentlichen Schlüssel speichern", entry.Info.Fingerprint, "asc", PgpFiles);
            if (path is not null) await Task.Run(() => OpenPgpKeyBackup.SaveNewFile(ContactTransferFiles.CheckedLocalPath(path), OpenPgpKeys.Armor(entry.Public)));
        });
        var confirm = Command("Adresse und Fingerabdruck bestätigen …", "Nur unabhängig verglichene Fingerabdrücke für Konten oder Kontaktadressen bestätigen.", async entry =>
        {
            if (entry is null) return;
            var address = new TextBox { MaxLength = 254 };
            var fingerprint = new TextBox { MaxLength = 120 };
            var preferred = new CheckBox { Content = "Für diese Adresse bevorzugen" };
            if (await Alpha6PromptAsync(dialog, "Fingerabdruck prüfen", "Gib den vollständigen Fingerabdruck aus einem unabhängigen, vertrauenswürdigen Kontaktweg ein.",
                "Zuordnung bestätigen", [Field("Adresse", address), Field("Fingerabdruck", fingerprint), preferred]))
                await Task.Run(() => vault.Confirm(entry.Info.Fingerprint, address.Text ?? "", fingerprint.Text ?? "", preferred.IsChecked == true));
        });
        var revoke = Command("Widerruf anwenden …", "Ein vorhandenes lokales Widerrufszertifikat kryptografisch prüfen.", async entry =>
        {
            if (entry is null || await PickContactPathAsync(dialog, "Widerrufszertifikat auswählen", PgpFiles) is not { } path) return;
            if (!await ComposeConfirmAsync(dialog, "Widerruf anwenden", $"Widerruf für den Schlüssel {entry.Info.Fingerprint} anwenden?", "Widerruf anwenden")) return;
            await Task.Run(() => vault.ApplyRevocation(entry.Info.Fingerprint, OpenPgpKeyBackup.ReadBounded(ContactTransferFiles.CheckedLocalPath(path))));
        });
        var makeRevocation = Command("Widerrufszertifikat erstellen …", "Einen passphrasengeschützten privaten Schlüssel zum Erzeugen eines Widerrufs entsperren.", async entry =>
        {
            if (entry?.Private is null) return;
            if (await SaveContactPathAsync(dialog, "Widerrufszertifikat speichern", "Widerruf-" + entry.Info.Fingerprint, "asc", PgpFiles) is not { } path) return;
            var secret = await PgpSecretAsync(dialog, "Schlüssel für Widerruf entsperren", false);
            if (secret is null) return;
            try { await Task.Run(() => OpenPgpKeyBackup.SaveNewFile(ContactTransferFiles.CheckedLocalPath(path),
                OpenPgpKeys.Armor(OpenPgpKeys.CreateRevocation(entry.Material, secret)))); }
            finally { Array.Clear(secret); }
        });
        var toggle = Command("Aktivieren oder deaktivieren", "Die Verwendung des ausgewählten Schlüssels umschalten.", async entry =>
        {
            if (entry is not null && await ComposeConfirmAsync(dialog, "Schlüsselstatus ändern", entry.Info.Fingerprint, entry.Disabled ? "Aktivieren" : "Deaktivieren"))
                await Task.Run(() => vault.SetDisabled(entry.Info.Fingerprint, !entry.Disabled));
        });
        var remove = Command("Schlüssel entfernen …", "Den ausgewählten lokalen Schlüssel nach Bestätigung entfernen.", async entry =>
        {
            if (entry is not null && await ComposeConfirmAsync(dialog, "Schlüssel entfernen", $"Schlüssel {entry.Info.Fingerprint} aus dem Profil entfernen? Ohne Sicherung kann ein privater Schlüssel unwiederbringlich verloren gehen.", "Schlüssel entfernen"))
                await Task.Run(() => vault.Remove(entry.Info.Fingerprint));
        });
        var save = Command("Privaten Schlüssel verschlüsselt sichern …", "Eine gesonderte Sicherung mit eigenem Sicherungskennwort erstellen.", async entry =>
        {
            if (entry?.Private is null || await SaveContactPathAsync(dialog, "Verschlüsselte Schlüsselsicherung speichern", entry.Info.Fingerprint, "saarpgp", PgpBackups) is not { } path) return;
            var secret = await PgpSecretAsync(dialog, "Kennwort für die Schlüsselsicherung", true);
            if (secret is null) return;
            try { info.Text = "Schlüsselsicherung · SHA-256 " + await Task.Run(() => OpenPgpKeyBackup.Save(ContactTransferFiles.CheckedLocalPath(path), entry.Material, secret)); }
            finally { Array.Clear(secret); }
        });
        var restore = Command("Schlüsselsicherung wiederherstellen …", "Eine getrennte lokale Schlüsselsicherung mit ihrem Kennwort prüfen.", async _ =>
        {
            if (await PickContactPathAsync(dialog, "Verschlüsselte Schlüsselsicherung wählen", PgpBackups) is not { } path) return;
            var secret = await PgpSecretAsync(dialog, "Kennwort der Schlüsselsicherung", false);
            if (secret is null) return;
            try { await ImportPgpAsync(await Task.Run(() => OpenPgpKeyBackup.Read(ContactTransferFiles.CheckedLocalPath(path), secret))); }
            finally { Array.Clear(secret); }
        });
        async Task ImportPgpAsync(OpenPgpKeyMaterial material)
        {
            char[]? secret = null;
            try
            {
                if (!await ComposeConfirmAsync(dialog, "Schlüssel lokal übernehmen",
                    $"Fingerabdruck · {material.Info.Fingerprint}\n{string.Join("\n", material.Info.Identities)}\nNach dem Import bleibt die Adresse unbestätigt.", "Schlüssel übernehmen")) return;
                if (material.Private is not null && (secret = await PgpSecretAsync(dialog, "Passphrase des privaten Schlüssels", false)) is null) return;
                await Task.Run(() => vault.Add(material, secret));
                info.Text = "Schlüssel lokal übernommen. Die Identität muss separat bestätigt werden.";
            }
            finally
            {
                if (secret is not null) Array.Clear(secret);
                if (material.Private is { } privateData) CryptographicOperations.ZeroMemory(privateData);
            }
        }

        create.Classes.Add("primary");
        refreshActions = () =>
        {
            if (busy) return;
            var key = Selected();
            export.IsEnabled = confirm.IsEnabled = toggle.IsEnabled = revoke.IsEnabled = remove.IsEnabled = key is not null;
            makeRevocation.IsEnabled = save.IsEnabled = key?.Private is not null;
            details.IsVisible = key is not null;
        };
        picker.SelectionChanged += (_, _) => { Describe(); refreshActions(); };
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        dialog.Content = StackGrid("Auto,Auto,*,Auto,Auto,Auto,Auto", Text("Schlüssel werden ausschließlich lokal verwaltet. Ein angezeigter Fingerabdruck allein bestätigt keine Identität.", wrap: true),
            ComposeBar(create, import, restore),
            ListWithHint(picker, "Keine Schlüssel vorhanden", "Erstelle einen Schlüssel oder importiere einen vorhandenen Schlüssel."),
            new ScrollViewer { Content = details, MaxHeight = 140, IsVisible = true }, info,
            ComposeBar(export, confirm, toggle, makeRevocation, revoke, remove, save), Actions(CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(14);
        try { await ReloadAsync(); }
        catch (Exception error) when (ComposeProblem(error)) { info.Text = "Die geschützte Schlüsselablage konnte nicht gelesen werden."; }
        refreshActions();
        try { await dialog.ShowDialog(this); }
        finally
        {
            foreach (var entry in entries) if (entry.Private is { } key) CryptographicOperations.ZeroMemory(key);
        }
    }

    private async Task<bool> Alpha6PromptAsync(Window owner, string title, string help, string accept, Control[] fields)
    {
        var dialog = ComposeDialog("SaarOSS Mail · " + title, 655, Math.Clamp(235 + fields.Length * 34, 260, 610));
        var content = new StackPanel { Spacing = 7 };
        content.Children.Add(Text(help, wrap: true));
        foreach (var field in fields) content.Children.Add(field);
        var ok = Button(accept, "Mit den angezeigten Eingaben fortfahren.", () => Run(() => dialog.Close(true)));
        dialog.Content = StackGrid("*,Auto", ComposeScroll(content), Actions(Cancel(dialog), ok));
        ((Control)dialog.Content).Margin = new Thickness(14);
        return await dialog.ShowDialog<bool>(owner);
    }

    internal async Task<char[]?> PgpSecretAsync(Window owner, string title, bool repeat)
    {
        var input = new TextBox { PasswordChar = '●', MaxLength = 320 };
        var confirmation = new TextBox { PasswordChar = '●', MaxLength = 320 };
        Control[] controls = repeat ? [Field("Passphrase", input), Field("Wiederholen", confirmation)] : [Field("Passphrase", input)];
        try
        {
            if (!await Alpha6PromptAsync(owner, title, repeat ? "Eine neue Passphrase mit mindestens zwölf Zeichen eingeben und wiederholen."
                : "Die Passphrase wird nur für diesen Vorgang verwendet.", "Fortfahren", controls)) return null;
            if (input.Text is not { Length: > 0 } value || repeat && (value.Length < 12 || value != confirmation.Text))
                throw new InvalidDataException("Die Passphrase fehlt, ist zu kurz oder stimmt nicht mit der Wiederholung überein.");
            return value.ToCharArray();
        }
        finally { input.Text = confirmation.Text = ""; }
    }
}
