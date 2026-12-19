// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Models;

public sealed record MailSummaryPage(IReadOnlyList<MailSummary> Messages, bool HasOlderMessages, uint UidValidity = 0, int NextOffset = 0,
    MailboxActionSupport? ActionSupport = null, MailboxRole? ActualRole = null)
{
    public static int CountConsecutiveNewest(int latestIndex, IEnumerable<int> loadedIndexes)
    {
        var known = loadedIndexes.ToHashSet();
        var index = latestIndex;
        while (index >= 0 && known.Contains(index)) index--;
        return latestIndex - index;
    }
}
public sealed record PreservedMessageLink(string VisibleText, string Target);
public sealed record SafeHtmlConversionResult(string Text, PreservedMessageLink[] Links, bool LinksLimited = false);
public sealed record SafeMessageContent(string Text, bool WasLoaded, bool HtmlConvertedToText = false, PreservedMessageLink[]? PreservedLinks = null, bool Limited = false)
{
    // Die optionale Ansicht gehört ausschließlich zum gerade gelesenen Inhalt.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FormattedMarkup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRequestFormattedBody { get; init; }
    public OpenPgpReadStatus? OpenPgp { get; init; }
    public MailAttachmentInfo[]? OpenPgpAttachments { get; init; }
}

public sealed record OpenPgpReadStatus(bool Encrypted, bool Decrypted, OpenPgpSignatureStatus Signature, string? Fingerprint = null);
