// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

/// <summary>Untrusted metadata supplied by the IMAP server for one attachment part.</summary>
public sealed record MailAttachmentInfo(
    string PartSpecifier,
    string OriginalFileName,
    uint EncodedSize,
    string MimeType,
    string TransferEncoding,
    bool IsMessagePart = false);
