// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Avalonia.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private MessageIdentity? _pgpReader;
    private OpenPgpReadStatus? _readerPgpStatus;

    private async Task UnlockReaderAsync()
    {
        var archive = _archive;
        if (_contactHeader is not { } header || archive is null && header.OpenPgpMimeEncrypted != true && !header.OpenPgpMimeSigned)
        {
            await ComposeMessageAsync(this, "OpenPGP", "Wähle zuerst eine OpenPGP-Nachricht oder eine geschützte Offline-Kopie.");
            return;
        }
        var identity = header.Identity;
        var status = Text("Das Original wird für die lokale Prüfung geladen.", wrap: true);
        var progress = ComposeDialog("SaarOSS Mail · OpenPGP-Inhaltsprüfung", 570, 245);
        using var request = new CancellationTokenSource();
        progress.Closed += (_, _) => request.Cancel();
        progress.Content = StackGrid("*,Auto", status, Actions(Cancel(progress)));
        var shown = progress.ShowDialog(this);
        OfflineMailBody? record = null;
        try
        {
            record = await LoadProtectedAsync(progress, identity, request.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (ComposeProblem(error) || error is MailboxRequestException)
        { status.Text = "Das originale OpenPGP-MIME ist nicht verfügbar. " + UserMessageFormatter.ToGerman(error); await shown; return; }
        finally
        {
            if (progress.IsVisible && (record is not null || request.IsCancellationRequested)) progress.Close();
        }
        await shown;
        if (record.CipherMime is not { } cipher) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var token = timeout.Token;
            var opened = await WithOpenPgpKeyAsync(this, cipher, token,
                (keys, material, secret) => Task.Run(() => ProtectedMessageReader.Read(cipher, keys, material, secret, token), token));
            if (opened is null || _contactHeader?.Identity != identity || _closing || IsProgramLocked) return;
            var view = CopyWithAttachments(header, opened.OpenPgpAttachments ?? []);
            var contactIndex = await LoadContactIndexAsync();
            if (_contactHeader?.Identity != identity || _closing || IsProgramLocked) return;
            var report = await Task.Run(() => DescribeContent(view, new(opened, record.SafetyHeaders), false, contactIndex), token);
            if (_contactHeader?.Identity != identity || _closing || IsProgramLocked) return;
            _pgpReader = identity;
            _readerPgpStatus = opened.OpenPgp;
            _readerSecurity = report;
            _contactEvidence = record.SafetyHeaders;
            _body.Text = ReadableMessageText(report);
            _body.CaretIndex = 0;
            _safety.Text = report.Summary + " · " + DescribePgp(opened.OpenPgp);
            _evidence.Text = DescribePgp(opened.OpenPgp) + "\n" + report.Details;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (ComposeProblem(error))
        {
            if (_contactHeader?.Identity == identity) await ComposeMessageAsync(this, "OpenPGP-Inhalt nicht freigegeben",
                "Der Inhalt konnte nicht lokal freigegeben werden. Prüfe den passenden privaten Schlüssel, die Passphrase und die Integrität der Nachricht.");
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static MailSummary CopyWithAttachments(MailSummary original, MailAttachmentInfo[] parts) => new()
    {
        AccountId = original.AccountId, AccountName = original.AccountName, AccountColor = original.AccountColor,
        FolderPath = original.FolderPath, Uid = original.Uid, UidValidity = original.UidValidity,
        Sender = original.Sender, SenderAddress = original.SenderAddress, Subject = original.Subject, Date = original.Date,
        Recipients = original.Recipients, Attachments = parts, AttachmentNames = parts.Select(item => item.OriginalFileName).ToArray(),
        OpenPgpMimeEncrypted = original.OpenPgpMimeEncrypted, OpenPgpMimeSigned = original.OpenPgpMimeSigned, Size = original.Size
    };

    private async Task<OfflineMailBody> LoadProtectedAsync(Window owner, MessageIdentity identity, CancellationToken token)
    {
        if (_archive is { } archive)
        {
            await _storeAccess.WaitAsync(token);
            try
            {
                if (!ReferenceEquals(_archive, archive)) throw new InvalidDataException("Der Offline-Nachrichtenspeicher wurde geschlossen.");
                return await Task.Run(() => archive.Store.Body(identity), token) is { CipherMime: not null } record ? record :
                    throw new InvalidDataException("Das originale OpenPGP-MIME fehlt in der lokalen Kopie.");
            }
            finally { _storeAccess.Release(); }
        }
        var account = _liveAccounts.FirstOrDefault(item => item.Id == identity.Mailbox.AccountId);
        if (account is not null && await ReadCachedBodyAsync(account, identity, token, original: true) is
            { Body: { CipherMime: not null } cached }) return cached;
        if (!CanConnect || _transport is not ReadOnlyMailTransport transport || account is null || account.Paused)
            throw new InvalidOperationException("Das Konto ist offline oder nicht verfügbar.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token, token);
        return await transport.ReadProtectedOriginalAsync(account, identity, request.Token, CertificatePromptFor(owner, account.Email));
    }

    private async Task<T?> WithOpenPgpKeyAsync<T>(Window owner, byte[] cipher, CancellationToken token,
        Func<OpenPgpIdentity[], OpenPgpKeyMaterial?, char[]?, Task<T>> work) where T : class
    {
        var vault = OpenPgpStore;
        var verification = await Task.Run(vault.VerificationKeys, token);
        if (!await Task.Run(() => ProtectedMessageReader.RequiresPrivateKey(cipher, token), token))
            return await work(verification, null, null);
        var all = await Task.Run(vault.List, token);
        var keys = all.Where(item => item.Private is not null && !item.Disabled).ToArray();
        char[]? secret = null;
        try
        {
            if (keys.Length == 0) throw new InvalidDataException("Kein aktiver privater Schlüssel vorhanden.");
            var options = new ComboBox
            {
                ItemsSource = keys.Select(item => item.Info.Identities.FirstOrDefault() + " · " + item.Info.Fingerprint).ToArray(),
                SelectedIndex = 0
            };
            Configure(options, "Privater OpenPGP-Schlüssel", "Den zum Empfänger passenden privaten Schlüssel für diesen Vorgang auswählen.");
            if (!await Alpha6PromptAsync(owner, "Privaten OpenPGP-Schlüssel auswählen",
                "Der Entschlüsselungsschlüssel wird nur für diesen Vorgang entsperrt.", "Schlüssel auswählen", [options]) || options.SelectedIndex < 0) return null;
            secret = await PgpSecretAsync(owner, "OpenPGP-Passphrase", false);
            return secret is null ? null : await work(verification, keys[options.SelectedIndex].Material, secret);
        }
        finally
        {
            if (secret is not null) Array.Clear(secret);
            foreach (var item in all) if (item.Private is { } privateData) CryptographicOperations.ZeroMemory(privateData);
        }
    }

    private async Task<byte[]?> LoadPgpAttachmentAsync(Window owner, MessageIdentity identity, MailAttachmentInfo part, CancellationToken token)
    {
        if (_pgpReader != identity) throw new InvalidDataException("Öffne zuerst die zugehörige OpenPGP-Nachricht erneut.");
        var record = await LoadProtectedAsync(owner, identity, token);
        var cipher = record.CipherMime ?? throw new InvalidDataException("Das originale OpenPGP-MIME fehlt.");
        try
        {
            return await WithOpenPgpKeyAsync(owner, cipher, token, (keys, material, secret) =>
                Task.Run(() => ProtectedMessageReader.ReadAttachmentAsync(cipher, part, keys, material, secret, token), token));
        }
        finally { CryptographicOperations.ZeroMemory(cipher); }
    }

    private static string DescribePgp(OpenPgpReadStatus? status) => status is null ? "OpenPGP ungeprüft" :
        (status.Decrypted ? "OpenPGP-Integrität bestätigt · " : "") + (status.Signature switch
        {
            OpenPgpSignatureStatus.Confirmed => "Signatur gültig und Schlüsseladresse bestätigt",
            OpenPgpSignatureStatus.Unconfirmed => "Signatur mathematisch gültig · Schlüsselidentität unbestätigt",
            OpenPgpSignatureStatus.UnknownKey => "Signaturschlüssel unbekannt",
            OpenPgpSignatureStatus.Invalid => "Signatur ungültig · Inhalt gesperrt",
            OpenPgpSignatureStatus.Expired => "Signaturschlüssel abgelaufen",
            OpenPgpSignatureStatus.Revoked => "Signaturschlüssel widerrufen",
            OpenPgpSignatureStatus.Unsupported => "Signaturformat nicht unterstützt",
            _ => "Keine Signatur nachgewiesen"
        }) + (status.Fingerprint is { Length: > 0 } fingerprint ? " · " + fingerprint : "");
}
