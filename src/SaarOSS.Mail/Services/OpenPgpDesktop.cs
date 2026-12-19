// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail.Services;

internal static class OpenPgpDesktop
{
    internal static OpenPgpVault Vault => new(Path.Combine(AppDataDirectory.Root, "SaarOSS Mail"), PlatformServices.Protection);

    internal static async Task OpenAsync(Window owner, AccountConfig[]? accounts = null, string? email = null)
    {
        if (System.Windows.Application.Current.MainWindow is MainWindow { IsProgramLocked: true }) return;
        accounts ??= (await new AccountStore().LoadAsync()).ToArray();
        new OpenPgpCenterWindow(Vault, accounts, email) { Owner = owner, Icon = owner.Icon }.ShowDialog();
    }

    internal static string Label(OpenPgpMode mode) => mode switch
    {
        OpenPgpMode.None => "Ohne Ende-zu-Ende-Schutz",
        OpenPgpMode.Encrypt => "Ende zu Ende verschlüsseln",
        OpenPgpMode.Sign => "Kryptografisch signieren",
        OpenPgpMode.EncryptAndSign => "Verschlüsseln und signieren",
        _ => "Ungültiger OpenPGP-Modus"
    };

    internal static (OpenPgpKeyMaterial Material, char[] Passphrase)? AskUnlock(Window owner)
    {
        OpenPgpEntry[] keys;
        try { keys = Vault.List().Where(entry => entry.Private is not null).ToArray(); }
        catch (Exception)
        {
            MessageBox.Show(owner, "Die geschützte OpenPGP-Schlüsselablage ist nicht verfügbar.", "OpenPGP", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (keys.Length == 0)
        {
            MessageBox.Show(owner, "Importiere zuerst den passenden privaten Schlüssel im Verschlüsselungszentrum.", "Kein privater Schlüssel", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        var choices = new ComboBox { ItemsSource = keys.Select(entry => new KeyChoice(entry)).ToArray(),
            DisplayMemberPath = nameof(KeyChoice.Label), SelectedIndex = 0, ToolTip = "Passenden privaten Schlüssel anhand von Adresse und Fingerabdruck auswählen." };
        if (!OpenPgpCenterWindow.Prompt(owner, "OpenPGP-Inhalt entsperren", "Der Schlüssel wird nur für diesen Vorgang entsperrt.",
                "Schlüssel auswählen", ("Privater Schlüssel", choices)) || choices.SelectedItem is not KeyChoice selected) return null;
        var passphrase = OpenPgpCenterWindow.AskSecret(owner, "OpenPGP-Inhalt entsperren", "Gib die Passphrase für den ausgewählten privaten Schlüssel ein.");
        return passphrase is null ? null : (selected.Entry.Material, passphrase);
    }

    private sealed record KeyChoice(OpenPgpEntry Entry)
    {
        public string Label => Entry.Info.Identities.First() + " · " + Entry.Info.Fingerprint;
        public override string ToString() => Label;
    }
}
