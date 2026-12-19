// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text.RegularExpressions;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static partial class SafeHtmlTextConverter
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(120);
    private static readonly Regex AnchorPattern = new(@"(?is)<a\b(?<attributes>[^>]*)>(?<body>.*?)</a\s*>", RegexOptions.CultureInvariant, MatchTimeout);
    private static readonly Regex HrefPattern = new(@"(?is)(?:^|\s)href\s*=\s*(?:""(?<double>[^""]*)""|'(?<single>[^']*)'|(?<bare>[^\s>]+))", RegexOptions.CultureInvariant, MatchTimeout);

    public static string Convert(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var safe = Replace(html, @"(?is)<(script|style|iframe|object|embed|svg|form|head|meta|link)\b[^>]*>.*?</\1\s*>", " ");
        safe = Replace(safe, @"(?is)<(script|style|iframe|object|embed|svg|form|head|meta|link)\b[^>]*>[\s\S]*$", " ");
        safe = Replace(safe, @"(?is)<!--.*?-->", " ");
        safe = Replace(safe, @"(?is)<(br|/p|/div|/li|/tr|/h[1-6])\b[^>]*>", "\n");
        safe = Replace(safe, @"(?is)<[^>]*>", " ");
        safe = WebUtility.HtmlDecode(safe);
        safe = Replace(safe, @"[ \t\f\v]+", " ");
        safe = Replace(safe, @"[ \t]*\n[ \t]*", "\n");
        safe = Replace(safe, @"\n{3,}", "\n\n");
        return safe.Trim();
    }

    /// <summary>Extrahiert Linkziele vor der Nurtextumwandlung; Ziele bleiben passive Daten.</summary>
    public static SafeHtmlConversionResult ConvertWithLinks(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var links = new List<PreservedMessageLink>();
        var limited = false;
        foreach (Match anchor in AnchorPattern.Matches(html))
        {
            var href = HrefPattern.Match(anchor.Groups["attributes"].Value);
            if (!href.Success) continue;
            var target = WebUtility.HtmlDecode(
                href.Groups["double"].Success ? href.Groups["double"].Value :
                href.Groups["single"].Success ? href.Groups["single"].Value : href.Groups["bare"].Value).Trim();
            if (target.Length == 0) continue;
            if (target.Length > 4096) { limited = true; continue; }
            if (links.Count >= 100) { limited = true; break; }
            var labelSource = anchor.Groups["body"].ValueSpan;
            if (labelSource.Length > 4096) limited = true;
            var label = Convert(labelSource[..Math.Min(labelSource.Length, 4096)].ToString());
            links.Add(new PreservedMessageLink(label.Length == 0 ? "(ohne Linktext)" : label, target));
        }
        return new SafeHtmlConversionResult(Convert(html), links.ToArray(), limited);
    }

    private static string Replace(string text, string pattern, string replacement) =>
        Regex.Replace(text, pattern, replacement, RegexOptions.CultureInvariant, MatchTimeout);
}
