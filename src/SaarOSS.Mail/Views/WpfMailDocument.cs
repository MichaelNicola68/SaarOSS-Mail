// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal static class WpfMailDocument
{
    private static readonly HashSet<string> Blocks = ["div", "p", "h1", "h2", "h3", "blockquote", "ul", "ol", "table", "hr"];

    public static FlowDocument Read(RichMailDocument document)
    {
        var safe = SafeMailHtml.Validate(document).Document;
        var root = XElement.Parse(safe.Html, LoadOptions.PreserveWhitespace);
        var images = safe.Images.ToDictionary(image => "cid:" + SafeMailHtml.ContentId(image.Id));
        var page = new FlowDocument { FontFamily = new("Arial"), FontSize = 14, Foreground = Brushes.Black, PagePadding = new(7) };
        ReadBlocks(root, page.Blocks, images);
        if (page.Blocks.Count == 0) page.Blocks.Add(new Paragraph());
        return page;
    }

    public static RichMailContent Snapshot(FlowDocument document)
    {
        var images = new Dictionary<Guid, EmbeddedMailImage>();
        var root = new XElement("div", document.Blocks.Select(block => WriteBlock(block, images)));
        return SafeMailHtml.Validate(new(root.ToString(SaveOptions.DisableFormatting), images.Values.ToArray()));
    }

    private static void ReadBlocks(XContainer source, BlockCollection blocks, Dictionary<string, EmbeddedMailImage> images)
    {
        Paragraph? hanging = null;
        foreach (var node in source.Nodes())
        {
            if (node is XElement element && Blocks.Contains(element.Name.LocalName))
            {
                hanging = null;
                blocks.Add(ReadBlock(element, images));
            }
            else
            {
                if (hanging is null && node is XText whitespace && string.IsNullOrWhiteSpace(whitespace.Value)) continue;
                if (hanging is null) { hanging = new Paragraph(); blocks.Add(hanging); }
                if (ReadInline(node, images) is {} inline) hanging.Inlines.Add(inline);
            }
        }
    }

    private static Block ReadBlock(XElement source, Dictionary<string, EmbeddedMailImage> images)
    {
        var name = source.Name.LocalName;
        Block result;
        switch (name)
        {
            case "div":
            case "blockquote":
                var section = new Section();
                ReadBlocks(source, section.Blocks, images);
                result = section;
                break;
            case "ul":
            case "ol":
                var list = new System.Windows.Documents.List { MarkerStyle = name == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc };
                foreach (var item in source.Elements("li").Take(100))
                {
                    var entry = new ListItem();
                    ReadBlocks(item, entry.Blocks, images);
                    list.ListItems.Add(entry);
                }
                result = list;
                break;
            case "table":
                var table = new Table { CellSpacing = 0 };
                var group = new TableRowGroup();
                table.RowGroups.Add(group);
                foreach (var row in source.Elements().SelectMany(child => child.Name.LocalName == "tr" ? [child] :
                    child.Name.LocalName is "tbody" or "thead" or "tfoot" ? child.Elements("tr") : []).Take(30))
                {
                    var tableRow = new TableRow();
                    group.Rows.Add(tableRow);
                    foreach (var cell in row.Elements().Where(child => child.Name.LocalName is "td" or "th").Take(12))
                    {
                        var tableCell = new TableCell { Padding = new(4), BorderThickness = new(1), BorderBrush = Brushes.Gray,
                            ColumnSpan = Math.Clamp(Number(cell.Attribute("colspan")?.Value, 1), 1, 12),
                            RowSpan = Math.Clamp(Number(cell.Attribute("rowspan")?.Value, 1), 1, 12) };
                        ReadBlocks(cell, tableCell.Blocks, images);
                        ApplyStyle(tableCell, cell);
                        if (cell.Name.LocalName == "th") tableCell.FontWeight = FontWeights.Bold;
                        tableRow.Cells.Add(tableCell);
                    }
                }
                var width = SafeMailHtml.Styles(source.Attribute("style")?.Value).GetValueOrDefault("width");
                if (width is not null)
                {
                    var columns = Math.Clamp(group.Rows.Select(row => row.Cells.Count).DefaultIfEmpty(1).Max(), 1, 12);
                    for (var index = 0; index < columns; index++) table.Columns.Add(new TableColumn { Width = new GridLength(Number(width, 420) / (double)columns) });
                }
                result = table;
                break;
            case "hr":
                return new BlockUIContainer(new Separator()) { Margin = new(0, 4, 0, 4) };
            default:
                var paragraph = new Paragraph { Margin = new(0, 0, 0, 4) };
                foreach (var node in source.Nodes())
                    if (ReadInline(node, images) is {} inline) paragraph.Inlines.Add(inline);
                if (name is "h1" or "h2" or "h3")
                {
                    paragraph.FontWeight = FontWeights.Bold;
                    paragraph.FontSize = name == "h1" ? 27 : name == "h2" ? 22 : 18;
                }
                result = paragraph;
                break;
        }
        ApplyStyle(result, source);
        return result;
    }

    private static Inline? ReadInline(XNode node, Dictionary<string, EmbeddedMailImage> images)
    {
        if (node is XText text) return new Run(text.Value);
        if (node is not XElement source) return null;
        var name = source.Name.LocalName;
        if (name == "br") return new LineBreak();
        if (name == "img")
        {
            if (source.Attribute("src")?.Value is not {} id || !images.TryGetValue(id, out var asset)) return null;
            var picture = new MailImageElement(asset, source.Attribute("alt")?.Value ?? "",
                Number(source.Attribute("width")?.Value, 0), Number(source.Attribute("height")?.Value, 0));
            return new InlineUIContainer(picture) { BaselineAlignment = BaselineAlignment.Center };
        }
        Span span = name switch
        {
            "strong" => new Bold(), "em" => new Italic(), "u" => new Underline(),
            "a" when source.Attribute("href")?.Value is {} link => new Hyperlink { Tag = link, ToolTip = link, Focusable = false },
            _ => new Span()
        };
        if (name == "s") span.TextDecorations = TextDecorations.Strikethrough;
        ApplyStyle(span, source);
        foreach (var nested in source.Nodes())
            if (ReadInline(nested, images) is {} inline) span.Inlines.Add(inline);
        return span;
    }

    private static XElement WriteBlock(Block block, Dictionary<Guid, EmbeddedMailImage> images)
    {
        var result = block switch
        {
            Paragraph paragraph => new XElement("p", paragraph.Inlines.Select(inline => WriteInline(inline, images))),
            Section section => new XElement("div", section.Blocks.Select(child => WriteBlock(child, images))),
            System.Windows.Documents.List list => new XElement(list.MarkerStyle == TextMarkerStyle.Decimal ? "ol" : "ul",
                list.ListItems.Select(item => new XElement("li", item.Blocks.Select(child => WriteBlock(child, images))))),
            Table table => WriteTable(table, images),
            BlockUIContainer { Child: Separator } => new XElement("hr"),
            _ => new XElement("p")
        };
        var css = Style(block);
        if (block is Table columns)
        {
            css.Add("border-collapse:collapse");
            if (columns.Columns.Count > 0 && columns.Columns.All(column => column.Width.IsAbsolute))
                css.Add("width:" + Pixel(columns.Columns.Sum(column => column.Width.Value)));
        }
        SetStyle(result, css);
        return result;
    }

    private static XElement WriteTable(Table table, Dictionary<Guid, EmbeddedMailImage> images) =>
        new("table", table.RowGroups.Select(group => new XElement("tbody",
            group.Rows.Select(row => new XElement("tr", row.Cells.Select(cell => WriteCell(cell, images)))))));

    private static XElement WriteCell(TableCell cell, Dictionary<Guid, EmbeddedMailImage> images)
    {
        var node = new XElement("td", cell.Blocks.Select(block => WriteBlock(block, images)));
        if (cell.ColumnSpan > 1) node.SetAttributeValue("colspan", cell.ColumnSpan);
        if (cell.RowSpan > 1) node.SetAttributeValue("rowspan", cell.RowSpan);
        var css = Style(cell);
        css.Add("border-width:" + Pixel(cell.BorderThickness.Left));
        css.Add("border-style:" + (cell.Tag as string ?? "solid"));
        if (cell.BorderBrush is SolidColorBrush brush) css.Add("border-color:" + Hex(brush.Color));
        SetStyle(node, css);
        return node;
    }

    private static object? WriteInline(Inline inline, Dictionary<Guid, EmbeddedMailImage> images)
    {
        if (inline is LineBreak) return new XElement("br");
        if (inline is InlineUIContainer { Child: MailImageElement picture })
        {
            images.TryAdd(picture.Asset.Id, picture.Asset);
            return new XElement("img",
                new XAttribute("src", "cid:" + SafeMailHtml.ContentId(picture.Asset.Id)), new XAttribute("alt", picture.Alternative),
                new XAttribute("width", (int)picture.Width), new XAttribute("height", (int)picture.Height));
        }
        if (inline is not (Span or Run)) return null;
        var css = Style(inline);
        if (inline is Run run && css.Count == 0) return new XText(Clean(run.Text));
        var content = inline is Run styled ? new object[] { new XText(Clean(styled.Text)) } :
            ((Span)inline).Inlines.Select(child => WriteInline(child, images)).ToArray();
        var node = new XElement(inline switch
        {
            Hyperlink { Tag: string } => "a", Bold => "strong", Italic => "em", Underline => "u", _ => "span"
        }, content);
        if (inline is Hyperlink { Tag: string address } && SafeMailHtml.TryLink(address, out var link)) node.SetAttributeValue("href", link);
        SetStyle(node, css);
        return node;
    }

    private static List<string> Style(TextElement element)
    {
        var css = new List<string>();
        if (element.ReadLocalValue(TextElement.FontFamilyProperty) is FontFamily font) css.Add("font-family:" + font.Source);
        if (element.ReadLocalValue(TextElement.FontSizeProperty) is double size) css.Add("font-size:" + Pixel(size));
        if (element.ReadLocalValue(TextElement.FontWeightProperty) is FontWeight weight) css.Add("font-weight:" + (weight >= FontWeights.SemiBold ? "bold" : "normal"));
        if (element.ReadLocalValue(TextElement.FontStyleProperty) is FontStyle style) css.Add("font-style:" + (style == FontStyles.Normal ? "normal" : "italic"));
        if (element.ReadLocalValue(TextElement.ForegroundProperty) is SolidColorBrush fore) css.Add("color:" + Hex(fore.Color));
        if (element.ReadLocalValue(TextElement.BackgroundProperty) is SolidColorBrush back && back.Color.A != 0) css.Add("background-color:" + Hex(back.Color));
        if (element is Inline { TextDecorations: { Count: > 0 } decorations })
        {
            var active = decorations.Select(decoration => decoration.Location).ToHashSet();
            var types = new[] { active.Contains(TextDecorationLocation.Underline) ? "underline" : "",
                active.Contains(TextDecorationLocation.Strikethrough) ? "line-through" : "" };
            var joined = string.Join(' ', types.Where(part => part.Length > 0));
            if (joined.Length > 0 && element is not Hyperlink) css.Add("text-decoration:" + joined);
        }
        if (element is Block block)
        {
            if (block.TextAlignment != TextAlignment.Left) css.Add("text-align:" + block.TextAlignment.ToString().ToLowerInvariant());
            if (block.Margin.Left > 0) css.Add("margin-left:" + Pixel(block.Margin.Left));
            if (block.Margin.Bottom > 0) css.Add("margin-bottom:" + Pixel(block.Margin.Bottom));
        }
        if (element is TableCell cell && cell.TextAlignment != TextAlignment.Left)
            css.Add("text-align:" + cell.TextAlignment.ToString().ToLowerInvariant());
        return css;
    }

    private static void ApplyStyle(TextElement element, XElement source)
    {
        var css = SafeMailHtml.Styles(source.Attribute("style")?.Value);
        if (css.TryGetValue("font-family", out var font)) element.FontFamily = new(font);
        if (css.TryGetValue("font-size", out var size)) element.FontSize = Number(size, 14);
        if (css.TryGetValue("font-weight", out var weight)) element.FontWeight = weight is "bold" or "700" ? FontWeights.Bold : FontWeights.Normal;
        if (css.TryGetValue("font-style", out var style)) element.FontStyle = style == "italic" ? FontStyles.Italic : FontStyles.Normal;
        if (css.TryGetValue("color", out var color)) element.Foreground = Brush(color);
        if (css.TryGetValue("background-color", out var background)) element.Background = Brush(background);
        if (element is Inline inline && css.TryGetValue("text-decoration", out var decoration))
        {
            var active = new TextDecorationCollection();
            if (decoration.Contains("underline", StringComparison.Ordinal)) active.Add(TextDecorations.Underline[0]);
            if (decoration.Contains("line-through", StringComparison.Ordinal)) active.Add(TextDecorations.Strikethrough[0]);
            inline.TextDecorations = active;
        }
        if (element is Block block)
        {
            if (css.TryGetValue("text-align", out var align) && Enum.TryParse<TextAlignment>(align, true, out var alignment))
                block.TextAlignment = alignment;
            var left = Number(css.GetValueOrDefault("margin-left"), 0);
            var bottom = Number(css.GetValueOrDefault("margin-bottom"), 4);
            block.Margin = new(left, 0, 0, bottom);
        }
        if (element is TableCell cell)
        {
            if (css.TryGetValue("text-align", out var align) && Enum.TryParse<TextAlignment>(align, true, out var alignment))
                cell.TextAlignment = alignment;
            cell.Tag = css.GetValueOrDefault("border-style") ?? "solid";
            if (css.TryGetValue("border-width", out var border)) cell.BorderThickness = new(Number(border, 1));
            if (css.TryGetValue("border-color", out var borderColor)) cell.BorderBrush = Brush(borderColor);
        }
    }

    private static string Clean(string text) => string.Concat(text.EnumerateRunes()
        .Where(rune => rune.Value is 9 or 10 or 13 || rune.Value >= 32 && rune.Value is not (0xFFFE or 0xFFFF))
        .Select(rune => rune.ToString()));
    private static void SetStyle(XElement element, List<string> css) { if (css.Count > 0) element.SetAttributeValue("style", string.Join(';', css)); }
    private static string Pixel(double value) => (Math.Clamp(double.IsFinite(value) ? (int)Math.Round(value) : 0, 0, SafeMailHtml.MaximumImageSide)).ToString(CultureInfo.InvariantCulture) + "px";
    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    private static int Number(string? value, int fallback) => int.TryParse(value?.Replace("px", "", StringComparison.Ordinal),
        NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : fallback;
    internal static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}

internal sealed class MailImageElement : Grid
{
    private readonly Image _image;
    public EmbeddedMailImage Asset { get; private set; }
    public string Alternative { get; private set; }
    public bool KeepRatio { get; set; } = true;
    public Func<bool>? CanResize { get; set; }
    public event EventHandler? Resized;
    public int OriginalWidth { get; private set; }
    public int OriginalHeight { get; private set; }

    public MailImageElement(EmbeddedMailImage image, string alt, int width, int height)
    {
        Asset = image;
        Alternative = alt;
        _image = new Image { Stretch = Stretch.Fill };
        Children.Add(_image);
        var thumb = new Thumb { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Cursor = System.Windows.Input.Cursors.SizeNWSE,
            ToolTip = "Bild mit der Maus skalieren. Numerische Einstellungen findest du unter „Bild bearbeiten“." };
        thumb.DragDelta += (_, args) =>
        {
            if (CanResize?.Invoke() == true) SetDimensions(Math.Max(16, Width + args.HorizontalChange), Math.Max(16, Height + args.VerticalChange));
        };
        thumb.DragCompleted += (_, _) => Resized?.Invoke(this, EventArgs.Empty);
        Children.Add(thumb);
        Replace(image);
        SetAlternative(alt);
        SetSize(width > 0 ? width : Math.Min(OriginalWidth, 440), height > 0 ? height : Math.Min(OriginalWidth, 440) * OriginalHeight / (double)OriginalWidth);
    }

    public void Replace(EmbeddedMailImage image)
    {
        Asset = image;
        var frame = EditorImageAdapter.Display(image);
        OriginalWidth = frame.PixelWidth;
        OriginalHeight = frame.PixelHeight;
        _image.Source = frame;
    }
    public void SetAlternative(string text)
    {
        Alternative = text;
        AutomationProperties.SetName(_image, text.Length == 0 ? "Eingebettetes Bild" : text);
        _image.ToolTip = AutomationProperties.GetName(_image);
    }
    public void SetSize(double width, double height)
    {
        Width = Math.Clamp(width, 16, SafeMailHtml.MaximumImageSide);
        Height = Math.Clamp(height, 16, SafeMailHtml.MaximumImageSide);
    }
    public void SetDimensions(double width, double height)
    {
        if (KeepRatio)
        {
            width = Math.Clamp(width, Math.Max(16d, 16d * OriginalWidth / OriginalHeight),
                Math.Min(SafeMailHtml.MaximumImageSide, SafeMailHtml.MaximumImageSide * OriginalWidth / (double)OriginalHeight));
            height = width * OriginalHeight / OriginalWidth;
        }
        SetSize(width, height);
    }
}
