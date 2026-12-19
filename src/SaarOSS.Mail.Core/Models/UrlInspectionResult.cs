// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

[Flags]
public enum LinkRisk { None = 0, Transport = 1, Concealed = 2, Redirect = 4, Identity = 8, UnsafeScheme = 16 }

public sealed record UrlInspectionResult(
    string VisibleText,
    string OriginalAddress,
    string Domain,
    string RedirectParameters,
    string[] Findings,
    bool CanOpen,
    bool IsEmbeddedDestination)
{
    public LinkRisk Risk { get; init; }
}
