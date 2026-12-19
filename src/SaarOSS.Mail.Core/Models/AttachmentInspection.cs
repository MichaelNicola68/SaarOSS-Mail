// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public sealed record AttachmentInspection(
    string SuggestedFileName,
    string DetectedFormat,
    string Sha256,
    long Size,
    string[] Findings,
    bool IsHighRisk);

public sealed record AttachmentDownloadProgress(long BytesTransferred, long TotalBytes);

public sealed record AttachmentDownloadResult(AttachmentInspection Inspection, string SystemHandling);
