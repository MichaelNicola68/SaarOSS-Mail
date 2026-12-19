// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

public static class RecipientCompletion
{
    private static readonly char[] Separators = [';', ',', '\r', '\n'];

    public static string[] Suggest(string text, int caret, IEnumerable<string> known)
    {
        var (start, end) = TokenBounds(text, caret);
        var prefix = text[start..caret].Trim();
        if (prefix.Length < 2 || prefix.Any(char.IsWhiteSpace)) return [];
        var fullToken = text[start..end].Trim();
        return known.Take(400)
            .Where(address => address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !address.Equals(fullToken, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6).ToArray();
    }

    public static string Prefix(string text, int caret)
    {
        var bounds = TokenBounds(text, caret);
        return text[bounds.Start..caret].Trim();
    }

    public static (string Text, int Caret) Insert(string text, int caret, string selected)
    {
        var (start, end) = TokenBounds(text, caret);
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return (text[..start] + selected + text[end..], start + selected.Length);
    }

    private static (int Start, int End) TokenBounds(string text, int caret)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(caret);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(caret, text.Length);
        var start = caret == 0 ? 0 : text.LastIndexOfAny(Separators, caret - 1) + 1;
        var end = text.IndexOfAny(Separators, caret);
        return (start, end < 0 ? text.Length : end);
    }
}
