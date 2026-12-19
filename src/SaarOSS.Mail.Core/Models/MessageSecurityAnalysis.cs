// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public sealed record MessageSecurityAnalysis(
    string ActualFromAddress,
    string ReplyToAddress,
    bool ReplyToDiffers,
    string SpfClaim,
    string DkimClaim,
    string DmarcClaim,
    string[] VisibleUrls,
    string[] SuspiciousUrlNotes,
    PreservedMessageLink[] OriginalHtmlLinks,
    string[] Findings,
    int AttachmentCount,
    bool HtmlConvertedToText,
    string AuthenticationHeaderSource)
{
    public IReadOnlyList<UrlInspectionResult>? LinkChecks { get; init; }
    public PhishingAssessment Phishing { get; init; } = PhishingAssessment.NotChecked;
}
