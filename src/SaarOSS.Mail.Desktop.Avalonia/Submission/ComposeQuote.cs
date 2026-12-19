// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Xml.Linq;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

internal static class ComposeQuote
{
    private const int MaximumBytes = 220 * 1024;
    internal const string LimitNotice = "Das Zitat ist aufgrund der sicheren Inhaltsgrenzen möglicherweise unvollständig.";

    internal static OutgoingQuote Capture(string caption, SafeMessageContent content, string notice, bool manual, int attachments)
    {
        var text = new StringBuilder();
        var remaining = MaximumBytes;
        var limited = content.Limited;
        foreach (var rune in content.Text.ReplaceLineEndings("\n").EnumerateRunes())
        {
            var safe = rune.Value is not ('\n' or '\t') && (Rune.IsControl(rune) || rune.Value is 0xfffe or 0xffff)
                ? Rune.ReplacementChar : rune;
            if (safe.Utf8SequenceLength > remaining) { limited = true; break; }
            text.Append(safe.ToString());
            remaining -= safe.Utf8SequenceLength;
            limited |= safe != rune;
        }
        var links = (content.PreservedLinks ?? []).Where(ValidLink).Take(100).ToArray();
        return new(caption, text.ToString(), limited || links.Length != (content.PreservedLinks?.Length ?? 0), links,
            notice, manual, attachments);
    }

    internal static bool IsValid(OutgoingQuote quote) => quote.Caption is { Length: > 0 and <= 1000 } &&
        quote.OriginalText is not null && Encoding.UTF8.GetByteCount(quote.OriginalText) <= MaximumBytes &&
        !quote.OriginalText.Contains('\0') && quote.ReplyAddressNotice is { Length: <= 1024 } &&
        quote.Links is { Length: <= 100 } && quote.Links.All(ValidLink) && quote.OriginalAttachmentCount >= 0;

    private static bool ValidLink(PreservedMessageLink? link) =>
        link is { Target.Length: > 0 and <= 4096, VisibleText.Length: <= 4096 };

    internal static string PlainText(OutgoingQuote quote) =>
        quote.Caption + "\n\n" + quote.OriginalText + (quote.Limited ? "\n\n[" + LimitNotice + "]" : "");

    internal static RichMailContent Append(RichMailContent formatted, OutgoingQuote quote)
    {
        var lines = PlainText(quote).Split('\n');
        if (lines.Length > 5000) throw new InvalidDataException("Das formatierte Zitat enthält zu viele Zeilen.");
        var block = new XElement("blockquote", lines.SelectMany((line, index) =>
            index == 0 ? new XNode[] { new XText(line) } : [new XElement("br"), new XText(line)]));
        return SafeMailHtml.Validate(formatted.Document with
        {
            Html = formatted.Document.Html + block.ToString(SaveOptions.DisableFormatting)
        });
    }

    internal static IReadOnlyList<UrlInspectionResult> Inspect(OutgoingQuote quote) =>
        LocalLinkWatcher.Inspect(quote.Links.Concat(LocalMessageSecurityAnalyzer.VisibleAddresses(quote.OriginalText)
            .Select(address => new PreservedMessageLink(address, address))));
}
