// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using MimeKit;
using SaarOSS.Mail.Models;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public static class ProtectedMessageReader
{
    public static bool RequiresPrivateKey(byte[] source, CancellationToken token)
    {
        using var message = Parse(source, token);
        return OpenPgpMime.IsEncrypted(message.Body?.ContentType);
    }

    public static SafeMessageContent Read(byte[] source, OpenPgpIdentity[] identities,
        OpenPgpKeyMaterial? material, char[]? secret, CancellationToken token)
    {
        using var message = Parse(source, token);
        var reading = Open(message, identities, material, secret, token);
        try
        {
            var status = new OpenPgpReadStatus(reading.Encrypted, reading.Encrypted && reading.Signature != OpenPgpSignatureStatus.Invalid,
                reading.Signature, reading.Fingerprint);
            if (reading.Signature == OpenPgpSignatureStatus.Invalid)
                return new("Die kryptografische Signatur ist ungültig. Der Inhalt bleibt ausgeblendet.", false)
                { OpenPgp = status, OpenPgpAttachments = [] };
            var parts = Parts(reading.Content).ToArray();
            var plain = parts.Select(item => item.Part).OfType<TextPart>().FirstOrDefault(part => !part.IsAttachment && part.IsPlain);
            var html = parts.Select(item => item.Part).OfType<TextPart>().FirstOrDefault(part => !part.IsAttachment && part.IsHtml);
            var content = plain ?? html;
            var result = content is not null && content.Content is { Stream.Length: <= MaxBodyBytes }
                ? SafeText(content, plain is null) : new SafeMessageContent("Kein Textteil innerhalb der sicheren Nurtextgrenze verfügbar.", false);
            return result with { OpenPgp = status, OpenPgpAttachments = Attachments(parts) };
        }
        finally { if (reading.Encrypted) reading.Content.Dispose(); }
    }

    public static async Task<byte[]> ReadAttachmentAsync(byte[] source, MailAttachmentInfo item, OpenPgpIdentity[] identities,
        OpenPgpKeyMaterial? material, char[]? secret, CancellationToken token)
    {
        using var message = Parse(source, token);
        var reading = Open(message, identities, material, secret, token);
        try
        {
            if (reading.Signature == OpenPgpSignatureStatus.Invalid)
                throw new InvalidDataException("Bei ungültiger Signatur wird der Anhang nicht freigegeben.");
            var parts = Parts(reading.Content).ToArray();
            if (!Attachments(parts).Contains(item)) throw new InvalidDataException("Der geschützte Anhang ist nicht mehr eindeutig vorhanden.");
            var content = parts.Single(part => part.Id == item.PartSpecifier).Part.Content ??
                throw new InvalidDataException("Dateiinhalt fehlt.");
            using var memory = new MemoryStream();
            try
            {
                var limited = new AttachmentLimitedWriteStream(memory, AttachmentSafetyAnalyzer.MaximumAttachmentBytes);
                await content.DecodeToAsync(limited, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return memory.ToArray();
            }
            finally { CryptographicOperations.ZeroMemory(memory.GetBuffer()); }
        }
        finally { if (reading.Encrypted) reading.Content.Dispose(); }
    }

    private static MimeMessage Parse(byte[] source, CancellationToken token)
    {
        if (source.Length is 0 or > OpenPgpMime.MaximumMimeBytes) throw new InvalidDataException("Die OpenPGP-Nachricht liegt außerhalb der Größenbegrenzung.");
        var options = ParserOptions.Default.Clone();
        options.MaxMimeDepth = 16;
        options.MaxHeaderLength = 16 * 1024;
        using var input = new MemoryStream(source, writable: false);
        return MimeMessage.Load(options, input, MimeContentStorage.Memory, token);
    }

    private static OpenPgpReading Open(MimeMessage message, OpenPgpIdentity[] identities, OpenPgpKeyMaterial? material, char[]? secret, CancellationToken token)
    {
        var senders = message.From.Mailboxes.Take(2).ToArray();
        return OpenPgpMime.Read(message.Body ?? throw new InvalidDataException("Der MIME-Inhalt fehlt."), identities,
            senders.Length == 1 ? senders[0].Address : "", material, secret, token);
    }

    private static IEnumerable<(MimePart Part, string Id)> Parts(MimeEntity entity, string id = "1", int depth = 0)
    {
        if (depth > 15) throw new InvalidDataException("Der verschachtelte MIME-Aufbau überschreitet die Sicherheitsgrenze.");
        if (entity is Multipart multipart)
        {
            if (OpenPgpMime.IsEncrypted(entity.ContentType) || entity.ContentType.IsMimeType("multipart", "signed"))
                throw new InvalidDataException("Verschachtelte OpenPGP-Sicherheitsbereiche können nicht als Klartext interpretiert werden.");
            if (multipart.Count > 200) throw new InvalidDataException("Die OpenPGP-Nachricht enthält zu viele MIME-Teile.");
            for (var index = 0; index < multipart.Count; index++)
                foreach (var part in Parts(multipart[index], id + "." + (index + 1), depth + 1)) yield return part;
        }
        else if (entity is MimePart part) yield return (part, id);
    }

    private static MailAttachmentInfo[] Attachments((MimePart Part, string Id)[] parts) =>
        parts.Where(item => item.Part.IsAttachment || !string.IsNullOrEmpty(item.Part.FileName)).Take(50)
            .Select(item => new MailAttachmentInfo(item.Id, item.Part.FileName ?? "Anhang",
                (uint)(item.Part.Content?.Stream?.Length ?? 0), item.Part.ContentType.MimeType, item.Part.ContentTransferEncoding.ToString())).ToArray();
}
