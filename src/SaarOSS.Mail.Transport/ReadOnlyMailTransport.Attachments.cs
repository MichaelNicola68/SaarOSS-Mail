// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using MailKit;
using MimeKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public sealed partial class ReadOnlyMailTransport
{
    public Task<byte[]> ReadAttachmentAsync(AccountConfig account, MessageIdentity identity, MailAttachmentInfo requested,
        IProgress<AttachmentDownloadProgress>? progress, CancellationToken token, CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            if (identity.Mailbox.AccountId != account.Id || identity.Mailbox.Validity == 0 || identity.Uid == 0)
                throw new MailboxChangedException();
            if (!AttachmentSafetyAnalyzer.IsSizeWithinLimit(requested.EncodedSize) || requested.EncodedSize == 0 ||
                requested.PartSpecifier is not { Length: > 0 and <= 80 } ||
                requested.PartSpecifier.Any(character => !char.IsAsciiDigit(character) && character != '.'))
                throw new InvalidDataException("Anhangkennung oder Größe konnte nicht sicher bestätigt werden.");
            var folder = await client.GetFolderAsync(identity.Mailbox.Path, ct).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            if (!StringComparer.Ordinal.Equals(folder.FullName, identity.Mailbox.Path)) throw new MailboxChangedException();
            EnsureMessageValidity(folder, identity.Mailbox.Validity);
            var uid = new UniqueId(identity.Mailbox.Validity, identity.Uid);
            var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, ct).ConfigureAwait(false);
            var part = summaries.SingleOrDefault(summary => summary.UniqueId == uid)?.BodyParts?.OfType<BodyPartBasic>()
                .SingleOrDefault(item => item.PartSpecifier == requested.PartSpecifier && (item.IsAttachment || !string.IsNullOrWhiteSpace(item.FileName)));
            if (part is null || part.Octets != requested.EncodedSize || part.Octets == 0 ||
                !AttachmentSafetyAnalyzer.IsSizeWithinLimit(part.Octets) ||
                !string.Equals(part.ContentType?.MimeType, requested.MimeType, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(part.FileName) && !string.Equals(part.FileName, requested.OriginalFileName, StringComparison.Ordinal))
                throw new InvalidDataException("Die Anhangsangaben haben sich geändert. Lade die Nachrichtenübersicht neu.");
            EnsureMessageValidity(folder, identity.Mailbox.Validity);
            using var transfer = new BoundedTransferProgress(progress, AttachmentSafetyAnalyzer.MaximumAttachmentBytes, ct);
            MimeEntity entity;
            try { entity = await folder.GetBodyPartAsync(uid, part, transfer.Token, transfer).ConfigureAwait(false); }
            catch (OperationCanceledException) when (transfer.SizeLimitExceeded)
            { throw new InvalidDataException("Der übertragene Anhang hat die Grenze von 20 MiB überschritten."); }
            if (transfer.SizeLimitExceeded) throw new InvalidDataException("Der übertragene Anhang ist zu groß.");
            using (entity)
            using (var buffer = new MemoryStream())
            {
                var output = new AttachmentLimitedWriteStream(buffer, AttachmentSafetyAnalyzer.MaximumAttachmentBytes);
                if (entity is MimePart { Content: { } content }) await content.DecodeToAsync(output, ct).ConfigureAwait(false);
                else if (entity is MessagePart { Message: { } message }) await message.WriteToAsync(output, ct).ConfigureAwait(false);
                else throw new InvalidDataException("Dieser MIME-Anhang kann nicht sicher gespeichert werden.");
                ct.ThrowIfCancellationRequested();
                EnsureMessageValidity(folder, identity.Mailbox.Validity);
                return buffer.ToArray();
            }
        }, token, prompt);
}
