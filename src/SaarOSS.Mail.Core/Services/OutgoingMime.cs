// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text.Json;
using MimeKit;
using MimeKit.Text;
using MimeKit.Utils;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record OutgoingFile(string Name, byte[] Bytes);

public static class OutgoingMime
{
    public static MimeMessage Build(MailboxAddress sender, IEnumerable<MailboxAddress> to, IEnumerable<MailboxAddress> cc,
        string subject, string plain, RichMailDocument? formatted, IEnumerable<OutgoingFile> files)
    {
        var message = new MimeMessage { Subject = subject, Date = DateTimeOffset.Now, MessageId = MimeUtils.GenerateMessageId() };
        message.From.Add(sender);
        message.To.AddRange(to);
        message.Cc.AddRange(cc);
        MimeEntity body = new TextPart(TextFormat.Plain) { Text = plain };
        if (formatted is not null)
        {
            var rich = SafeMailHtml.Validate(formatted);
            if (!string.Equals(rich.PlainText, plain, StringComparison.Ordinal))
                throw new InvalidDataException("HTML und Nurtextalternative stimmen nicht überein.");
            MimeEntity html = new TextPart(TextFormat.Html)
                { Text = "<!doctype html><html><head><meta charset=\"utf-8\"></head><body>" + rich.Document.Html + "</body></html>" };
            if (rich.Document.Images.Length > 0)
            {
                var related = new MultipartRelated { Root = html };
                foreach (var image in rich.Document.Images)
                    related.Add(new MimePart("image", "png")
                    {
                        Content = new MimeContent(new MemoryStream(image.Png, writable: false)),
                        ContentId = SafeMailHtml.ContentId(image.Id),
                        ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
                        ContentTransferEncoding = ContentEncoding.Base64
                    });
                html = related;
            }
            body = new MultipartAlternative { body, html };
        }
        Multipart? mixed = null;
        foreach (var file in files)
        {
            mixed ??= new Multipart("mixed") { body };
            mixed.Add(new MimePart("application", "octet-stream")
            {
                Content = new MimeContent(new MemoryStream(file.Bytes, writable: false)),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64,
                FileName = file.Name
            });
        }
        message.Body = mixed ?? body;
        return message;
    }

    public static byte[] DraftDigest(OutgoingDraft draft)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(draft);
        try { return SHA256.HashData(serialized); }
        finally { CryptographicOperations.ZeroMemory(serialized); }
    }
}

public sealed class ApprovedMail : IDisposable
{
    private readonly byte[] _encoded;
    private readonly (string Name, string Address)[] _recipients, _bcc;
    private readonly byte[] _digest;
    private bool _disposed;

    public ApprovedMail(MimeMessage message, IEnumerable<MailboxAddress> recipients, IEnumerable<MailboxAddress> bcc, byte[] draftDigest)
    {
        if (message.Bcc.Count != 0) throw new InvalidDataException("BCC darf im vorbereiteten SMTP-Nachrichtenkopf nicht enthalten sein.");
        using var buffer = new MemoryStream();
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(options, buffer);
        Size = buffer.Length;
        _encoded = buffer.GetBuffer();
        _recipients = recipients.Select(address => (address.Name ?? "", address.Address)).ToArray();
        _bcc = bcc.Select(address => (address.Name ?? "", address.Address)).ToArray();
        _digest = draftDigest.ToArray();
    }

    public long Size { get; }
    public bool Matches(OutgoingDraft draft) => !_disposed &&
        CryptographicOperations.FixedTimeEquals(_digest, OutgoingMime.DraftDigest(draft));

    public MimeMessage OpenMessage()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var input = new MemoryStream(_encoded, 0, checked((int)Size), writable: false);
        return MimeMessage.Load(input);
    }

    public MailboxAddress[] Recipients() => _recipients.Select(address => new MailboxAddress(address.Name, address.Address)).ToArray();
    public MailboxAddress[] BlindCopy() => _bcc.Select(address => new MailboxAddress(address.Name, address.Address)).ToArray();

    public void Dispose()
    {
        if (_disposed) return;
        CryptographicOperations.ZeroMemory(_encoded);
        CryptographicOperations.ZeroMemory(_digest);
        _disposed = true;
    }
}
