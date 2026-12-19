// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Models;
using System.IO;

namespace SaarOSS.Mail.Services;

/// <summary>Write-only output wrapper that rejects decoded data beyond the configured bound.</summary>
public sealed class AttachmentLimitedWriteStream(Stream inner, long maximum, IProgress<AttachmentDownloadProgress>? progress = null, long total = 0) : Stream
{
    private long _written;
    public bool LimitExceeded { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (_written + buffer.Length > maximum) { LimitExceeded = true; throw new InvalidDataException("Die sichere Dateigrößengrenze wurde überschritten."); }
        inner.Write(buffer); _written += buffer.Length; progress?.Report(new AttachmentDownloadProgress(_written, total));
    }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_written + buffer.Length > maximum) { LimitExceeded = true; throw new InvalidDataException("Die sichere Dateigrößengrenze wurde überschritten."); }
        await inner.WriteAsync(buffer, cancellationToken); _written += buffer.Length; progress?.Report(new AttachmentDownloadProgress(_written, total));
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
