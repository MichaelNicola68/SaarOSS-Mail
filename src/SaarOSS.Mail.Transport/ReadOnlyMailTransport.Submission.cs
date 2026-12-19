// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public sealed partial class ReadOnlyMailTransport
{
    internal async Task<SmtpClient> ConnectSubmissionAsync(AccountConfig account, CancellationToken token, CertificateConsentPrompt? prompt)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused) throw new MailboxRequestException("Dieses Konto ist pausiert.");
        using var limit = Limited(token);
        var progress = new Steps();
        var client = new SmtpClient();
        try
        {
            await UseSlotAsync(async () =>
            {
                await OpenAsync(client, account, true, null, progress, limit.Token, useStoredLogin: true, prompt).ConfigureAwait(false);
                return true;
            }, limit.Token).ConfigureAwait(false);
            return client;
        }
        catch (Exception error) when (ExpectedFailure(error))
        {
            client.Dispose();
            throw new MailboxRequestException(progress.Failure(error, limit.IsCancellationRequested));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal Task SaveSubmittedCopyAsync(AccountConfig account, MimeMessage message, CancellationToken token, CertificateConsentPrompt? prompt) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var sent = FindSpecialFolder(client, SpecialFolder.Sent)
                ?? throw new MailboxRequestException("Der Server meldet keinen bestätigten Gesendet-Ordner.");
            var folder = Describe(client, sent);
            if (!folder.Selectable || folder.Role != MailboxRole.Sent)
                throw new MailboxRequestException("Der bestätigte Gesendet-Ordner ist nicht verfügbar.");
            OfflineNetwork.RequireOnline();
            await sent.AppendAsync(message, MessageFlags.Seen, ct).ConfigureAwait(false);
            return true;
        }, token, prompt);
}
