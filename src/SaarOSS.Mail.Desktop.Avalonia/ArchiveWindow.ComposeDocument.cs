// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private sealed class ComposeDocument
    {
        private readonly ArchiveWindow _host;
        private readonly Window _window;
        private readonly TextBlock _notice;
        private readonly TextBox _input = new()
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsUndoEnabled = true, MaxLength = SafeMailHtml.MaximumMarkup
        };
        private readonly WrapPanel _formatting = new() { ItemSpacing = 4, LineSpacing = 4 };
        private readonly WrapPanel _moreFormatting;
        private readonly ToggleButton _advanced = new() { Content = "Erweitert" };
        private readonly ToggleButton _format = new() { Content = "Formatierter Text" };
        private readonly ToggleButton _source = new() { Content = "HTML-Quelltext" };
        private readonly ComboBox _font = new() { PlaceholderText = "Schriftart", MinWidth = 115 };
        private readonly ComboBox _size = new() { PlaceholderText = "14 px", MinWidth = 72 };
        private readonly List<(Button Button, Func<CharacterFormat, bool> Active)> _styleButtons = [];
        private readonly ContentControl _body = new();
        private readonly RichComposeSurface _visual;
        private readonly List<EmbeddedMailImage> _images = [];
        private bool _loading;
        private bool _readOnly;
        private bool _richMode;
        private bool _sourceMode;
        private bool _syncStyle;
        private bool IsVisual => _richMode && !_sourceMode;

        internal ComposeDocument(ArchiveWindow host, Window window, TextBlock notice)
        {
            _host = host;
            _window = window;
            _notice = notice;
            _font.PlaceholderText = window.FontFamily.Name == FontFamily.Default.Name
                ? "Systemschrift" : window.FontFamily.Name;
            _visual = new(() => host._layout.Appearance.Mode == AppearanceMode.HighContrast, () => _ = SpellAsync());
            _visual.Changed += () => { if (!_loading) { RefreshStyle(); Changed?.Invoke(); } };
            _visual.FormatChanged += RefreshStyle;
            window.Closed += (_, _) => _visual.Dispose();
            Configure(_input, "Nachrichtentext", "Nurtext oder im erweiterten Modus den HTML-Quelltext bearbeiten.");
            var editContext = AddComposeTextMenu(_input);
            editContext.Items.Add(new Separator());
            editContext.Items.Add(Menu("Deutsche Rechtschreibung …", "Den Text mit dem lokalen deutschen Wörterbuch prüfen.", () => _ = SpellAsync()));
            Configure(_format, "Formatierter Text", "Zwischen Nurtext und dem visuellen Editor für formatierten Text wechseln.");
            Configure(_source, "HTML-Quelltext", "Den optionalen erweiterten Modus für HTML-Quelltext ein- oder ausschalten.");
            Configure(_advanced, "Erweitert", "HTML-Quelltext, Vorschau, Rechtschreibung und weitere Formatierungen ein- oder ausblenden.");
            _format.IsCheckedChanged += async (_, _) => await ChangeFormatAsync();
            _source.IsCheckedChanged += async (_, _) => await ChangeSourceAsync();
            _input.PropertyChanged += (_, e) => { if (!_loading && e.Property == TextBox.TextProperty) Changed?.Invoke(); };

            var common = new WrapPanel { ItemSpacing = 4, LineSpacing = 4, Children = {
                _format, FormatButton("↶", "Rückgängig", "Die letzte Texteingabe oder Formatierung rückgängig machen.", () => Run(() =>
                { if (IsVisual) _visual.Undo(); else _input.Undo(); })),
                FormatButton("↷", "Wiederholen", "Eine rückgängig gemachte Änderung wieder übernehmen.", () => Run(() =>
                { if (IsVisual) _visual.Redo(); else _input.Redo(); })),
                _advanced
            } };
            Choose(_font, "Schriftart", ["Arial", "Calibri", "Verdana", "Georgia", "Courier New"],
                value => Replace("span", "font-family:" + value));
            Choose(_size, "Schriftgröße", ["11", "14", "16", "20", "24", "32"],
                value => Replace("span", "font-size:" + value + "px"));
            AddStyle("F", "Fett", "strong", style => style.Bold);
            AddStyle("K", "Kursiv", "em", style => style.Italic);
            AddStyle("U̲", "Unterstrichen", "u", style => style.Underline);
            AddStyle("D̶", "Durchgestrichen", "s", style => style.Strike);
            var more = ComposeBar(_source,
                Button("Vorschau …", "Den bereinigten Inhalt ohne externe Verbindungen als lokale Vorschau zeigen.", PreviewAsync),
                Button("Rechtschreibung …", "Den deutschen Text mit einem verfügbaren lokalen Wörterbuch prüfen.", SpellAsync));
            AddChoices("Textfarbe", ["Schwarz", "Blau", "Dunkelgrün", "Dunkelrot"], value => Replace("span", value switch
            {
                "Blau" => "color:#164A83",
                "Dunkelgrün" => "color:#23602F",
                "Dunkelrot" => "color:#842B36",
                _ => "color:#20242A"
            }), more);
            AddChoices("Hervorhebung", ["Gelb", "Hellblau", "Hellgrün"], value => Replace("span", value switch
            {
                "Hellblau" => "background-color:#D7ECFF",
                "Hellgrün" => "background-color:#DCF2D8",
                _ => "background-color:#FFF1A3"
            }), more);
            AddChoices("Ausrichtung", ["Links", "Mittig", "Rechts", "Blocksatz"], value => Replace("div", "text-align:" + (value switch
            {
                "Mittig" => "center", "Rechts" => "right", "Blocksatz" => "justify", _ => "left"
            })), more);
            more.Children.Add(Button("Aufzählung", "Markierte Zeilen als Aufzählung einfügen.", () => ListAsync("ul")));
            more.Children.Add(Button("Nummerierung", "Markierte Zeilen als nummerierte Liste einfügen.", () => ListAsync("ol")));
            more.Children.Add(Button("Tabelle …", "Eine Tabelle mit ausgewählter Zeilen- und Spaltenzahl einfügen.", TableAsync));
            more.Children.Add(Button("Internetadresse …", "Eine HTTP- oder HTTPS-Adresse als Link einfügen.", LinkAsync));
            more.Children.Add(Button("Bild oder Logo …", "Ein lokales Bild bereinigen und in die Nachricht einbetten.", AddImageAsync));
            more.Children.Add(Button("Bildgröße …", "Die Breite und Höhe eines eingebetteten Bildes in Pixel einstellen.", async () =>
            {
                try { await ImageSizeAsync(); }
                catch (Exception error) when (ComposeProblem(error)) { Notice("Die Bildgröße konnte nicht aus dem HTML-Entwurf gelesen werden."); }
            }));
            more.Children.Add(Button("Formatierung entfernen", "Schrift, Farbe und Hervorhebung in der Auswahl zurücksetzen.", ClearFormatting));
            _moreFormatting = more;
            _advanced.IsCheckedChanged += (_, _) => _moreFormatting.IsVisible = _advanced.IsChecked == true;
            var writing = Panel(_body, "Panel");
            writing.Padding = new Thickness(3);
            View = StackGrid("Auto,Auto,Auto,*", common, _formatting, _moreFormatting, writing);
            ApplySurface();
        }

        private static Button FormatButton(string symbol, string label, string tip, Func<Task> command)
        {
            var button = Button(label, tip, command);
            button.Content = symbol;
            button.MinWidth = 36;
            button.Padding = new Thickness(8, 3);
            return button;
        }

        private void AddStyle(string symbol, string label, string element, Func<CharacterFormat, bool> active)
        {
            var button = FormatButton(symbol, label, label + " an der Schreibposition oder für die Auswahl umschalten.", () => Replace(element));
            _formatting.Children.Add(button);
            _styleButtons.Add((button, active));
        }

        private void Choose(ComboBox input, string label, string[] options, Func<string, Task> apply)
        {
            input.ItemsSource = options;
            Configure(input, label, label + " für die aktuelle Auswahl oder den folgenden Text wählen.");
            input.SelectionChanged += async (_, _) =>
            {
                if (!_syncStyle && !_loading && IsVisual && input.SelectedItem is string value) await apply(value);
            };
            _formatting.Children.Add(input);
        }

        private void RefreshStyle()
        {
            if (!IsVisual) return;
            var style = _visual.CurrentFormat;
            foreach (var (button, active) in _styleButtons)
                button.Classes.Set("primary", active(style));
            _syncStyle = true;
            try
            {
                _font.SelectedItem = style.Font;
                _size.SelectedItem = style.Size?.Replace("px", "", StringComparison.Ordinal);
            }
            finally { _syncStyle = false; }
        }

        internal Control View { get; }
        internal event Action? Changed;
        internal void Focus()
        {
            if (IsVisual) _visual.Focus();
            else _input.Focus();
        }

        internal void FocusStart()
        {
            if (IsVisual) _visual.FocusStart();
            else
            {
                _input.Focus();
                _input.SelectionStart = _input.SelectionEnd = _input.CaretIndex = 0;
            }
        }

        internal void ReadOnly(bool value)
        {
            _readOnly = value;
            _format.IsEnabled = _source.IsEnabled = !value;
            _formatting.IsEnabled = !value;
            _moreFormatting.IsEnabled = !value;
            _input.IsReadOnly = value;
            _visual.ReadOnly(value);
        }

        internal void Load(string text, RichMailDocument? document, bool visualForNew = false)
        {
            if (document is null && visualForNew) document = new(SafeMailHtml.PlainMarkup(text), []);
            var rich = document is null ? null : SafeMailHtml.Validate(document).Document;
            _loading = true;
            try
            {
                _images.Clear();
                if (rich is not null) _images.AddRange(rich.Images);
                _richMode = rich is not null;
                _sourceMode = false;
                _format.IsChecked = _richMode;
                _source.IsChecked = false;
                if (rich is not null) _visual.Load(rich);
                _input.MaxLength = rich is null ? SafeMailHtml.MaximumMarkup : 1024 * 1024;
                _input.IsUndoEnabled = false;
                _input.Text = rich?.Html ?? text;
                _input.IsUndoEnabled = true;
                ApplySurface();
            }
            finally { _loading = false; }
        }

        internal (string Text, RichMailDocument? Rich) Snapshot()
        {
            var text = _input.Text ?? "";
            if (!_richMode) return (text, null);
            var rich = IsVisual ? _visual.Document : new RichMailDocument(text, [.. _images]);
            return (SafeMailHtml.Validate(rich).PlainText, rich);
        }

        private async Task ChangeFormatAsync()
        {
            if (_loading) return;
            var rich = _format.IsChecked == true;
            var text = _input.Text ?? "";
            try
            {
                _format.IsEnabled = false;
                if (rich) Load("", new(SafeMailHtml.PlainMarkup(text), []));
                else if (await _host.ComposeConfirmAsync(_window, "Zu Nurtext wechseln",
                    "Beim Wechsel gehen Bilder, Tabellenlayout und Formatierungen verloren.", "Zu Nurtext wechseln"))
                    Load(Snapshot().Text, null);
                else { RestoreFormat(); return; }
                Changed?.Invoke();
            }
            catch (Exception error) when (ComposeProblem(error)) { RestoreFormat(); Notice("Das Nachrichtenformat konnte nicht gewechselt werden."); }
            finally { _format.IsEnabled = !_readOnly; Focus(); }

            void RestoreFormat()
            {
                _loading = true;
                _format.IsChecked = !rich;
                _loading = false;
            }
        }

        private void ApplySurface()
        {
            _formatting.IsVisible = IsVisual;
            _moreFormatting.IsVisible = _advanced.IsChecked == true;
            _source.IsVisible = _richMode;
            _body.Content = IsVisual ? _visual.View : _input;
            RefreshStyle();
        }

        private async Task ChangeSourceAsync()
        {
            if (_loading || !_richMode || _sourceMode == (_source.IsChecked == true)) return;
            _loading = true;
            try
            {
                if (_source.IsChecked == true)
                {
                    var document = _visual.Document;
                    _images.Clear();
                    _images.AddRange(document.Images);
                    _input.Text = document.Html;
                    _sourceMode = true;
                }
                else
                {
                    var safe = SafeMailHtml.Validate(new(_input.Text ?? "", [.. _images]));
                    if (safe.RemovedItems > 0 && !await _host.ComposeConfirmAsync(_window, "HTML bereinigen",
                        $"Die HTML-Prüfung entfernt {safe.RemovedItems} nicht zulässige Elemente oder Angaben.", "Bereinigt visuell öffnen"))
                    {
                        _source.IsChecked = true;
                        return;
                    }
                    _visual.Load(safe.Document, record: true);
                    _sourceMode = false;
                    if (safe.RemovedItems > 0) Changed?.Invoke();
                }
                ApplySurface();
            }
            catch (Exception error) when (ComposeProblem(error))
            {
                _source.IsChecked = _sourceMode;
                Notice("Der HTML-Quelltext überschreitet die Grenzen für die sichere visuelle Bearbeitung.");
            }
            finally { _loading = false; Focus(); }
        }

        private void AddChoices(string label, string[] options, Func<string, Task> apply, Panel? panel = null)
        {
            var menu = new ContextMenu();
            foreach (var value in options) menu.Items.Add(Menu(value, label + " auf die markierte Stelle anwenden.", () => _ = apply(value)));
            Button button = null!;
            button = Button(label + " …", label + " für die markierte Stelle wählen.", () => Run(() => menu.Open(button)));
            (panel ?? _formatting).Children.Add(button);
        }

        private Task Replace(string element, string? style = null)
        {
            if (IsVisual)
                return Run(() =>
                {
                    switch (element)
                    {
                        case "strong": _visual.Toggle(format => format.Bold, (format, value) => format with { Bold = value }); break;
                        case "em": _visual.Toggle(format => format.Italic, (format, value) => format with { Italic = value }); break;
                        case "u": _visual.Toggle(format => format.Underline, (format, value) => format with { Underline = value }); break;
                        case "s": _visual.Toggle(format => format.Strike, (format, value) => format with { Strike = value }); break;
                        case "div":
                            _visual.Align(SafeMailHtml.Styles(style).GetValueOrDefault("text-align") ?? "left"); break;
                        default:
                            var css = SafeMailHtml.Styles(style);
                            _visual.Transform(format => format with
                            {
                                Font = css.GetValueOrDefault("font-family") ?? format.Font, Size = css.GetValueOrDefault("font-size") ?? format.Size,
                                Color = css.GetValueOrDefault("color") ?? format.Color, Highlight = css.GetValueOrDefault("background-color") ?? format.Highlight
                            });
                            break;
                    }
                });
            var node = new XElement(element, SelectedLines().SelectMany((line, index) => index == 0 ? new XNode[] { new XText(line) } : [new XElement("br"), new XText(line)]));
            if (style is not null) node.SetAttributeValue("style", style);
            return Run(() => Insert(node));
        }

        private Task ListAsync(string tag) => Run(() =>
        {
            if (IsVisual) _visual.List(tag);
            else Insert(new XElement(tag, SelectedLines().Select(line => new XElement("li", line))));
        });

        private Task ClearFormatting() => Run(() =>
        {
            try
            {
                if (IsVisual) _visual.Transform(format => CharacterFormat.Default with { Link = format.Link });
                else if (_input.SelectedText is { Length: > 0 } selected)
                    _input.SelectedText = SafeMailHtml.PlainMarkup(SafeMailHtml.Import(selected).PlainText);
            }
            catch (Exception error) when (ComposeProblem(error))
            {
                Notice("Die ausgewählte Formatierung konnte nicht sicher entfernt werden.");
            }
        });

        private string[] SelectedLines() => (_input.SelectedText ?? "").ReplaceLineEndings("\n").Split('\n');

        private void Insert(XElement node)
        {
            if (_readOnly) return;
            if (IsVisual) { _visual.Insert(node); return; }
            _input.SelectedText = node.ToString(SaveOptions.DisableFormatting);
            _input.Focus();
        }

        private async Task TableAsync()
        {
            var rows = new NumericUpDown { Minimum = 1, Maximum = 12, Value = 2 };
            var columns = new NumericUpDown { Minimum = 1, Maximum = 8, Value = 2 };
            Configure(rows, "Tabellenzeilen", "Anzahl der Zeilen auswählen.");
            Configure(columns, "Tabellenspalten", "Anzahl der Spalten auswählen.");
            var dialog = _host.ComposeDialog("SaarOSS Mail · Tabelle", 420, 290);
            var insert = Button("Tabelle einfügen", "Die Tabelle an der aktuellen Textstelle einfügen.", () => Run(() => dialog.Close(true)));
            dialog.Content = DialogContent(Text("Zeilen"), rows, Text("Spalten"), columns, Actions(Cancel(dialog), insert));
            if (await dialog.ShowDialog<bool>(_window))
                Insert(new XElement("table", Enumerable.Range(0, (int)(rows.Value ?? 2)).Select(_ =>
                    new XElement("tr", Enumerable.Range(0, (int)(columns.Value ?? 2)).Select(_ => new XElement("td", "Zelle"))))));
        }

        private async Task LinkAsync()
        {
            var dialog = _host.ComposeDialog("SaarOSS Mail · Internetadresse", 515, 260);
            var address = new TextBox { MaxLength = 2048, PlaceholderText = "https://" };
            var label = new TextBox { MaxLength = 256, Text = IsVisual ? _visual.Selection : _input.SelectedText };
            var notice = Text("", wrap: true);
            Configure(address, "Internetadresse", "Vollständiges HTTP- oder HTTPS-Ziel eingeben.");
            Configure(label, "Anzeigetext", "Den sichtbaren Text des Links eingeben.");
            var accept = Button("Link einfügen", "Das geprüfte Ziel einfügen. Die Adresse wird dabei nicht aufgerufen.", () => Run(() =>
            {
                if (SafeMailHtml.TryLink(address.Text, out var link)) dialog.Close(new XElement("a", new XAttribute("href", link),
                    string.IsNullOrWhiteSpace(label.Text) ? link : label.Text));
                else notice.Text = "Gib eine vollständige HTTP- oder HTTPS-Adresse ein.";
            }));
            dialog.Content = DialogContent(Text("Adresse"), address, Text("Anzeigetext"), label, notice, Actions(Cancel(dialog), accept));
            if (await dialog.ShowDialog<XElement?>(_window) is { } node)
            {
                if (IsVisual) _visual.Link(node.Attribute("href")!.Value, node.Value);
                else Insert(node);
            }
        }

        private async Task AddImageAsync()
        {
            try
            {
                var files = await _window.StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "Lokales Bild oder Firmenlogo auswählen",
                    FileTypeFilter = [new("PNG oder JPEG") { Patterns = ["*.png", "*.jpg", "*.jpeg"] }]
                });
                if (files.SingleOrDefault()?.TryGetLocalPath() is not { } path || _readOnly) return;
                var image = await Task.Run(() => NormalizeImage(path));
                EmbeddedMailImage[] existing = IsVisual ? _visual.Document.Images : [.. _images];
                if (existing.Length >= SafeMailHtml.MaximumImages || existing.Sum(item => item.Png.Length) + image.Png.Length > SafeMailHtml.MaximumImageTotal)
                    throw new InvalidDataException("Das Limit für eingebettete Bilder ist erreicht.");
                var dimensions = MailImageRules.Validate(image.Png);
                var width = Math.Min(540, dimensions.Width);
                var height = Math.Max(1, (int)Math.Round((double)dimensions.Height * width / dimensions.Width));
                var node = new XElement("img", new XAttribute("src", "cid:" + SafeMailHtml.ContentId(image.Id)),
                    new XAttribute("alt", "Eingebettetes Bild"), new XAttribute("width", width), new XAttribute("height", height));
                if (IsVisual) _visual.Insert(node, image);
                else { _images.Add(image); Insert(node); }
            }
            catch (Exception error) when (ComposeProblem(error)) { Notice("Das Bild konnte nicht sicher eingebettet werden oder ist zu groß."); }
        }

        private static EmbeddedMailImage NormalizeImage(string path)
        {
            var input = OutgoingReviewer.ReadLocalContent(path, ContactPhotoRules.MaximumInput);
            try
            {
                var size = ContactPhotoRules.Inspect(input);
                using var source = new MemoryStream(input, writable: false);
                var max = Math.Max(size.Width, size.Height);
                using var bitmap = max > SafeMailHtml.MaximumImageSide
                    ? Bitmap.DecodeToWidth(source, Math.Max(1, (int)((long)size.Width * SafeMailHtml.MaximumImageSide / max)))
                    : new Bitmap(source);
                using var output = new MemoryStream();
                bitmap.Save(output, PngBitmapEncoderOptions.Default);
                var clean = output.ToArray();
                MailImageRules.Validate(clean);
                return new(Guid.NewGuid(), clean);
            }
            finally { CryptographicOperations.ZeroMemory(input); }
        }

        private async Task ImageSizeAsync()
        {
            var root = CurrentTree();
            var items = root.Descendants("img").ToArray();
            if (items.Length == 0) { Notice("Füge zuerst ein Bild ein."); return; }
            var selected = IsVisual && _visual.SelectedImage is { } image
                ? Array.FindIndex(items, item => (string?)item.Attribute("src") == "cid:" + SafeMailHtml.ContentId(image)) : 0;
            var chooser = new ComboBox { ItemsSource = items.Select((item, index) => $"Bild {index + 1}").ToArray(), SelectedIndex = Math.Max(0, selected) };
            Configure(chooser, "Bildauswahl", "Das eingebettete Bild auswählen, dessen Größe geändert werden soll.");
            var width = new NumericUpDown { Minimum = 1, Maximum = SafeMailHtml.MaximumImageSide };
            var height = new NumericUpDown { Minimum = 1, Maximum = SafeMailHtml.MaximumImageSide };
            Configure(width, "Bildbreite", "Bildbreite in Pixeln einstellen.");
            Configure(height, "Bildhöhe", "Bildhöhe in Pixeln einstellen.");
            void ReadSize()
            {
                var item = items[Math.Max(0, chooser.SelectedIndex)];
                width.Value = (int?)item.Attribute("width") ?? 200;
                height.Value = (int?)item.Attribute("height") ?? 100;
            }
            chooser.SelectionChanged += (_, _) => ReadSize();
            ReadSize();
            var dialog = _host.ComposeDialog("SaarOSS Mail · Bildgröße", 420, 340);
            var apply = Button("Größe übernehmen", "Die Pixelmaße im HTML-Entwurf übernehmen.", () => Run(() => dialog.Close(true)));
            dialog.Content = DialogContent(chooser, Text("Breite in Pixeln"), width, Text("Höhe in Pixeln"), height, Actions(Cancel(dialog), apply));
            if (await dialog.ShowDialog<bool>(_window))
            {
                var item = items[Math.Max(0, chooser.SelectedIndex)];
                SetImageSize(item, (int)(width.Value ?? 200), (int)(height.Value ?? 100));
                UpdateTree(root);
            }
        }

        private XElement CurrentTree() => XElement.Parse(SafeMailHtml.Validate(IsVisual ? _visual.Document :
            new(_input.Text ?? "", [.. _images])).Document.Html, LoadOptions.PreserveWhitespace);

        internal static void SetImageSize(XElement item, int width, int height)
        {
            item.SetAttributeValue("width", width);
            item.SetAttributeValue("height", height);
            item.SetAttributeValue("style", string.Join(";", SafeMailHtml.Styles((string?)item.Attribute("style"))
                .Where(pair => pair.Key is not ("width" or "height")).Select(pair => pair.Key + ":" + pair.Value)));
        }

        private void UpdateTree(XElement root)
        {
            if (IsVisual)
            {
                _visual.Load(new(root.ToString(SaveOptions.DisableFormatting), _visual.Document.Images), record: true);
                return;
            }
            _input.SelectAll();
            _input.SelectedText = root.ToString(SaveOptions.DisableFormatting);
        }

        private async Task PreviewAsync()
        {
            try
            {
                var (text, rich) = Snapshot();
                var dialog = _host.ComposeDialog("SaarOSS Mail · Sichere Vorschau", 740, 540);
                var safe = rich is null ? null : SafeMailHtml.Validate(rich);
                var root = safe is null ? null : XElement.Parse(safe.Document.Html, LoadOptions.PreserveWhitespace);
                using var preview = new ComposePreview(root, safe?.Document.Images ?? [], text, _host._layout.Appearance.Mode,
                    root is null || _readOnly ? null : UpdateTree);
                var note = Text(safe is { RemovedItems: > 0 } ? $"Die lokale Prüfung hat {safe.RemovedItems} nicht zulässige Elemente oder Angaben entfernt."
                    : "Die Vorschau lädt ausschließlich eingebettete Bilder. Links bleiben Text.", 12, "Muted", wrap: true);
                var close = Cancel(dialog);
                close.Content = "Vorschau schließen";
                var commands = Actions(close);
                if (!_readOnly && safe is { RemovedItems: > 0 } && root is not null)
                    commands.Children.Add(Button("Bereinigte Fassung übernehmen", "Die angezeigte Fassung ohne blockierte Inhalte in den Entwurf übernehmen.", () => Run(() =>
                    {
                        UpdateTree(root);
                        dialog.Close();
                    })));
                dialog.Content = StackGrid("Auto,*,Auto", note, preview.View, commands);
                ((Control)dialog.Content).Margin = new Thickness(15);
                await dialog.ShowDialog(_window);
            }
            catch (Exception error) when (ComposeProblem(error)) { Notice("Die Vorschau konnte nicht sicher erstellt werden."); }
        }

        private async Task SpellAsync()
        {
            try
            {
                var (text, _) = Snapshot();
                var result = await Task.Run(() => LocalGermanSpelling.Check(text));
                var dialog = _host.ComposeDialog("SaarOSS Mail · Deutsche Rechtschreibung", 540, 410);
                var report = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Text = result };
                Configure(report, "Rechtschreibprüfung", "Lokale Befunde und Vorschläge lesen.");
                dialog.Content = StackGrid("*,Auto", report, Actions(Cancel(dialog)));
                ((Control)dialog.Content).Margin = new Thickness(15);
                await dialog.ShowDialog(_window);
            }
            catch (Exception error) when (ComposeProblem(error)) { Notice("Die lokale Rechtschreibprüfung konnte nicht abgeschlossen werden."); }
        }

        private void Notice(string text) => _notice.Text = text;
    }

    private static Task Run(Action action) { action(); return Task.CompletedTask; }
}
