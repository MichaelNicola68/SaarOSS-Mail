// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class MailService
{
    internal async Task<IOfflineMailboxSource> OpenOfflineSourceAsync(AccountConfig account, string path, CancellationToken token)
    {
        var client = await ConnectImapAsync(account, token);
        try
        {
            var folder = await client.GetFolderAsync(path, token);
            if (folder.FullName != path) throw new InvalidDataException("Der Server hat einen anderen Ordner geliefert.");
            await folder.OpenAsync(FolderAccess.ReadOnly, token);
            return new ImapOfflineSource(client, folder, account);
        }
        catch { client.Dispose(); throw; }
    }

    private sealed class ImapOfflineSource(ImapClient client, IMailFolder folder, AccountConfig account) : IOfflineMailboxSource
    {
        public uint UidValidity => folder.UidValidity;

        public async Task<uint[]> InventoryAsync(CancellationToken token)
        {
            OfflineNetwork.RequireOnline();
            if (folder.Count > 250000) throw new InvalidDataException("Dieser Ordner überschreitet die Grenze von 250.000 Nachrichten pro Abgleich.");
            var received = await folder.SearchAsync(SearchQuery.All, token);
            if (received.Count != folder.Count || received.Any(uid => !uid.IsValid))
                throw new InvalidDataException("Der Server hat keine vollständige UID-Liste geliefert.");
            return received.Select(uid => uid.Id).ToArray();
        }

        public async Task<MailSummary[]> SummariesAsync(uint[] uids, CancellationToken token)
        {
            OfflineNetwork.RequireOnline();
            var validity = folder.UidValidity;
            var summaries = await folder.FetchAsync(uids.Select(uid => new UniqueId(validity, uid)).ToArray(), OverviewFields, token);
            EnsureMessageValidity(folder, validity);
            return summaries.Select(item => ToMailSummary(account, folder.FullName, validity, item)).ToArray();
        }

        public async Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token)
        {
            var (uid, summary) = await FindAsync(item, token);
            var headers = await ReadSafetyHeadersAsync(folder, uid, token);
            if (OpenPgpMime.IsEncrypted(summary.Body?.ContentType) || OpenPgpMime.IsSigned(summary.Body?.ContentType))
            {
                if (summary.Size is not { } size || size <= 0 || size > limits.MaximumMessageBytes) return null;
                using var bounded = new BoundedTransferProgress(null, limits.MaximumMessageBytes, token);
                try
                {
                    using var original = await folder.GetStreamAsync(uid, 0, (int)size + 1, bounded.Token, bounded);
                    if (bounded.SizeLimitExceeded || original.Length != size)
                        throw new InvalidDataException("Die empfangene OpenPGP-Größe weicht von der Ankündigung ab.");
                    var data = new byte[(int)size];
                    await original.ReadExactlyAsync(data, token);
                    EnsureMessageValidity(folder, item.UidValidity);
                    return new(null, headers, data);
                }
                catch (OperationCanceledException) when (bounded.SizeLimitExceeded)
                { throw new InvalidDataException("Eine OpenPGP-Nachricht hat ihre Übertragungsgrenze überschritten."); }
            }
            var safe = await ReadOrdinaryTextAsync(folder, uid, summary, token);
            EnsureMessageValidity(folder, item.UidValidity);
            return new(safe, headers);
        }

        public async Task<byte[]?> AttachmentAsync(MailSummary item, MailAttachmentInfo attachment, OfflineLimits limits, CancellationToken token)
        {
            if (limits.MaximumOneAttachmentBytes == 0 || limits.MaximumAttachmentBytes == 0 ||
                attachment.EncodedSize > limits.MaximumOneAttachmentBytes) return null;
            var (uid, summary) = await FindAsync(item, token);
            if (OpenPgpMime.IsEncrypted(summary.Body?.ContentType) || OpenPgpMime.IsSigned(summary.Body?.ContentType)) return null;
            var part = summary.BodyParts?.OfType<BodyPartBasic>().SingleOrDefault(entry => entry.PartSpecifier == attachment.PartSpecifier);
            if (part is null || !(part.IsAttachment || !string.IsNullOrEmpty(part.FileName)) || part.Octets > limits.MaximumOneAttachmentBytes)
                return null;
            using var bounded = new BoundedTransferProgress(null, limits.MaximumOneAttachmentBytes, token);
            using var result = new MemoryStream();
            try
            {
                using var entity = await folder.GetBodyPartAsync(uid, part, bounded.Token, bounded);
                if (entity is not MimePart { Content: { } content }) return null;
                var output = new AttachmentLimitedWriteStream(result, limits.MaximumOneAttachmentBytes);
                await content.DecodeToAsync(output, token);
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
            EnsureMessageValidity(folder, item.UidValidity);
            var uid = new UniqueId(item.UidValidity, item.Uid);
            var results = await folder.FetchAsync([uid], MessageSummaryItems.BodyStructure | MessageSummaryItems.Size, token);
            var summary = results.SingleOrDefault(row => row.UniqueId == uid) ?? throw new InvalidDataException("Die Nachricht fehlt in der Serverantwort.");
            EnsureMessageValidity(folder, item.UidValidity);
            return (uid, summary);
        }

        public void Dispose() => client.Dispose();
    }

    internal static SafeMessageContent ReadStoredOpenPgp(OfflineMailBody record, OpenPgpKeyMaterial? material,
        char[]? passphrase, CancellationToken token)
    {
        if (record.CipherMime is not { } cipher) throw new InvalidDataException("Der lokale OpenPGP-Inhalt fehlt.");
        using var message = ParseStoredOpenPgp(cipher, token);
        if (OpenPgpMime.IsEncrypted(message.Body?.ContentType) && material is null)
            return new("Diese Nachricht ist verschlüsselt lokal verfügbar. Öffne sie mit „Entschlüsseln“.", false)
            { OpenPgp = new(true, false, OpenPgpSignatureStatus.None), OpenPgpAttachments = [] };
        return ReadOpenPgpContent(message, material, passphrase, token);
    }

    private static MimeMessage ParseStoredOpenPgp(byte[] cipher, CancellationToken token)
    {
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 16;
        options.MaxHeaderLength = 16 * 1024;
        using var buffer = new MemoryStream(cipher, writable: false);
        return MimeMessage.Load(options, buffer, MimeContentStorage.Memory, token);
    }

    internal static async Task<AttachmentDownloadResult> ExportOfflineAttachmentAsync(MailSummary message, MailAttachmentInfo attachment,
        string destination, CancellationToken token)
    {
        var target = Path.GetFullPath(destination);
        var name = Path.GetFileName(target);
        if (string.IsNullOrWhiteSpace(name) || name != AttachmentSafetyAnalyzer.SanitizeFileName(name))
            throw new InvalidDataException("Der gewählte Dateiname ist ungültig.");
        var stored = await Task.Run(() => OfflineDesktop.Store.Attachment(message.Identity, attachment.PartSpecifier), token)
            ?? throw new InvalidDataException("Dieser Anhang wurde nicht lokal gespeichert.");
        try
        {
            var inspection = AttachmentSafetyAnalyzer.Inspect(attachment.OriginalFileName, attachment.MimeType, stored.Content);
            token.ThrowIfCancellationRequested();
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try { output.Write(stored.Content); output.Flush(flushToDisk: true); }
                catch { output.Dispose(); File.Delete(target); throw; }
            }
            var windows = WindowsAttachmentManager.MarkAndRequestWindowsHandling(target);
            if (!File.Exists(target) || !string.Equals(await ComputeSha256Async(target, CancellationToken.None),
                inspection.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows hat die Datei entfernt oder verändert. Bitte öffne sie nicht.");
            return new AttachmentDownloadResult(inspection, windows);
        }
        finally { CryptographicOperations.ZeroMemory(stored.Content); }
    }
}
