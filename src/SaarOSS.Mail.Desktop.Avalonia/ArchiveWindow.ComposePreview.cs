// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private sealed class ComposePreview : IDisposable
    {
        private readonly Dictionary<string, EmbeddedMailImage> _images;
        private readonly Dictionary<string, (Bitmap Bitmap, ContactImageDimensions Dimensions)> _bitmaps = [];
        private readonly XElement? _root;
        private readonly AppearanceMode _mode;
        private readonly Action<XElement>? _resize;
        private int _remaining = 2000;

        internal ComposePreview(XElement? root, EmbeddedMailImage[] images, string text, AppearanceMode mode, Action<XElement>? resize = null)
        {
            _root = root;
            _images = images.ToDictionary(item => "cid:" + SafeMailHtml.ContentId(item.Id), StringComparer.OrdinalIgnoreCase);
            _mode = mode;
            _resize = resize;
            var content = new StackPanel { Spacing = 4, Margin = new Thickness(5) };
            if (root is null) content.Children.Add(Text(text, wrap: true));
            else AddBlocks(content, root.Nodes());
            if (_remaining <= 0) content.Children.Add(Text("Vorschau wegen des Umfangs gekürzt.", wrap: true));
            View = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }

        internal Control View { get; }
        public void Dispose() { foreach (var image in _bitmaps.Values) image.Bitmap.Dispose(); }

        private void AddBlocks(Panel panel, IEnumerable<XNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (_remaining-- <= 0) break;
                if (node is XText raw)
                {
                    if (!string.IsNullOrWhiteSpace(raw.Value)) panel.Children.Add(Text(raw.Value, wrap: true));
                    continue;
                }
                if (node is not XElement item) continue;
                switch (item.Name.LocalName)
                {
                    case "img": AddImage(panel, item); break;
                    case "table": AddTable(panel, item); break;
                    case "ul":
                    case "ol":
                        var index = 0;
                        foreach (var line in item.Elements("li").Take(120))
                        {
                            var paragraph = Paragraph(line);
                            paragraph.Inlines!.Insert(0, new Run(item.Name.LocalName == "ul" ? "• " : $"{++index}. "));
                            panel.Children.Add(paragraph);
                        }
                        break;
                    case "hr": panel.Children.Add(new Separator()); break;
                    case "br": panel.Children.Add(Text(" ")); break;
                    default:
                        if (item.Elements().Any(child => IsBlock(child.Name.LocalName)) && item.Name.LocalName == "div")
                            AddBlocks(panel, item.Nodes());
                        else
                        {
                            var paragraph = Paragraph(item);
                            if (paragraph.Inlines?.Count > 0) panel.Children.Add(paragraph);
                            foreach (var embedded in item.Descendants("img").Take(SafeMailHtml.MaximumImages)) AddImage(panel, embedded);
                        }
                        break;
                }
            }
        }

        private static bool IsBlock(string name) => name is "div" or "p" or "table" or "ul" or "ol" or "blockquote" or "h1" or "h2" or "h3" or "hr";

        private TextBlock Paragraph(XElement item)
        {
            var block = Text("", wrap: true);
            block.Text = null;
            block.TextAlignment = ((string?)item.Attribute("style")) is { } raw
                ? SafeMailHtml.Styles(raw).GetValueOrDefault("text-align") switch
                {
                    "center" => TextAlignment.Center, "right" => TextAlignment.Right, "justify" => TextAlignment.Justify, _ => TextAlignment.Left
                }
                : TextAlignment.Left;
            if (item.Name.LocalName is "h1" or "h2" or "h3") block.FontSize = 18;
            AddInline(block.Inlines!, item);
            return block;
        }

        private void AddInline(InlineCollection target, XElement item)
        {
            if (_remaining-- <= 0) return;
            var name = item.Name.LocalName;
            if (name == "img") return;
            if (name == "br") { target.Add(new LineBreak()); return; }
            var span = new Span();
            var style = SafeMailHtml.Styles((string?)item.Attribute("style"));
            if (name is "strong" or "th" || style.GetValueOrDefault("font-weight") is "bold" or "700") span.FontWeight = FontWeight.Bold;
            if (name == "em" || style.GetValueOrDefault("font-style") == "italic") span.FontStyle = FontStyle.Italic;
            if (name is "a" or "u" || style.GetValueOrDefault("text-decoration")?.Contains("underline", StringComparison.Ordinal) == true)
                span.TextDecorations = TextDecorations.Underline;
            if (name == "s" || style.GetValueOrDefault("text-decoration")?.Contains("line-through", StringComparison.Ordinal) == true)
                span.TextDecorations = TextDecorations.Strikethrough;
            if (style.GetValueOrDefault("font-family") is { } font) span.FontFamily = new FontFamily(font);
            if (style.GetValueOrDefault("font-size") is { } size &&
                double.TryParse(size.AsSpan(0, size.Length - 2), CultureInfo.InvariantCulture, out var pixels)) span.FontSize = pixels;
            if (_mode != AppearanceMode.HighContrast)
            {
                if (style.GetValueOrDefault("color") is { } color && Color.TryParse(color, out var fore)) span.Foreground = new SolidColorBrush(fore);
                if (style.GetValueOrDefault("background-color") is { } background && Color.TryParse(background, out var back))
                {
                    span.Background = new SolidColorBrush(back);
                    if (span.Foreground is null) span.Foreground = back.R * 0.299 + back.G * 0.587 + back.B * 0.114 >= 145 ? Brushes.Black : Brushes.White;
                }
            }
            foreach (var content in item.Nodes())
            {
                if (_remaining-- <= 0) break;
                if (content is XText text) span.Inlines.Add(new Run(text.Value));
                else if (content is XElement child) AddInline(span.Inlines, child);
            }
            target.Add(span);
        }

        private void AddTable(Panel panel, XElement table)
        {
            const int maximumColumns = 12;
            var grid = new Grid { Margin = new Thickness(0, 3) };
            var lines = table.Elements().SelectMany(item => item.Name.LocalName == "tr" ? [item] :
                item.Name.LocalName is "thead" or "tbody" or "tfoot" ? item.Elements("tr") : []).Take(30).ToArray();
            var occupiedUntil = new int[maximumColumns];
            for (var row = 0; row < lines.Length; row++)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var column = 0;
                foreach (var cell in lines[row].Elements().Where(item => item.Name.LocalName is "td" or "th"))
                {
                    while (column < maximumColumns && occupiedUntil[column] > row) column++;
                    if (column == maximumColumns || _remaining-- <= 0) break;
                    var width = Math.Clamp((int?)cell.Attribute("colspan") ?? 1, 1, maximumColumns - column);
                    for (var i = 1; i < width; i++)
                        if (occupiedUntil[column + i] > row) { width = i; break; }
                    var height = Math.Clamp((int?)cell.Attribute("rowspan") ?? 1, 1, lines.Length - row);
                    Array.Fill(occupiedUntil, row + height, column, width);
                    while (grid.ColumnDefinitions.Count < column + width)
                        grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                    var contents = new StackPanel();
                    var paragraph = Paragraph(cell);
                    if (paragraph.Inlines?.Count > 0) contents.Children.Add(paragraph);
                    foreach (var embedded in cell.Descendants("img").Take(SafeMailHtml.MaximumImages))
                        AddImage(contents, embedded);
                    var border = new Border { Child = contents, BorderThickness = new Thickness(0.5), Padding = new Thickness(4) };
                    BindBrush(border, Border.BorderBrushProperty, "Line");
                    Grid.SetRow(border, row);
                    Grid.SetColumn(border, column);
                    Grid.SetRowSpan(border, height);
                    Grid.SetColumnSpan(border, width);
                    grid.Children.Add(border);
                    column += width;
                }
            }
            panel.Children.Add(grid);
        }

        private void AddImage(Panel panel, XElement item)
        {
            if (item.Attribute("src")?.Value is not { } address || !_images.TryGetValue(address, out var local)) return;
            if (!_bitmaps.TryGetValue(address, out var cached))
            {
                var inspected = MailImageRules.Validate(local.Png);
                using var source = new MemoryStream(local.Png, writable: false);
                cached = (new Bitmap(source), inspected);
                _bitmaps.Add(address, cached);
            }
            var (bitmap, dimensions) = cached;
            var width = (int?)item.Attribute("width") ?? dimensions.Width;
            var height = (int?)item.Attribute("height") ?? dimensions.Height;
            var image = new Image { Source = bitmap, Width = width, Height = height, MaxWidth = 660, MaxHeight = 620, Stretch = Stretch.Uniform };
            Configure(image, item.Attribute("alt")?.Value ?? "Eingebettetes Bild", "Ein lokal eingebettetes Bild aus der Nachricht.");
            var row = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left, Children = { image } };
            panel.Children.Add(row);
            if (_resize is null || _root is null) return;
            var handle = new Border
            {
                Width = 27, Height = 22, HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner), Child = Text("↘", 16)
            };
            Configure(handle, "Bildgröße mit der Maus ändern", "Am Griff ziehen. Die Proportionen des Bildes bleiben erhalten.");
            row.Children.Add(handle);
            Point? origin = null;
            handle.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
                origin = e.GetPosition(panel);
                e.Pointer.Capture(handle);
                e.Handled = true;
            };
            handle.PointerMoved += (_, e) =>
            {
                if (origin is not { } start || e.Pointer.Captured != handle) return;
                var ratio = (double)height / width;
                image.Width = Math.Clamp(width + e.GetPosition(panel).X - start.X, 1, SafeMailHtml.MaximumImageSide);
                image.Height = Math.Clamp(image.Width * ratio, 1, SafeMailHtml.MaximumImageSide);
            };
            handle.PointerReleased += (_, e) =>
            {
                if (origin is null) return;
                origin = null;
                e.Pointer.Capture(null);
                (width, height) = ((int)image.Width, (int)image.Height);
                ComposeDocument.SetImageSize(item, width, height);
                _resize(_root);
                e.Handled = true;
            };
            handle.PointerCaptureLost += (_, _) => origin = null;
        }
    }
}
