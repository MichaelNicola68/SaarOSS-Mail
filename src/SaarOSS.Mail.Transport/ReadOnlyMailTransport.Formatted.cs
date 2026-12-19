// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MimeKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public sealed partial class ReadOnlyMailTransport
{
    public Task<RichMailContent> ReadFormattedAsync(AccountConfig account, MessageIdentity identity, CancellationToken token,
        CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var (folder, uid, summary) = await OpenReadContextAsync(client, account, identity, ct).ConfigureAwait(false);
            if (summary.Body?.ContentType is not { } mime || OpenPgpMime.IsEncrypted(mime) || OpenPgpMime.IsSigned(mime) ||
                summary.HtmlBody is not { IsAttachment: false, Octets: > 0 and <= MaxBodyBytes } htmlPart)
                throw new MailboxRequestException("Für diese Nachricht ist kein formatierter Text innerhalb der sicheren Größenbegrenzung verfügbar.");

            using var transfer = new BoundedTransferProgress(null, MaxBodyBytes + 64 * 1024, ct);
            try
            {
                using var entity = await folder.GetBodyPartAsync(uid, htmlPart, transfer.Token, transfer).ConfigureAwait(false);
                if (transfer.SizeLimitExceeded || entity is not TextPart { IsHtml: true, IsAttachment: false } text)
                    throw new MailboxRequestException("Der formatierte Textteil konnte nicht sicher gelesen werden.");
                var html = text.Text ?? "";
                var related = FindRelatedContainer(summary.Body, htmlPart);
                var images = await ReadRelatedImagesAsync(folder, uid, related, SafeMailHtml.IncomingImageReferences(html), ct).ConfigureAwait(false);
                EnsureMessageValidity(folder, identity.Mailbox.Validity);
                return SafeMailHtml.ImportIncoming(html, images);
            }
            catch (OperationCanceledException) when (transfer.SizeLimitExceeded)
            {
                throw new MailboxRequestException("Der formatierte Textabruf hat die Übertragungsgrenze überschritten.");
            }
        }, token, prompt);

    private static BodyPartMultipart? FindRelatedContainer(BodyPart? node, BodyPartText selected, int depth = 0)
    {
        if (depth >= 24 || node is not BodyPartMultipart multipart) return null;
        if (multipart.ContentType.IsMimeType("multipart", "related") &&
            multipart.BodyParts.Any(child => ReferenceEquals(child, selected)))
            return multipart;
        foreach (var child in multipart.BodyParts)
            if (FindRelatedContainer(child, selected, depth + 1) is { } enclosing) return enclosing;
        return null;
    }

    private static async Task<Dictionary<string, EmbeddedMailImage>> ReadRelatedImagesAsync(IMailFolder folder, UniqueId uid,
        BodyPartMultipart? related, string[] references, CancellationToken token)
    {
        var images = new Dictionary<string, EmbeddedMailImage>(StringComparer.Ordinal);
        if (related is null || references.Length == 0) return images;
        var total = 0;
        foreach (var id in references)
        {
            var matching = related.BodyParts.OfType<BodyPartBasic>()
                .Where(part => MimeContentId(part.ContentId) == id).Take(2).ToArray();
            var limit = Math.Min(SafeMailHtml.MaximumImageBytes, SafeMailHtml.MaximumImageTotal - total);
            var encodedLimit = 2L * limit + 16 * 1024;
            if (limit == 0 || matching is not [var part] || part.IsAttachment || part.Octets == 0 ||
                part.Octets > encodedLimit || !part.ContentType.IsMimeType("image", "png")) continue;
            using var transfer = new BoundedTransferProgress(null, encodedLimit, token);
            try
            {
                using var entity = await folder.GetBodyPartAsync(uid, part, transfer.Token, transfer).ConfigureAwait(false);
                if (transfer.SizeLimitExceeded) break;
                if (entity is not MimePart { IsAttachment: false, Content: { } source } image ||
                    !image.ContentType.IsMimeType("image", "png") || MimeContentId(image.ContentId) != id) continue;
                using var bytes = new MemoryStream();
                using var bounded = new AttachmentLimitedWriteStream(bytes, limit);
                await source.DecodeToAsync(bounded, token).ConfigureAwait(false);
                var png = bytes.ToArray();
                var size = MailImageRules.Validate(png);
                if (size.Width <= 2 || size.Height <= 2) continue;
                images.Add(id, new EmbeddedMailImage(Guid.NewGuid(), png));
                total += png.Length;
            }
            catch (OperationCanceledException) when (transfer.SizeLimitExceeded) { break; }
            catch (InvalidDataException) { /* Aus der MIME-Nachricht wird nur gültiges, begrenztes PNG freigegeben. */ }
        }
        return images;
    }

    private static string? MimeContentId(string? value)
    {
        // MailKit's BODYSTRUCTURE retains the brackets from the MIME Content-ID header.
        if (value is { Length: > 2 } && value[0] == '<' && value[^1] == '>') value = value[1..^1];
        return SafeMailHtml.IncomingContentId(value);
    }
}
