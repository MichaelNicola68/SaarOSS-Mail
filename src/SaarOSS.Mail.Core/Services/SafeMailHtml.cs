// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Xml.Linq;
using MimeKit.Text;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record RichMailContent(RichMailDocument Document, string PlainText, PreservedMessageLink[] Links, int RemovedItems)
{
    public bool LowContrast { get; init; }
}

public static class SafeMailHtml
{
    public const int MaximumMarkup = 256 * 1024;
    internal const int MaximumRendered = 1024 * 1024;
    public const int MaximumImages = 8;
    public const int MaximumImageBytes = 1536 * 1024;
    public const int MaximumImageTotal = 4 * 1024 * 1024;
    public const int MaximumImageSide = 1600;
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    { "div", "p", "span", "strong", "em", "u", "s", "br", "hr", "a", "img", "ul", "ol", "li", "table", "tbody", "thead", "tfoot", "tr", "td", "th", "blockquote", "h1", "h2", "h3" };
    private static readonly HashSet<string> Blocked = new(StringComparer.Ordinal)
    { "script", "style", "head", "iframe", "object", "embed", "svg", "math", "form", "button", "select", "textarea", "template", "noscript", "video", "audio", "canvas", "applet", "xmp", "plaintext", "title" };
    private static readonly HashSet<string> Void = new(StringComparer.Ordinal)
    { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr" };
    private static readonly HashSet<string> Paragraphs = new(StringComparer.Ordinal)
    { "p", "div", "blockquote", "h1", "h2", "h3", "li", "tr" };

    public static string ContentId(Guid id) => id.ToString("N") + "@saaross.invalid";

    public static RichMailContent Import(string html) => Parse(html, [], MaximumMarkup);

    public static string[] IncomingImageReferences(string html)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        _ = Parse(html, [], MaximumMarkup, references: references);
        return references.Take(MaximumImages).ToArray();
    }

    public static RichMailContent ImportIncoming(string html, IReadOnlyDictionary<string, EmbeddedMailImage> relatedImages)
    {
        return Parse(html, relatedImages.Values.ToArray(), MaximumMarkup, relatedImages);
    }

    public static string? IncomingContentId(string? value) =>
        value is { Length: > 0 and <= 240 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '@' or '.' or '-' or '_' or '+')
            ? value : null;
    public static RichMailContent Validate(RichMailDocument document)
    {
        if (document.Html is null || document.Images is null)
            throw new InvalidDataException("Die formatierten Nachrichtendaten sind beschädigt.");
        return Parse(document.Html, document.Images, MaximumRendered);
    }

    public static string PlainMarkup(string text)
    {
        if (text.Length > MaximumMarkup) throw new InvalidDataException("Der Text ist zu lang.");
        return new XElement("div", text.ReplaceLineEndings("\n").Split('\n')
            .Select(line => new XElement("p", CleanText(line)))).ToString(SaveOptions.DisableFormatting);
    }

    public static bool TryLink(string? value, out string address)
    {
        address = "";
        if (value is not { Length: > 0 and <= 2048 } || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\') ||
            value.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 ||
            !value.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)) return false;
        // Keep the original displayable address for the local Link-Wächter.
        address = value;
        return true;
    }

    public static RichMailContent Combine(RichMailDocument body, MailSignature? signature, string legacy)
    {
        var first = Validate(body);
        if (signature is null && string.IsNullOrWhiteSpace(legacy)) return first;
        var second = signature?.Document is { } rich ? Validate(rich) :
            Parse(PlainMarkup(signature?.Text ?? legacy), [], MaximumRendered);
        var images = first.Document.Images.Concat(second.Document.Images).GroupBy(image => image.Id).Select(group =>
        {
            var candidate = group.First();
            if (group.Any(item => !item.Png.AsSpan().SequenceEqual(candidate.Png)))
                throw new InvalidDataException("Die Nachricht enthält widersprüchliche eingebettete Bildkennungen.");
            return candidate;
        }).ToArray();
        return Parse(first.Document.Html + "<p>-- </p>" + second.Document.Html, images, MaximumRendered);
    }

    public static Dictionary<string, string> Styles(string? raw)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw is not { Length: > 0 and <= 1000 }) return result;
        foreach (var declaration in raw.Split(';'))
        {
            var colon = declaration.IndexOf(':');
            if (colon < 1) continue;
            var key = declaration[..colon].Trim().ToLowerInvariant();
            var value = declaration[(colon + 1)..].Trim();
            if (value.Length > 80) continue;
            string? normalized = key switch
            {
                "color" or "background-color" or "border-color" => Color(value),
                "font-family" => Font(value),
                "font-weight" => Value(value, "bold", "normal", "700", "400"),
                "font-style" => Value(value, "italic", "normal"),
                "font-size" => Pixel(value, 8, 72),
                "text-decoration" => Value(value, "underline", "line-through", "underline line-through", "line-through underline", "none"),
                "text-align" => Value(value, "left", "center", "right", "justify"),
                "margin-left" => Pixel(value, 0, 144),
                "margin-bottom" => Pixel(value, 0, 64),
                "width" or "height" => Pixel(value, 1, MaximumImageSide),
                "border-width" => Pixel(value, 0, 8),
                "border-style" => Value(value, "solid", "dashed", "dotted", "none"),
                "border-collapse" => Value(value, "collapse"),
                _ => null
            };
            if (normalized is not null) result[key] = normalized;
        }
        return result;
    }

    private static RichMailContent Parse(string html, EmbeddedMailImage[] images, int limit,
        IReadOnlyDictionary<string, EmbeddedMailImage>? relatedImages = null, HashSet<string>? references = null)
    {
        if (html.Length > limit || images.Length > MaximumImages || images.Any(image => image is null || image.Png is null) ||
            images.Sum(image => (long)image.Png.Length) > MaximumImageTotal)
            throw new InvalidDataException("Formatierter Text oder eingebettete Bilder überschreiten die Größenbegrenzung.");
        var available = new Dictionary<string, EmbeddedMailImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images)
            if (image.Id == Guid.Empty || !available.TryAdd("cid:" + ContentId(image.Id), image))
                throw new InvalidDataException("Die eingebetteten Bilder enthalten ungültige oder doppelte Kennungen.");
        var used = new Dictionary<Guid, EmbeddedMailImage>();
        var root = new XElement("div");
        var frames = new List<(string Source, XElement? Target, bool Blocked)>();
        var removed = 0;
        var elementCount = 0;
        using var input = new StringReader(html);
        var tokenizer = new HtmlTokenizer(input) { DecodeCharacterReferences = true };
        while (tokenizer.ReadNextToken(out var token))
        {
            if (++elementCount > 16000) throw new InvalidDataException("Der formatierte Text enthält zu viele Bestandteile.");
            var skip = frames.Count > 0 && frames[^1].Blocked;
            var target = frames.LastOrDefault(frame => frame.Target is not null).Target ?? root;
            if (token is HtmlDataToken data && token.Kind == HtmlTokenKind.Data && !skip)
            {
                target.Add(new XText(CleanText(data.Data)));
                continue;
            }
            if (token is not HtmlTagToken tag) continue;
            var name = tag.Name.ToLowerInvariant();
            if (tag.IsEndTag)
            {
                // While suppressing content, closing a surrounding allowed element must never lift the block.
                var match = frames.FindLastIndex(frame => frame.Source == name && (!skip || frame.Blocked));
                if (match >= 0) frames.RemoveRange(match, frames.Count - match);
                continue;
            }
            var drop = skip || Blocked.Contains(name);
            var canonical = name switch { "b" => "strong", "i" => "em", "strike" or "del" => "s", _ => name };
            XElement? node = null;
            if (!drop && Allowed.Contains(canonical))
            {
                node = Element(canonical, tag, available, used, relatedImages, references, ref removed);
                if (node is not null) target.Add(node);
            }
            else if (!skip && name is not ("html" or "body")) removed++;
            if (!Void.Contains(name) && (!tag.IsEmptyElement || drop))
            {
                if (frames.Count >= 48) throw new InvalidDataException("Der formatierte Text ist zu tief verschachtelt.");
                frames.Add((name, node, drop));
            }
        }
        // A canonical root written by this class is reused without introducing a new wrapper on every save.
        if (root.Nodes().ToArray() is [XElement wrapper] && wrapper.Name.LocalName == "div" && !wrapper.HasAttributes)
            root = wrapper;
        var markup = root.ToString(SaveOptions.DisableFormatting);
        if (markup.Length > MaximumRendered) throw new InvalidDataException("Der bereinigte HTML-Text ist zu groß.");
        var links = root.Descendants("a").Where(anchor => anchor.Attribute("href") is not null)
            .Select(anchor => new PreservedMessageLink(anchor.Value, anchor.Attribute("href")!.Value)).ToArray();
        if (links.Length > 100) throw new InvalidDataException("Der Text enthält zu viele Internetadressen.");
        var plain = new StringBuilder();
        AppendPlain(root, plain);
        var text = plain.ToString().Trim('\r', '\n');
        if (Encoding.UTF8.GetByteCount(text) > MaximumMarkup)
            throw new InvalidDataException("Die Nurtextalternative überschreitet die Größenbegrenzung.");
        return new(new(markup, used.Values.ToArray()), text, links, removed)
        { LowContrast = LowContrast(root, new(0, 0, 0), new(255, 255, 255)) };
    }

    private static bool LowContrast(XElement element, RgbColor foreground, RgbColor background)
    {
        if (element.Attribute("style")?.Value is {} value)
        {
            var style = Styles(value);
            if (RgbColor.TryParse(style.GetValueOrDefault("color"), out var front)) foreground = front;
            if (RgbColor.TryParse(style.GetValueOrDefault("background-color"), out var back)) background = back;
        }
        return foreground.ContrastWith(background) < 3 && element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)) ||
            element.Elements().Any(child => LowContrast(child, foreground, background));
    }

    private static XElement? Element(string name, HtmlTagToken tag, Dictionary<string, EmbeddedMailImage> available,
        Dictionary<Guid, EmbeddedMailImage> used, IReadOnlyDictionary<string, EmbeddedMailImage>? relatedImages,
        HashSet<string>? references, ref int removed)
    {
        string? Attr(string key) => tag.Attributes.FirstOrDefault(attribute => attribute.Name.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
        var node = new XElement(name);
        var style = Styles(Attr("style"));
        if (name == "img")
        {
            var source = Attr("src") ?? "";
            EmbeddedMailImage? image = null;
            if (source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) && IncomingContentId(source[4..]) is { } id)
            {
                if (references is { Count: < MaximumImages }) references.Add(id);
                if (relatedImages is not null) relatedImages.TryGetValue(id, out image);
            }
            if (relatedImages is null) available.TryGetValue(source, out image);
            if (image is null) { removed++; return null; }
            if (used.TryAdd(image.Id, image)) MailImageRules.Validate(image.Png);
            node.SetAttributeValue("src", "cid:" + ContentId(image.Id));
            var alt = Attr("alt") ?? "";
            node.SetAttributeValue("alt", CleanText(alt[..Math.Min(alt.Length, 200)]));
            foreach (var key in new[] { "width", "height" })
                if (Pixel(Attr(key), 1, MaximumImageSide) is { } size)
                    node.SetAttributeValue(key, size[..^2]);
        }
        if (name == "a")
        {
            if (TryLink(Attr("href"), out var url)) node.SetAttributeValue("href", url);
            else if (Attr("href") is not null) removed++;
        }
        if (Attr("align") is { } alignment && Value(alignment, "left", "center", "right", "justify") is { } aligned)
            style.TryAdd("text-align", aligned);
        if (name is "td" or "th")
            foreach (var key in new[] { "colspan", "rowspan" })
                if (int.TryParse(Attr(key), NumberStyles.None, CultureInfo.InvariantCulture, out var span) && span is >= 1 and <= 12)
                    node.SetAttributeValue(key, span);
        if (style.Count > 0)
            node.SetAttributeValue("style", string.Join(';', style.OrderBy(item => item.Key).Select(item => $"{item.Key}:{item.Value}")));
        removed += tag.Attributes.Count(attribute => attribute.Name.ToLowerInvariant() is not ("style" or "align" or "src" or "alt" or "href" or "width" or "height" or "colspan" or "rowspan"));
        if (Attr("style") is { Length: > 0 } css && css.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > style.Count)
            removed++;
        return node;
    }

    private static void AppendPlain(XElement element, StringBuilder text, int ordinal = 0)
    {
        var name = element.Name.LocalName;
        if (Paragraphs.Contains(name)) Line();
        if (name == "li")
            text.Append(ordinal > 0 ? $"{ordinal}. " : "• ");
        if (name == "img") text.Append("[Bild: ").Append(element.Attribute("alt")?.Value is { Length: > 0 } alt ? alt : "eingebettetes Bild").Append(']');
        if (name == "hr") { Line(); text.Append("────────"); Line(); }
        if (name == "br") text.Append('\n');
        var index = 0;
        foreach (var child in element.Nodes())
        {
            if (child is XElement nested) AppendPlain(nested, text, name == "ol" && nested.Name.LocalName == "li" ? ++index : 0);
            else if (child is XText value) text.Append(value.Value);
        }
        if (name == "a" && element.Attribute("href")?.Value is { } url && !element.Value.Trim().Equals(url, StringComparison.Ordinal))
            text.Append(" <").Append(url).Append('>');
        if (name is "td" or "th" && element.ElementsAfterSelf().Any()) text.Append(" | ");
        if (Paragraphs.Contains(name)) Line();
        void Line() { if (text.Length > 0 && text[^1] != '\n') text.Append('\n'); }
    }

    private static string CleanText(string text) => string.Concat(text.EnumerateRunes().Where(rune =>
        rune.Value is 9 or 10 or 13 || rune.Value >= 32 && rune.Value is not (0xFFFE or 0xFFFF)).Select(rune => rune.ToString()));

    private static string? Value(string value, params string[] choices) =>
        choices.FirstOrDefault(choice => choice.Equals(value, StringComparison.OrdinalIgnoreCase));
    private static string? Font(string value)
    {
        value = value.Trim('\'', '"');
        return value is { Length: > 0 and <= 60 } && value.All(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_') ? value : null;
    }
    private static string? Color(string value) => RgbColor.TryParse(value, out var color) ? color.ToString()
        : value.ToLowerInvariant() switch
        {
            "black" => "#000000", "white" => "#FFFFFF", "red" => "#FF0000", "blue" => "#0000FF",
            "green" => "#008000", "yellow" => "#FFFF00", "gray" or "grey" => "#808080", _ => null
        };
    private static string? Pixel(string? value, int minimum, int maximum)
    {
        if (value is null) return null;
        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) value = value[..^2];
        else if (value.EndsWith("pt", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(value[..^2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var points))
            value = Math.Round(points * 4 / 3).ToString(CultureInfo.InvariantCulture);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size >= minimum && size <= maximum
            ? size.ToString(CultureInfo.InvariantCulture) + "px" : null;
    }
}
