// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public interface IOutgoingTransport : IDisposable
{
    Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients);
    Task DisconnectAsync();
}

public sealed record OutgoingResult(OutgoingDraft Draft, OutgoingState State, bool? CopySaved, string Detail);

public static class OutgoingDelivery
{
    public static async Task<OutgoingResult> SubmitAsync(OutgoingDraft draft, OutgoingReview review, OutgoingDraftStore store,
        Func<Task<IOutgoingTransport>> connectAndAuthenticate, Func<MimeMessage, Task> saveSentCopy, Func<string>? keyRevision = null)
    {
        if (!review.CanSend || review.Account!.Id != draft.AccountId || draft.State != OutgoingState.Editable)
            throw new InvalidOperationException("Die Versandprüfung erlaubt keine Übergabe.");
        if (draft.OpenPgp != OpenPgpMode.None && (review.Approved is null || review.OpenPgp != draft.OpenPgp || review.KeyPlan is null ||
            keyRevision is null || keyRevision() != review.KeyPlan.Revision))
            throw new InvalidOperationException("Die OpenPGP-Schlüsselauswahl wurde nicht bestätigt oder inzwischen geändert. Prüfe die Nachricht erneut.");
        using var preparedLocally = review.Approved is null ? Prepare(review) : null;
        var prepared = review.Approved ?? preparedLocally!;
        if (!prepared.Matches(draft))
            throw new InvalidOperationException("Die Nachricht wurde seit der Prüfung verändert. Prüfe und bestätige sie erneut.");
        using var message = prepared.OpenMessage();
        VerifyProtection(message, draft.OpenPgp);
        var recipients = prepared.Recipients();
        // Commit the lock before calling any SMTP function. Recovery keeps ambiguous drafts locked.
        var locked = store.Begin(draft, message.MessageId ?? throw new InvalidOperationException("Die Nachrichtenkennung fehlt."));
        var durable = locked;
        var localSaved = true;

        IOutgoingTransport transport;
        try { transport = await connectAndAuthenticate(); }
        catch (Exception error)
        {
            Record(OutgoingState.Editable);
            return new(durable, OutgoingState.Editable, null,
                "Die Nachricht wurde nicht übergeben. Die Verbindung oder SMTP-Anmeldung ist fehlgeschlagen. " +
                UserMessageFormatter.ToGerman(error) + StorageNote());
        }

        try
        {
            if (review.KeyPlan is { } plan && keyRevision?.Invoke() != plan.Revision)
            {
                Record(OutgoingState.Editable);
                await CloseTransportAsync(transport);
                return new(durable, OutgoingState.Editable, null,
                    "Die OpenPGP-Schlüsselauswahl hat sich geändert. Es wurde keine Nachricht übergeben." + StorageNote());
            }
            await transport.SubmitAsync(message, (MailboxAddress)message.From[0], recipients);
        }
        catch (Exception)
        {
            Record(OutgoingState.Uncertain);
            await CloseTransportAsync(transport);
            return new(durable, OutgoingState.Uncertain, null,
                "Während der SMTP-Übergabe ist die Verbindung oder Serverantwort fehlgeschlagen. Die Nachricht könnte angenommen worden sein. Prüfe den Versandstatus anhand der Nachrichtenkennung." + StorageNote());
        }

        // The server has accepted the message. QUIT and the IMAP copy cannot change that fact.
        Record(OutgoingState.Accepted, knownRecipients: recipients.Select(mailbox => mailbox.Address));
        await CloseTransportAsync(transport);
        var copySaved = false;
        try
        {
            // BCC is stored only in the sender's copy after SMTP has finished.
            message.Bcc.AddRange(prepared.BlindCopy());
            await saveSentCopy(message);
            copySaved = true;
        }
        catch (Exception) { }
        Record(OutgoingState.Accepted, copySaved, recipients.Select(mailbox => mailbox.Address));
        return new(durable, OutgoingState.Accepted, copySaved, copySaved
            ? "Der SMTP-Server hat die Nachricht angenommen. Die Gesendet-Kopie wurde gespeichert." + StorageNote()
            : "Der SMTP-Server hat die Nachricht angenommen. Die Gesendet-Kopie wurde nicht bestätigt. Ein erneuter Versand könnte die Nachricht doppelt zustellen." + StorageNote());

        void Record(OutgoingState state, bool? copy = null, IEnumerable<string>? knownRecipients = null)
        {
            try { durable = store.Finish(durable, state, copy, knownRecipients); localSaved = true; }
            catch (Exception) { localSaved = false; }
        }

        string StorageNote() => localSaved ? "" : " Der lokale Endzustand konnte nicht gespeichert werden. Der Entwurf bleibt vorsorglich gesperrt.";
    }

    private static async Task CloseTransportAsync(IOutgoingTransport transport)
    {
        try { await transport.DisconnectAsync(); }
        catch (Exception) { }
        finally
        {
            try { transport.Dispose(); }
            catch (Exception) { }
        }
    }

    public static MimeMessage BuildMessage(OutgoingReview review)
    {
        if (!review.CanSend) throw new InvalidOperationException("Die Versandprüfung enthält Sperrgründe.");
        return OutgoingMime.Build(new MailboxAddress(review.Account!.DisplayName, review.Account.Email), review.To, review.Cc,
            review.Subject, review.Body, review.Formatted, review.Files);
    }

    public static ApprovedMail Prepare(OutgoingReview review, char[]? passphrase = null)
    {
        using var message = BuildMessage(review);
        if (review.OpenPgp != OpenPgpMode.None)
        {
            var plan = review.KeyPlan ?? throw new InvalidDataException("Die OpenPGP-Schlüsselauswahl fehlt.");
            if (plan.Mode != review.OpenPgp) throw new InvalidDataException("Der erwartete OpenPGP-Modus hat sich geändert.");
            var signer = plan.Signer is { } item && passphrase is not null
                ? new OpenPgpSigner(item.Material, review.Account!.Email, passphrase) : null;
            var plain = message.Body ?? throw new InvalidDataException("Der Nachrichteninhalt fehlt.");
            var protectedBody = OpenPgpMime.Protect(plain, plan.Mode, plan.Recipients, signer, review.Bcc.Length > 0);
            message.Body = protectedBody;
            if (OpenPgpMime.IsEncrypted(protectedBody.ContentType)) plain.Dispose();
            VerifyProtection(message, plan.Mode);
        }
        return new(message, review.Recipients, review.Bcc, review.DraftDigest);
    }

    private static void VerifyProtection(MimeMessage message, OpenPgpMode mode)
    {
        var type = message.Body?.ContentType ?? throw new InvalidDataException("Der vorbereitete Nachrichteninhalt fehlt.");
        var valid = mode switch
        {
            OpenPgpMode.None => !OpenPgpMime.IsEncrypted(type) && !OpenPgpMime.IsSigned(type),
            OpenPgpMode.Sign => OpenPgpMime.IsSigned(type),
            OpenPgpMode.Encrypt or OpenPgpMode.EncryptAndSign => OpenPgpMime.IsEncrypted(type),
            _ => false
        };
        if (!valid) throw new InvalidDataException("Der vorbereitete Inhalt stimmt nicht mit dem bestätigten OpenPGP-Modus überein.");
    }
}
