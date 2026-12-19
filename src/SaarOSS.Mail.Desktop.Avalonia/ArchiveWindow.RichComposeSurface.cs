// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private sealed class RichComposeSurface : IDisposable
    {
        private readonly StackPanel _content = new() { Spacing = 2, Margin = new Thickness(8) };
        private readonly List<TextSection> _sections = [];
        private readonly List<Bitmap> _bitmaps = [];
        private readonly List<Button> _removeImages = [];
        private readonly List<EditorState> _undo = [], _redo = [];
        private readonly Func<bool> _highContrast;
        private readonly Action _spell;
        private XElement _root = new("div");
        private EmbeddedMailImage[] _images = [];
        private TextSection? _active;
        private XElement? _selectedImage;
        private bool _painting, _readOnly;

        private sealed record EditorState(XElement Root, EmbeddedMailImage[] Images, int FocusIndex, int Caret);

        internal RichComposeSurface(Func<bool> highContrast, Action spell)
        {
            _highContrast = highContrast;
            _spell = spell;
            View = ComposeScroll(_content);
        }

        internal Control View { get; }
        internal event Action? Changed;
        internal event Action? FormatChanged;
        internal string Selection => _active?.Box.SelectedText ?? "";
        internal CharacterFormat CurrentFormat
        {
            get
            {
                if (_active is not { } target) return CharacterFormat.Default;
                var (start, end) = target.Selection();
                if (start == end) return target.InsertionFormat(start);
                var formats = ComposeRuns.Slice(target.Runs, start, end).Select(run => run.Format).ToArray();
                if (formats.Length == 0) return CharacterFormat.Default;
                return formats[0] with
                {
                    Bold = formats.All(style => style.Bold), Italic = formats.All(style => style.Italic),
                    Underline = formats.All(style => style.Underline), Strike = formats.All(style => style.Strike),
                    Font = formats.All(style => style.Font == formats[0].Font) ? formats[0].Font : null,
                    Size = formats.All(style => style.Size == formats[0].Size) ? formats[0].Size : null
                };
            }
        }
        internal Guid? SelectedImage => _selectedImage?.Attribute("src")?.Value is { } src
            ? _images.FirstOrDefault(image => src == "cid:" + SafeMailHtml.ContentId(image.Id))?.Id : null;
        internal RichMailDocument Document => new(_root.ToString(SaveOptions.DisableFormatting), _images);

        internal void Load(RichMailDocument document, bool record = false)
        {
            var safe = SafeMailHtml.Validate(document).Document;
            if (record) Remember();
            else { _undo.Clear(); _redo.Clear(); }
            _root = XElement.Parse(safe.Html, LoadOptions.PreserveWhitespace);
            _images = safe.Images;
            Paint();
            if (record) Changed?.Invoke();
        }

        internal void Focus() => (_active ?? _sections.FirstOrDefault())?.Box.Focus();

        internal void FocusStart()
        {
            if (_sections.FirstOrDefault()?.Box is not { } box) return;
            box.Focus();
            box.SelectionStart = box.SelectionEnd = box.CaretIndex = 0;
        }

        internal void ReadOnly(bool value)
        {
            _readOnly = value;
            foreach (var section in _sections) section.Box.IsReadOnly = value;
            foreach (var button in _removeImages) button.IsEnabled = !value;
        }

        internal void Transform(Func<CharacterFormat, CharacterFormat> change)
        {
            if (_readOnly || (_active ?? _sections.FirstOrDefault()) is not { } target) return;
            var (start, end) = target.Selection();
            if (start == end)
            {
                target.Typing = change(target.InsertionFormat(start));
                target.Box.Focus();
                FormatChanged?.Invoke();
                return;
            }
            Remember();
            target.Update(ComposeRuns.Slice(target.Runs, 0, start)
                .Concat(ComposeRuns.Slice(target.Runs, start, end).Select(run => run with { Format = change(run.Format) }))
                .Concat(ComposeRuns.Slice(target.Runs, end, target.Text.Length)));
            target.Box.Focus();
            Changed?.Invoke();
        }

        internal void Toggle(Func<CharacterFormat, bool> current, Func<CharacterFormat, bool, CharacterFormat> change)
        {
            if ((_active ?? _sections.FirstOrDefault()) is not { } target) return;
            var (start, end) = target.Selection();
            var on = start == end ? !current(target.InsertionFormat(start)) :
                !ComposeRuns.Slice(target.Runs, start, end).All(run => current(run.Format));
            Transform(format => change(format, on));
        }

        internal void Align(string alignment)
        {
            if (_readOnly || (_active ?? _sections.FirstOrDefault()) is not { } target) return;
            Remember();
            var css = SafeMailHtml.Styles((string?)target.Parent.Attribute("style"));
            css["text-align"] = alignment;
            target.Parent.SetAttributeValue("style", string.Join(';', css.Select(pair => pair.Key + ":" + pair.Value)));
            target.Box.TextAlignment = Alignment(alignment);
            target.Box.Focus();
            Changed?.Invoke();
        }

        internal void List(string tag)
        {
            if (_readOnly || (_active ?? _sections.FirstOrDefault()) is not { } target) return;
            var (start, end) = target.Selection();
            if (start == end) (start, end) = (0, target.Text.Length);
            var text = target.Text[start..end];
            var cursor = start;
            var result = new XElement(tag, text.Split('\n').Select(line =>
            {
                var content = new XElement("li", ComposeRuns.Write(ComposeRuns.Slice(target.Runs, cursor, cursor + line.Length), CharacterFormat.Default));
                cursor += line.Length + 1;
                return content;
            }));
            Remember();
            target.Update(ComposeRuns.Slice(target.Runs, 0, start).Concat(ComposeRuns.Slice(target.Runs, end, target.Text.Length)));
            InsertAfter(target.Parent, result);
            Changed?.Invoke();
        }

        internal void Link(string address, string label)
        {
            if (_readOnly || (_active ?? _sections.FirstOrDefault()) is not { } target) return;
            var (start, end) = target.Selection();
            Remember();
            target.Update(ComposeRuns.Slice(target.Runs, 0, start)
                .Append(new CharacterRun(label, target.InsertionFormat(start) with { Link = address }))
                .Concat(ComposeRuns.Slice(target.Runs, end, target.Text.Length)));
            SetText(target, start + label.Length);
            Changed?.Invoke();
        }

        internal void Insert(XElement element, EmbeddedMailImage? image = null)
        {
            if (_readOnly) return;
            Remember();
            if (image is not null) _images = [.. _images, image];
            InsertAfter(_active?.Parent, element);
            Changed?.Invoke();
        }

        private void InsertAfter(XElement? reference, XElement element)
        {
            var tail = element.Name.LocalName is "img" or "table" ? new XElement("p") : null;
            var top = reference?.AncestorsAndSelf().FirstOrDefault(item => item.Parent == _root);
            if (top is null) _root.Add(element, tail);
            else top.AddAfterSelf(element, tail);
            Paint();
            var created = _sections.FirstOrDefault(section => section.Parent.AncestorsAndSelf().Contains(element)) ??
                _sections.FirstOrDefault(section => section.Parent == tail);
            if (created is not null) created.Box.Focus();
        }

        internal void Resize(XElement element, int width, int height)
        {
            if (_readOnly) return;
            Remember();
            ComposeDocument.SetImageSize(element, width, height);
            Changed?.Invoke();
        }

        internal void Undo() => Restore(_undo, _redo);
        internal void Redo() => Restore(_redo, _undo);

        private EditorState Current() => new(new XElement(_root), _images, _active is null ? 0 : _sections.IndexOf(_active), _active?.Box.CaretIndex ?? 0);

        private void Remember()
        {
            Push(_undo);
            _redo.Clear();
        }

        private void Push(List<EditorState> target)
        {
            if (target.Count == 24) target.RemoveAt(0);
            target.Add(Current());
        }

        private void Restore(List<EditorState> from, List<EditorState> to)
        {
            if (_readOnly || from.Count == 0) return;
            var state = from[^1];
            from.RemoveAt(from.Count - 1);
            Push(to);
            _root = state.Root;
            _images = state.Images;
            Paint();
            if (_sections.Count > 0) SetText(_sections[Math.Clamp(state.FocusIndex, 0, _sections.Count - 1)], state.Caret);
            Changed?.Invoke();
        }

        private void Paint()
        {
            _painting = true;
            try
            {
                Dispose();
                _content.Children.Clear();
                _sections.Clear();
                _removeImages.Clear();
                _active = null;
                _selectedImage = null;
                AddChildren(_root, _content, CharacterFormat.Default, null);
                if (_sections.Count == 0)
                {
                    var paragraph = new XElement("p");
                    _root.Add(paragraph);
                    AddSection(paragraph, _content, [], CharacterFormat.Default, null);
                }
            }
            finally { _painting = false; }
        }

        private void AddChildren(XElement parent, Panel panel, CharacterFormat inherited, string? alignment)
        {
            inherited = inherited.Inherit(parent);
            alignment = SafeMailHtml.Styles((string?)parent.Attribute("style")).GetValueOrDefault("text-align") ?? alignment;
            var nodes = parent.Nodes().ToArray();
            var group = new List<XNode>();
            foreach (var node in nodes)
            {
                if (node is not XElement element || IsInline(element))
                {
                    group.Add(node);
                    continue;
                }
                Flush();
                switch (element.Name.LocalName)
                {
                    case "img": AddImage(element, panel, alignment); break;
                    case "table": AddTable(element, panel, inherited, alignment); break;
                    case "ul":
                    case "ol": AddList(element, panel, inherited, alignment); break;
                    case "hr": panel.Children.Add(new Separator()); break;
                    default: AddChildren(element, panel, inherited, alignment); break;
                }
            }
            Flush(nodes.Length == 0 && parent.Name.LocalName is not ("ul" or "ol" or "table"));

            void Flush(bool empty = false)
            {
                if (empty || group.Any(node => node is XElement || node is XText text &&
                    (parent.Name.LocalName != "div" || !string.IsNullOrWhiteSpace(text.Value))))
                    AddSection(parent, panel, [.. group], inherited, alignment);
                group.Clear();
            }
        }

        private static bool IsInline(XElement element) => element.Name.LocalName is ("span" or "a" or "strong" or "em" or "u" or "s" or "br") &&
            element.Descendants().All(child => child.Name.LocalName is "span" or "a" or "strong" or "em" or "u" or "s" or "br");

        private void AddSection(XElement parent, Panel panel, XNode[] nodes, CharacterFormat inherited, string? alignment)
        {
            var box = new VisualComposeTextBox
            {
                IsReadOnly = _readOnly, TextAlignment = Alignment(alignment), HighContrast = _highContrast,
                FontSize = parent.Name.LocalName switch { "h1" => 22, "h2" => 19, "h3" => 17, _ => 14 }
            };
            BindBrush(box, ForegroundProperty, "Ink");
            var section = new TextSection(parent, nodes, box, inherited);
            box.DisplayRuns = () => section.Runs;
            box.Text = section.Text;
            _sections.Add(section);
            panel.Children.Add(box);
            box.GotFocus += (_, _) => { _active = section; _selectedImage = null; FormatChanged?.Invoke(); };
            box.PointerPressed += (_, _) => { section.Typing = null; FormatChanged?.Invoke(); };
            box.PropertyChanged += (_, e) =>
            {
                if (ReferenceEquals(_active, section) && (e.Property == TextBox.CaretIndexProperty ||
                    e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty))
                    FormatChanged?.Invoke();
            };
            var menu = AddComposeTextMenu(box);
            menu.Items.Add(new Separator());
            menu.Items.Add(Menu("Deutsche Rechtschreibung …", "Den Dokumenttext mit dem lokalen deutschen Wörterbuch prüfen.", _spell));
            box.GetObservable(TextBox.TextProperty).Subscribe(new TextObserver(value => OnText(section, value ?? "")));
            box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.Z or Key.Y)
                {
                    if (e.Key == Key.Z) Undo(); else Redo();
                    e.Handled = true;
                }
                else if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.B or Key.I or Key.U)
                {
                    if (e.Key == Key.B) Toggle(format => format.Bold, (format, value) => format with { Bold = value });
                    if (e.Key == Key.I) Toggle(format => format.Italic, (format, value) => format with { Italic = value });
                    if (e.Key == Key.U) Toggle(format => format.Underline, (format, value) => format with { Underline = value });
                    e.Handled = true;
                }
                else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
                    section.Typing = null;
            }, RoutingStrategies.Tunnel);
        }

        private void OnText(TextSection target, string value)
        {
            if (_painting || _readOnly || value == target.Text) return;
            var next = CleanText(value);
            var previous = target.Text;
            var prefix = 0;
            while (prefix < previous.Length && prefix < next.Length && previous[prefix] == next[prefix]) prefix++;
            if (prefix > 0 && prefix < previous.Length && char.IsLowSurrogate(previous[prefix])) prefix--;
            var suffix = 0;
            while (suffix < previous.Length - prefix && suffix < next.Length - prefix && previous[^(suffix + 1)] == next[^(suffix + 1)]) suffix++;
            if (suffix > 0 && char.IsLowSurrogate(previous[previous.Length - suffix])) suffix--;
            Remember();
            target.Update(ComposeRuns.Slice(target.Runs, 0, prefix)
                .Append(new CharacterRun(next[prefix..(next.Length - suffix)], target.InsertionFormat(prefix)))
                .Concat(ComposeRuns.Slice(target.Runs, previous.Length - suffix, previous.Length)));
            if (next != value) SetText(target, CleanText(value[..Math.Clamp(target.Box.CaretIndex, 0, value.Length)]).Length);
            Changed?.Invoke();
        }

        private static string CleanText(string value) => string.Concat(value.ReplaceLineEndings("\n").EnumerateRunes()
            .Where(rune => rune.Value is 9 or 10 || rune.Value >= 32 && rune.Value is not (0xFFFE or 0xFFFF))
            .Select(rune => rune.ToString()));

        private void SetText(TextSection section, int caret)
        {
            _painting = true;
            try
            {
                section.Box.Text = section.Text;
                section.Box.CaretIndex = Math.Clamp(caret, 0, section.Text.Length);
                section.Box.SelectionStart = section.Box.CaretIndex;
                section.Box.SelectionEnd = section.Box.CaretIndex;
                section.Box.Focus();
            }
            finally { _painting = false; }
        }

        private void AddList(XElement list, Panel parent, CharacterFormat inherited, string? alignment)
        {
            var number = 0;
            foreach (var item in list.Elements("li"))
            {
                var body = new StackPanel();
                Grid.SetColumn(body, 1);
                var marker = Text(list.Name.LocalName == "ol" ? $"{++number}." : "•");
                marker.Margin = new Thickness(4, 3, 0, 0);
                var row = new Grid { ColumnDefinitions = new("28,*"), Children = { marker, body } };
                AddChildren(item, body, inherited.Inherit(list), alignment);
                parent.Children.Add(row);
            }
        }

        private void AddTable(XElement table, Panel parent, CharacterFormat inherited, string? alignment)
        {
            var rows = table.Elements().SelectMany(item => item.Name.LocalName == "tr" ? [item] :
                item.Name.LocalName is "thead" or "tbody" or "tfoot" ? item.Elements("tr") : []).ToArray();
            var grid = new Grid { Margin = new Thickness(5, 5) };
            var occupied = new HashSet<(int Row, int Column)>();
            foreach (var (line, rowIndex) in rows.Select((item, index) => (item, index)))
            {
                while (grid.RowDefinitions.Count <= rowIndex) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var column = 0;
                foreach (var cell in line.Elements().Where(item => item.Name.LocalName is "td" or "th"))
                {
                    var width = (int?)cell.Attribute("colspan") ?? 1;
                    var height = Math.Min((int?)cell.Attribute("rowspan") ?? 1, rows.Length - rowIndex);
                    while (Enumerable.Range(column, width).Any(candidate => occupied.Contains((rowIndex, candidate)))) column++;
                    for (var y = rowIndex; y < rowIndex + height; y++)
                        for (var x = column; x < column + width; x++) occupied.Add((y, x));
                    while (grid.ColumnDefinitions.Count < column + width) grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1, GridUnitType.Star)));
                    var contents = new StackPanel();
                    AddChildren(cell, contents, inherited.Inherit(table).Inherit(line), alignment);
                    var border = new Border { Child = contents, BorderThickness = new Thickness(0.5), Padding = new Thickness(2) };
                    BindBrush(border, Border.BorderBrushProperty, "Line");
                    Grid.SetRow(border, rowIndex);
                    Grid.SetColumn(border, column);
                    Grid.SetColumnSpan(border, width);
                    Grid.SetRowSpan(border, height);
                    grid.Children.Add(border);
                    column += width;
                }
            }
            parent.Children.Add(grid);
        }

        private void AddImage(XElement element, Panel panel, string? alignment)
        {
            var asset = _images.FirstOrDefault(item => (string?)element.Attribute("src") == "cid:" + SafeMailHtml.ContentId(item.Id));
            if (asset is null) return;
            using var stream = new MemoryStream(asset.Png, writable: false);
            var bitmap = new Bitmap(stream);
            _bitmaps.Add(bitmap);
            var css = SafeMailHtml.Styles((string?)element.Attribute("style"));
            var width = (int?)element.Attribute("width") ?? Pixel("width", bitmap.PixelSize.Width);
            var height = (int?)element.Attribute("height") ?? Pixel("height", bitmap.PixelSize.Height);
            var image = new Image { Source = bitmap, Width = width, Height = height, Stretch = Stretch.Fill };
            Configure(image, (string?)element.Attribute("alt") ?? "Bild", "Eingebettetes Bild. Anklicken und mit dem Griff oder dem Menü Bildgröße bearbeiten.");
            var grab = new Border { Width = 25, Height = 22, Child = Text("↘", 16), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.BottomRightCorner) };
            Configure(grab, "Bild skalieren", "Mit der Maus Breite und Höhe ändern. Mit gedrückter Umschalttaste bleiben die Proportionen erhalten.");
            var remove = Button("Bild entfernen", "Nur dieses eingebettete Bild aus dem Dokument entfernen.", () => Run(() =>
            {
                if (_readOnly) return;
                Remember();
                element.Remove();
                var retained = _root.Descendants("img").Select(item => (string?)item.Attribute("src")).ToHashSet();
                _images = _images.Where(item => retained.Contains("cid:" + SafeMailHtml.ContentId(item.Id))).ToArray();
                Paint();
                Changed?.Invoke();
            }));
            remove.IsEnabled = !_readOnly;
            _removeImages.Add(remove);
            var row = new StackPanel { HorizontalAlignment = alignment switch
                { "center" => HorizontalAlignment.Center, "right" => HorizontalAlignment.Right, _ => HorizontalAlignment.Left },
                Margin = new Thickness(4), Children = { image, ComposeBar(grab, remove) } };
            panel.Children.Add(row);
            image.PointerPressed += (_, _) => _selectedImage = element;
            Point? origin = null;
            grab.PointerPressed += (_, e) =>
            {
                if (_readOnly || !e.GetCurrentPoint(grab).Properties.IsLeftButtonPressed) return;
                _selectedImage = element;
                origin = e.GetPosition(panel);
                e.Pointer.Capture(grab);
                e.Handled = true;
            };
            grab.PointerMoved += (_, e) =>
            {
                if (origin is not { } point || e.Pointer.Captured != grab) return;
                var movement = e.GetPosition(panel) - point;
                image.Width = Math.Clamp(width + movement.X, 1, SafeMailHtml.MaximumImageSide);
                image.Height = Math.Clamp(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? image.Width * height / width : height + movement.Y,
                    1, SafeMailHtml.MaximumImageSide);
            };
            grab.PointerReleased += (_, e) =>
            {
                if (origin is null) return;
                origin = null;
                e.Pointer.Capture(null);
                var newWidth = (int)Math.Round(image.Width);
                var newHeight = (int)Math.Round(image.Height);
                if (width != newWidth || height != newHeight) Resize(element, width = newWidth, height = newHeight);
                e.Handled = true;
            };
            grab.PointerCaptureLost += (_, _) =>
            {
                if (origin is null) return;
                origin = null;
                image.Width = width;
                image.Height = height;
            };

            int Pixel(string key, int fallback) => int.TryParse(css.GetValueOrDefault(key)?.TrimEnd('p', 'x'), out var pixels) ? pixels : fallback;
        }

        private static TextAlignment Alignment(string? value) => value switch
        {
            "center" => TextAlignment.Center, "right" => TextAlignment.Right, "justify" => TextAlignment.Justify, _ => TextAlignment.Left
        };

        public void Dispose()
        {
            foreach (var bitmap in _bitmaps) bitmap.Dispose();
            _bitmaps.Clear();
        }

        private sealed class TextSection(XElement parent, XNode[] nodes, VisualComposeTextBox box, CharacterFormat inherited)
        {
            private XNode[] _nodes = nodes;
            private readonly CharacterFormat _inherited = inherited;
            internal XElement Parent { get; } = parent;
            internal VisualComposeTextBox Box { get; } = box;
            internal CharacterRun[] Runs { get; private set; } = ComposeRuns.Read(nodes, inherited);
            internal string Text => string.Concat(Runs.Select(run => run.Text));
            internal CharacterFormat? Typing { get; set; }

            internal (int Start, int End) Selection() => (Math.Clamp(Math.Min(Box.SelectionStart, Box.SelectionEnd), 0, Text.Length),
                Math.Clamp(Math.Max(Box.SelectionStart, Box.SelectionEnd), 0, Text.Length));

            internal CharacterFormat InsertionFormat(int offset)
            {
                var index = Math.Clamp(offset - 1, 0, Math.Max(0, Text.Length - 1));
                return Typing ?? ComposeRuns.Slice(Runs, index, index + 1).FirstOrDefault()?.Format ?? _inherited;
            }

            internal void Update(IEnumerable<CharacterRun> runs)
            {
                Runs = ComposeRuns.Combine(runs);
                var replacement = ComposeRuns.Write(Runs, _inherited).ToArray();
                if (replacement.Length == 0) replacement = [new XText("")];
                if (_nodes.Length == 0) Parent.Add(replacement);
                else
                {
                    _nodes[0].AddBeforeSelf(replacement);
                    foreach (var node in _nodes) node.Remove();
                }
                _nodes = replacement;
                Box.RefreshRuns();
            }
        }

        private sealed class TextObserver(Action<string?> changed) : IObserver<string?>
        {
            public void OnNext(string? value) => changed(value);
            public void OnError(Exception error) { }
            public void OnCompleted() { }
        }
    }
}
