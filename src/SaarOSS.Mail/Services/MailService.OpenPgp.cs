// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Security.Cryptography;
using MailKit;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class MailService
{
    private const int MaximumProtectedMessage = 48 * 1024 * 1024;

    internal async Task<SafeMessageContent> UnlockOpenPgpAsync(AccountConfig account, MailSummary item,
        OpenPgpKeyMaterial material, char[] passphrase, CancellationToken token)
    {
        using var message = await FetchOpenPgpAsync(account, item, token);
        return await Task.Run(() => ReadOpenPgpContent(message, material, passphrase, token), token);
    }

    private async Task<MimeMessage> FetchOpenPgpAsync(AccountConfig account, MailSummary item, CancellationToken token)
    {
        using var imap = await ConnectImapAsync(account, token);
        var folder = imap.GetFolder(item.FolderPath);
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        EnsureMessageValidity(folder, item.UidValidity);
        var uid = new UniqueId(item.Uid);
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.Size | MessageSummaryItems.BodyStructure, token);
        var summary = summaries.SingleOrDefault() ?? throw new InvalidDataException("Die Nachricht ist im gewählten Ordner nicht mehr vorhanden.");
        if (!OpenPgpMime.IsEncrypted(summary.Body?.ContentType) && !OpenPgpMime.IsSigned(summary.Body?.ContentType))
            throw new InvalidDataException("Der Server meldet keinen erkennbaren OpenPGP-Aufbau mehr.");
        return await LoadOpenPgpMessageAsync(folder, uid, summary.Size, token);
    }

    private static async Task<MimeMessage> LoadOpenPgpMessageAsync(IMailFolder folder, UniqueId uid, long? expected, CancellationToken token)
    {
        if (expected is not (> 0 and <= MaximumProtectedMessage))
            throw new InvalidDataException("Die OpenPGP-Nachricht ist zu groß oder hat keine verlässliche Größenangabe.");
        using var transfer = new BoundedTransferProgress(null, MaximumProtectedMessage, token);
        try
        {
            using var data = await folder.GetStreamAsync(uid, 0, (int)expected.Value + 1, transfer.Token, transfer);
            if (transfer.SizeLimitExceeded || data.Length != expected)
                throw new InvalidDataException("Die empfangene Nachrichtengröße stimmt nicht mit der angekündigten Größe überein.");
            var options = ParserOptions.Default.Clone();
            options.MaxMimeDepth = 16;
            options.MaxHeaderLength = 16 * 1024;
            return await MimeMessage.LoadAsync(options, data, MimeContentStorage.Memory, token);
        }
        catch (OperationCanceledException) when (transfer.SizeLimitExceeded)
        { throw new InvalidDataException("Die OpenPGP-Übertragungsgrenze wurde überschritten."); }
    }

    private static SafeMessageContent ReadOpenPgpContent(MimeMessage message, OpenPgpKeyMaterial? material, char[]? passphrase, CancellationToken token)
    {
        var reading = OpenProtectedBody(message, material, passphrase, token);
        try
        {
            var parts = ProtectedParts(reading.Content).ToArray();
            var plain = parts.Select(item => item.Part).OfType<TextPart>().FirstOrDefault(part => !part.IsAttachment && part.IsPlain);
            var html = parts.Select(item => item.Part).OfType<TextPart>().FirstOrDefault(part => !part.IsAttachment && part.IsHtml);
            var text = plain ?? html;
            var status = new OpenPgpReadStatus(reading.Encrypted, reading.Encrypted, reading.Signature, reading.Fingerprint);
            if (reading.Signature == OpenPgpSignatureStatus.Invalid)
                return new("Die OpenPGP-Signatur ist ungültig. Der Inhalt könnte verändert worden sein und bleibt ausgeblendet.", false)
                { OpenPgp = status, OpenPgpAttachments = [] };
            SafeMessageContent result;
            if (text is null)
                result = new("Diese OpenPGP-Nachricht enthält keinen unterstützten Textteil.", false);
            else if (text.Content is not { Stream.Length: <= MaxBodyBytes })
                result = new("Der OpenPGP-Textteil überschreitet die Grenze von 256 KiB und bleibt ausgeblendet.", false);
            else result = SafeText(text, plain is null);
            return result with { OpenPgp = status, OpenPgpAttachments = DescribeAttachments(parts) };
        }
        finally { if (reading.Encrypted) reading.Content.Dispose(); }
    }

    private static OpenPgpReading OpenProtectedBody(MimeMessage message, OpenPgpKeyMaterial? material, char[]? passphrase, CancellationToken token)
    {
        if (message.Body is not { } body) throw new InvalidDataException("Der MIME-Inhalt fehlt.");
        var senders = message.From.Mailboxes.Take(2).ToArray();
        return OpenPgpMime.Read(body, OpenPgpDesktop.Vault.VerificationKeys(), senders.Length == 1 ? senders[0].Address : "",
            material, passphrase, token);
    }

    private static IEnumerable<(MimePart Part, string Id)> ProtectedParts(MimeEntity entity, string id = "1", int depth = 0)
    {
        if (depth > 15) throw new InvalidDataException("Der verschachtelte MIME-Aufbau überschreitet die Sicherheitsgrenze.");
        if (entity is Multipart multipart)
        {
            if (OpenPgpMime.IsEncrypted(entity.ContentType) || entity.ContentType.IsMimeType("multipart", "signed"))
                throw new InvalidDataException("Verschachtelte OpenPGP-Sicherheitsbereiche werden nicht als Klartext interpretiert.");
            if (multipart.Count > 200) throw new InvalidDataException("Die OpenPGP-Nachricht enthält zu viele MIME-Teile.");
            for (var i = 0; i < multipart.Count; i++)
                foreach (var part in ProtectedParts(multipart[i], id + "." + (i + 1), depth + 1)) yield return part;
        }
        else if (entity is MimePart part) yield return (part, id);
    }

    private static MailAttachmentInfo[] DescribeAttachments((MimePart Part, string Id)[] parts) =>
        parts.Where(item => item.Part.IsAttachment || !string.IsNullOrEmpty(item.Part.FileName)).Take(50)
            .Select(item => new MailAttachmentInfo(item.Id, item.Part.FileName ?? "Anhang",
                (uint)(item.Part.Content?.Stream?.Length ?? 0), item.Part.ContentType.MimeType, item.Part.ContentTransferEncoding.ToString())).ToArray();

    internal async Task<AttachmentDownloadResult> SaveOpenPgpAttachmentAsync(AccountConfig account, MailSummary message,
        MailAttachmentInfo item, string target, OpenPgpKeyMaterial? material, char[]? passphrase,
        IProgress<AttachmentDownloadProgress>? progress, CancellationToken token, bool localOnly = false)
    {
        var fullTarget = Path.GetFullPath(target);
        var name = Path.GetFileName(fullTarget);
        if (string.IsNullOrWhiteSpace(name) || name != AttachmentSafetyAnalyzer.SanitizeFileName(name))
            throw new InvalidDataException("Der gewählte Dateiname ist ungültig.");
        using var original = localOnly ? await Task.Run(() =>
        {
            var stored = OfflineDesktop.Store.Body(message.Identity)?.CipherMime ?? throw new InvalidDataException("Die lokale OpenPGP-Nachricht fehlt.");
            try { return ParseStoredOpenPgp(stored, token); }
            finally { CryptographicOperations.ZeroMemory(stored); }
        }, token) : await FetchOpenPgpAsync(account, message, token);
        var reading = OpenProtectedBody(original, material, passphrase, token);
        try
        {
            if (reading.Signature == OpenPgpSignatureStatus.Invalid)
                throw new InvalidDataException("Die OpenPGP-Signatur ist ungültig. Die Datei wurde nicht gespeichert.");
            var parts = ProtectedParts(reading.Content).ToArray();
            if (!DescribeAttachments(parts).Contains(item))
                throw new InvalidDataException("Der Anhang ist in der aktuellen Nachricht nicht mehr eindeutig vorhanden.");
            var mime = parts.First(part => part.Id == item.PartSpecifier).Part;
            var content = mime.Content ?? throw new InvalidDataException("Der MIME-Anhang enthält keine Dateidaten.");
            using var memory = new MemoryStream();
            try
            {
                var limited = new AttachmentLimitedWriteStream(memory, AttachmentSafetyAnalyzer.MaximumAttachmentBytes, progress, item.EncodedSize);
                await content.DecodeToAsync(limited, token);
                var data = memory.ToArray();
                try
                {
                    var inspection = AttachmentSafetyAnalyzer.Inspect(item.OriginalFileName, item.MimeType, data);
                    token.ThrowIfCancellationRequested();
                    // This is the explicitly selected destination. No cleartext staging file is created.
                    using (var output = new FileStream(fullTarget, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        try { output.Write(data); output.Flush(flushToDisk: true); }
                        catch { output.Dispose(); File.Delete(fullTarget); throw; }
                    }
                    var windows = WindowsAttachmentManager.MarkAndRequestWindowsHandling(fullTarget);
                    if (!File.Exists(fullTarget) || !string.Equals(await ComputeSha256Async(fullTarget, CancellationToken.None),
                        inspection.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Windows hat die Datei entfernt oder verändert. Bitte öffne sie nicht.");
                    return new AttachmentDownloadResult(inspection, windows);
                }
                finally { CryptographicOperations.ZeroMemory(data); }
            }
            finally { CryptographicOperations.ZeroMemory(memory.GetBuffer()); }
        }
        finally { if (reading.Encrypted) reading.Content.Dispose(); }
    }
}
