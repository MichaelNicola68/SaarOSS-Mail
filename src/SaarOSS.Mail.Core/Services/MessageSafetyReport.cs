// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

public sealed record MessageSafetyReport(string FromHeader, string ReplyToHeader, bool ReplyToDiffers, string AuthenticationResults, bool Limited = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AmbiguousReplyTo { get; init; }
}
