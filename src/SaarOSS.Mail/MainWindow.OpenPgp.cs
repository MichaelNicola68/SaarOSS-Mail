// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Security.Cryptography;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private OpenPgpReadStatus? _readerOpenPgp;
    private MailAttachmentInfo[]? _readerOpenPgpAttachments;
    private bool HasReaderAttachments => ActionReader is { } message &&
        (_readerOpenPgpAttachments is null ? message.HasAttachments : _readerOpenPgpAttachments.Length > 0);

    private async void OpenPgpCenter_Click(object sender, RoutedEventArgs e) => await OpenPgpDesktop.OpenAsync(this, _accounts.ToArray());

    private async void DecryptOpenPgp_Click(object sender, RoutedEventArgs e)
    {
        if (_readerOpenPgp is not { Encrypted: true, Decrypted: false } || _selectedMessage is not { } item ||
            SourceAccount(item) is not { } account || IsProgramLocked) return;
        var unlock = OpenPgpDesktop.AskUnlock(this);
        if (unlock is null) return;
        try
        {
            await OpenMessageReaderAsync(item, token => _readingOffline || OfflineNetwork.IsOffline
                ? Task.Run(() =>
                {
                    var stored = OfflineDesktop.Store.Body(item.Identity);
                    if (stored?.CipherMime is not { } cipher) throw new System.IO.InvalidDataException("Diese OpenPGP-Nachricht wurde nicht vollständig lokal gespeichert.");
                    try { return MailService.ReadStoredOpenPgp(stored, unlock.Value.Material, unlock.Value.Passphrase, token); }
                    finally { CryptographicOperations.ZeroMemory(cipher); }
                }, token)
                : _mail.UnlockOpenPgpAsync(account, item, unlock.Value.Material, unlock.Value.Passphrase, token));
        }
        finally { Array.Clear(unlock.Value.Passphrase); }
    }

    private void SetOpenPgpReader(OpenPgpReadStatus? status, MailAttachmentInfo[]? attachments)
    {
        _readerOpenPgp = status;
        _readerOpenPgpAttachments = attachments;
        ReaderOpenPgpPanel.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        ProtectionOpenPgp.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        ProtectionOpenPgp.IsExpanded = false;
        if (status is null) return;
        DecryptOpenPgpButton.Visibility = status.Encrypted && !status.Decrypted ? Visibility.Visible : Visibility.Collapsed;
        ReaderOpenPgpStatus.Text = OpenPgpStatusText(status);
        ProtectionOpenPgpText.Text = OpenPgpStatusText(status) +
            (status.Fingerprint is { } fingerprint ? "\nSignaturschlüssel · " + fingerprint : "") +
            "\nEin gültiges Ergebnis ist kein Nachweis für ungefährliche Links oder Anhänge.";
    }

    private static string OpenPgpStatusText(OpenPgpReadStatus state)
    {
        var encryption = state.Encrypted ? state.Decrypted ? "OpenPGP · Ende zu Ende verschlüsselt, lokal entschlüsselt" :
            "OpenPGP · verschlüsselt, Inhalt noch gesperrt" : "OpenPGP";
        var signature = state.Signature switch
        {
            OpenPgpSignatureStatus.None when state.Encrypted && !state.Decrypted => "",
            OpenPgpSignatureStatus.None => " · keine kryptografische Signatur",
            OpenPgpSignatureStatus.UnknownKey => " · Signaturschlüssel unbekannt",
            OpenPgpSignatureStatus.Unconfirmed => " · Signatur gültig, Identität nicht bestätigt",
            OpenPgpSignatureStatus.Confirmed => " · Signatur gültig, Identität lokal bestätigt",
            OpenPgpSignatureStatus.Invalid => " · ungültige Signatur, Inhalt möglicherweise verändert",
            OpenPgpSignatureStatus.Expired => " · Signatur oder Schlüssel abgelaufen",
            OpenPgpSignatureStatus.Revoked => " · Signaturschlüssel widerrufen oder Widerruf nicht eindeutig prüfbar",
            _ => " · Prüfung nicht möglich"
        };
        return encryption + signature;
    }
}
