// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public interface IOfflineMailboxTransport
{
    Task<IOfflineMailboxSource> OpenOfflineSourceAsync(AccountConfig account, string path,
        CancellationToken token, CertificateConsentPrompt? prompt = null);
}

public sealed partial class ReadOnlyMailTransport : IOfflineMailboxTransport
{
    public async Task<IOfflineMailboxSource> OpenOfflineSourceAsync(AccountConfig account, string path,
        CancellationToken token, CertificateConsentPrompt? prompt = null)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused) throw new MailboxRequestException("Dieses Konto ist pausiert.");
        using var limit = Limited(token);
        var client = new ImapClient();
        var progress = new Steps();
        try
        {
            return await UseSlotAsync<IOfflineMailboxSource>(async () =>
            {
                await OpenAsync(client, account, false, null, progress, limit.Token, useStoredLogin: true, prompt).ConfigureAwait(false);
                var folder = await client.GetFolderAsync(path, limit.Token).ConfigureAwait(false);
                if (!StringComparer.Ordinal.Equals(folder.FullName, path)) throw new MailboxChangedException();
                await folder.OpenAsync(FolderAccess.ReadOnly, limit.Token).ConfigureAwait(false);
                return new OfflineSource(client, folder, account);
            }, limit.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && ExpectedFailure(error))
        {
            client.Dispose();
            throw new MailboxRequestException(progress.Failure(error, limit.IsCancellationRequested));
        }
        catch { client.Dispose(); throw; }
    }

    public Task<OfflineMailBody> ReadProtectedOriginalAsync(AccountConfig account, MessageIdentity identity,
        CancellationToken token, CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            if (identity.Mailbox.AccountId != account.Id || identity.Mailbox.Validity == 0 || identity.Uid == 0)
                throw new MailboxChangedException();
            var folder = await client.GetFolderAsync(identity.Mailbox.Path, ct).ConfigureAwait(false);
            if (!StringComparer.Ordinal.Equals(folder.FullName, identity.Mailbox.Path)) throw new MailboxChangedException();
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            using var source = new OfflineSource(client, folder, account, ownsClient: false);
            var item = new MailSummary { AccountId = account.Id, FolderPath = identity.Mailbox.Path, UidValidity = identity.Mailbox.Validity, Uid = identity.Uid };
            return await source.ContentAsync(item, new OfflineLimits { MaximumMessageBytes = 32 * 1024 * 1024 }, ct, protectedOnly: true).ConfigureAwait(false)
                ?? throw new InvalidDataException("Der geschützte MIME-Inhalt steht innerhalb der Größenbegrenzung nicht zur Verfügung.");
        }, token, prompt);

    private sealed class OfflineSource(ImapClient client, IMailFolder folder, AccountConfig account, bool ownsClient = true) : IOfflineMailboxSource
    {
        public uint UidValidity => folder.UidValidity;

        public async Task<uint[]> InventoryAsync(CancellationToken token)
        {
            OfflineNetwork.RequireOnline();
            if (folder.Count > 250_000) throw new InvalidDataException("Dieser Ordner überschreitet die Grenze von 250.000 Nachrichten pro Abgleich.");
            var received = await folder.SearchAsync(SearchQuery.All, token).ConfigureAwait(false);
            if (received.Count != folder.Count || received.Any(uid => !uid.IsValid))
                throw new InvalidDataException("Der Server hat keine vollständige UID-Liste geliefert.");
            return received.Select(uid => uid.Id).ToArray();
        }

        public async Task<MailSummary[]> SummariesAsync(uint[] uids, CancellationToken token)
        {
            OfflineNetwork.RequireOnline();
            var validity = folder.UidValidity;
            var summaries = await folder.FetchAsync(uids.Select(uid => new UniqueId(validity, uid)).ToArray(), OverviewFields, token).ConfigureAwait(false);
            EnsureMessageValidity(folder, validity);
            return summaries.Select(item => ToMailSummary(account, folder.FullName, validity, item)).ToArray();
        }

        public Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token) =>
            ContentAsync(item, limits, token, protectedOnly: false);

        internal async Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token, bool protectedOnly)
        {
            var (uid, summary) = await FindAsync(item, token).ConfigureAwait(false);
            var protectedMime = OpenPgpMime.IsEncrypted(summary.Body?.ContentType) || OpenPgpMime.IsSigned(summary.Body?.ContentType);
            if (!protectedMime && protectedOnly) throw new InvalidDataException("Die Nachricht verwendet kein erkennbares PGP/MIME mehr.");
            var headers = await ReadSafetyHeadersAsync(folder, uid, token).ConfigureAwait(false);
            if (protectedMime)
            {
                if (summary.Size is not { } size || size == 0 || size > limits.MaximumMessageBytes) return null;
                using var bounded = new BoundedTransferProgress(null, limits.MaximumMessageBytes, token);
                try
                {
                    using var original = await folder.GetStreamAsync(uid, 0, (int)size + 1, bounded.Token, bounded).ConfigureAwait(false);
                    if (bounded.SizeLimitExceeded || original.Length != size)
                        throw new InvalidDataException("Die empfangene OpenPGP-Größe weicht von der Ankündigung ab.");
                    var data = new byte[(int)size];
                    try
                    {
                        await original.ReadExactlyAsync(data, token).ConfigureAwait(false);
                        EnsureMessageValidity(folder, item.UidValidity);
                        return new(null, headers, data);
                    }
                    catch { CryptographicOperations.ZeroMemory(data); throw; }
                }
                catch (OperationCanceledException) when (bounded.SizeLimitExceeded)
                { throw new InvalidDataException("Eine OpenPGP-Nachricht hat ihre Übertragungsgrenze überschritten."); }
            }
            var safe = await ReadOrdinaryTextAsync(folder, uid, summary, token).ConfigureAwait(false);
            EnsureMessageValidity(folder, item.UidValidity);
            return new(safe with { CanRequestFormattedBody = summary.HtmlBody is { Octets: > 0 and <= MaxBodyBytes } }, headers);
        }

        public async Task<byte[]?> AttachmentAsync(MailSummary item, MailAttachmentInfo attachment, OfflineLimits limits, CancellationToken token)
        {
            if (limits.MaximumOneAttachmentBytes == 0 || limits.MaximumAttachmentBytes == 0 ||
                attachment.EncodedSize > limits.MaximumOneAttachmentBytes) return null;
            var (uid, summary) = await FindAsync(item, token).ConfigureAwait(false);
            if (OpenPgpMime.IsEncrypted(summary.Body?.ContentType) || OpenPgpMime.IsSigned(summary.Body?.ContentType)) return null;
            var part = summary.BodyParts?.OfType<BodyPartBasic>().SingleOrDefault(entry => entry.PartSpecifier == attachment.PartSpecifier);
            if (part is null || !(part.IsAttachment || !string.IsNullOrEmpty(part.FileName)) || part.Octets > limits.MaximumOneAttachmentBytes)
                return null;
            using var bounded = new BoundedTransferProgress(null, limits.MaximumOneAttachmentBytes, token);
            using var result = new MemoryStream();
            try
            {
                using var entity = await folder.GetBodyPartAsync(uid, part, bounded.Token, bounded).ConfigureAwait(false);
                if (bounded.SizeLimitExceeded || entity is not MimePart { Content: { } content }) return null;
                var output = new AttachmentLimitedWriteStream(result, limits.MaximumOneAttachmentBytes);
                await content.DecodeToAsync(output, token).ConfigureAwait(false);
                EnsureMessageValidity(folder, item.UidValidity);
                var bytes = result.ToArray();
                try { _ = AttachmentSafetyAnalyzer.Inspect(attachment.OriginalFileName, attachment.MimeType, bytes); }
                catch { CryptographicOperations.ZeroMemory(bytes); throw; }
                return bytes;
            }
            catch (OperationCanceledException) when (bounded.SizeLimitExceeded) { return null; }
            finally { CryptographicOperations.ZeroMemory(result.GetBuffer()); }
        }

        private async Task<(UniqueId Uid, IMessageSummary Row)> FindAsync(MailSummary item, CancellationToken token)
        {
            OfflineNetwork.RequireOnline();
            if (item.AccountId != account.Id || item.FolderPath != folder.FullName || item.UidValidity == 0 || item.Uid == 0)
                throw new MailboxChangedException();
            EnsureMessageValidity(folder, item.UidValidity);
            var uid = new UniqueId(item.UidValidity, item.Uid);
            var results = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure | MessageSummaryItems.Size, token).ConfigureAwait(false);
            var summary = results.SingleOrDefault(row => row.UniqueId == uid) ?? throw new InvalidDataException("Die Nachricht fehlt in der Serverantwort.");
            EnsureMessageValidity(folder, item.UidValidity);
            return (uid, summary);
        }

        public void Dispose() { if (ownsClient) client.Dispose(); }
    }
}
