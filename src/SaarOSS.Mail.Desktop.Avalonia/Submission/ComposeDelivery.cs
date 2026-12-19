// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

internal static class ComposeDelivery
{
    internal static async Task<OutgoingResult> SubmitAsync(OutgoingDraft draft, OutgoingReview review, OutgoingDraftStore store,
        ReadOnlyMailTransport transport, CancellationToken token, CertificateConsentPrompt? prompt, Func<string>? keyRevision = null)
    {
        OfflineNetwork.RequireOnline();
        if (review.Account is not { Paused: false } account || account.Authentication == AccountAuthentication.OAuth)
            throw new InvalidOperationException("Das ausgewählte Konto steht für den Versand nicht zur Verfügung.");
        string? failure = null;
        var result = await OutgoingDelivery.SubmitAsync(draft, review, store, async () =>
        {
            try { return new SmtpSubmission(await transport.ConnectSubmissionAsync(account, token, prompt), token); }
            catch (MailboxRequestException error) { failure = error.Message; throw; }
        }, message => transport.SaveSubmittedCopyAsync(account, message, token, prompt), keyRevision);
        return failure is null ? result : result with
        {
            Detail = "Die Nachricht wurde nicht übergeben. " + failure + (result.Draft.State == OutgoingState.Submitting
                ? " Der lokale Eintrag bleibt vorsorglich gesperrt." : "")
        };
    }

    internal sealed class SmtpSubmission(SmtpClient client, CancellationToken token) : IOutgoingTransport
    {
        public async Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients)
        {
            OfflineNetwork.RequireOnline();
            token.ThrowIfCancellationRequested();
            if (!client.IsSecure || !client.IsAuthenticated)
                throw new InvalidOperationException("Eine bestätigte verschlüsselte SMTP-Anmeldung ist erforderlich.");
            if (message.Bcc.Count != 0 || message.Headers.Contains(HeaderId.ResentBcc))
                throw new InvalidOperationException("Die Nachricht enthält ein unzulässiges BCC-Kopffeld.");
            await client.SendAsync(FormatOptions.Default, message, sender, recipients, token);
        }

        public async Task DisconnectAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await client.DisconnectAsync(true, timeout.Token);
        }

        public void Dispose() => client.Dispose();
    }
}
