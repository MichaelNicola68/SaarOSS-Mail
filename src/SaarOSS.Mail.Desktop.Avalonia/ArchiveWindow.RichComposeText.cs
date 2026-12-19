// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private sealed record CharacterFormat(
        bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false,
        string? Font = null, string? Size = null, string? Color = null, string? Highlight = null, string? Link = null)
    {
        internal static CharacterFormat Default { get; } = new();

        internal CharacterFormat Inherit(XElement element)
        {
            var css = SafeMailHtml.Styles((string?)element.Attribute("style"));
            var decoration = css.GetValueOrDefault("text-decoration");
            return this with
            {
                Bold = css.GetValueOrDefault("font-weight") switch { "bold" or "700" => true, "normal" or "400" => false, _ => element.Name.LocalName is "strong" or "th" || Bold },
                Italic = css.GetValueOrDefault("font-style") switch { "italic" => true, "normal" => false, _ => element.Name.LocalName == "em" || Italic },
                Underline = decoration is null ? element.Name.LocalName == "u" || Underline : decoration.Contains("underline", StringComparison.Ordinal),
                Strike = decoration is null ? element.Name.LocalName == "s" || Strike : decoration.Contains("line-through", StringComparison.Ordinal),
                Font = css.GetValueOrDefault("font-family") ?? Font,
                Size = css.GetValueOrDefault("font-size") ?? Size,
                Color = css.GetValueOrDefault("color") ?? Color,
                Highlight = css.GetValueOrDefault("background-color") ?? Highlight,
                Link = element.Name.LocalName == "a" ? (string?)element.Attribute("href") : Link
            };
        }

        internal XElement? Wrap(IEnumerable<XNode> text, CharacterFormat inherited)
        {
            var css = new List<string>();
            if (Bold != inherited.Bold) css.Add("font-weight:" + (Bold ? "bold" : "normal"));
            if (Italic != inherited.Italic) css.Add("font-style:" + (Italic ? "italic" : "normal"));
            if (Underline != inherited.Underline || Strike != inherited.Strike)
            {
                var decoration = Underline && Strike ? "underline line-through" : Underline ? "underline" : Strike ? "line-through" : "none";
                css.Add("text-decoration:" + decoration);
            }
            if (Font != inherited.Font) css.Add("font-family:" + (Font ?? "Arial"));
            if (Size != inherited.Size) css.Add("font-size:" + (Size ?? "14px"));
            if (Color != inherited.Color) css.Add("color:" + (Color ?? "#20242A"));
            if (Highlight != inherited.Highlight) css.Add("background-color:" + (Highlight ?? "#FFFFFF"));
            if (Link is { } address && address != inherited.Link)
            {
                var anchor = new XElement("a", new XAttribute("href", address), text);
                if (css.Count > 0) anchor.SetAttributeValue("style", string.Join(';', css));
                return anchor;
            }
            return css.Count == 0 ? null : new XElement("span", new XAttribute("style", string.Join(';', css)), text);
        }
    }

    private sealed record CharacterRun(string Text, CharacterFormat Format);

    private static class ComposeRuns
    {
        internal static CharacterRun[] Read(IEnumerable<XNode> nodes, CharacterFormat inherited)
        {
            return Combine(nodes.SelectMany(node => ReadNode(node, inherited)));

            static IEnumerable<CharacterRun> ReadNode(XNode node, CharacterFormat format)
            {
                if (node is XText text) return [new(text.Value.ReplaceLineEndings("\n"), format)];
                if (node is not XElement element) return [];
                return element.Name.LocalName == "br" ? [new("\n", format)] :
                    element.Nodes().SelectMany(child => ReadNode(child, format.Inherit(element)));
            }
        }

        internal static CharacterRun[] Combine(IEnumerable<CharacterRun> runs)
        {
            var result = new List<CharacterRun>();
            var group = new StringBuilder();
            CharacterFormat? format = null;
            foreach (var run in runs)
            {
                if (run.Text.Length == 0) continue;
                if (format is not null && format != run.Format)
                {
                    result.Add(new(group.ToString(), format));
                    group.Clear();
                }
                format = run.Format;
                group.Append(run.Text);
            }
            if (format is not null) result.Add(new(group.ToString(), format));
            return [.. result];
        }

        internal static IEnumerable<CharacterRun> Slice(IEnumerable<CharacterRun> runs, int start, int end)
        {
            var offset = 0;
            foreach (var run in runs)
            {
                var next = offset + run.Text.Length;
                if (offset >= end) yield break;
                if (next > start) yield return run with { Text = run.Text[Math.Max(0, start - offset)..Math.Min(run.Text.Length, end - offset)] };
                offset = next;
            }
        }

        internal static IEnumerable<XNode> Write(IEnumerable<CharacterRun> runs, CharacterFormat inherited)
        {
            foreach (var run in runs)
            {
                var content = run.Text.Split('\n').SelectMany((line, index) => index == 0
                    ? new XNode[] { new XText(line) } : [new XElement("br"), new XText(line)]).ToArray();
                if (run.Format.Wrap(content, inherited) is { } element) yield return element;
                else foreach (var item in content) yield return item;
            }
        }
    }

    private sealed class ComposeTextPresenter(Func<CharacterRun[]> runs, Func<bool> highContrast) : TextPresenter
    {
        private double _width = double.PositiveInfinity;

        internal void Refresh()
        {
            InvalidateTextLayout();
            InvalidateMeasure();
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (_width != availableSize.Width)
            {
                _width = availableSize.Width;
                InvalidateTextLayout();
            }
            return base.MeasureOverride(availableSize);
        }

        protected override TextLayout CreateTextLayout()
        {
            if (PreeditText is { Length: > 0 } || string.IsNullOrEmpty(Text)) return base.CreateTextLayout();
            var styles = new List<ValueSpan<TextRunProperties>>();
            var offset = 0;
            foreach (var run in runs())
            {
                var format = run.Format;
                var face = new Typeface(format.Font is { } family ? new FontFamily(family) : FontFamily,
                    format.Italic ? FontStyle.Italic : FontStyle.Normal, format.Bold ? FontWeight.Bold : FontWeight.Normal);
                var em = double.TryParse(format.Size?.TrimEnd('p', 'x'), CultureInfo.InvariantCulture, out var size) ? size : FontSize;
                var foreground = Foreground ?? Brushes.Black;
                IBrush? background = null;
                if (!highContrast())
                {
                    if (format.Color is { } rgb && Color.TryParse(rgb, out var color)) foreground = new SolidColorBrush(color);
                    if (format.Highlight is { } highlight && Color.TryParse(highlight, out var shade))
                    {
                        background = new SolidColorBrush(shade);
                        if (format.Color is null) foreground = shade.R + shade.G + shade.B > 430 ? Brushes.Black : Brushes.White;
                    }
                }
                var decoration = format.Underline || format.Link is not null ? TextDecorations.Underline : null;
                if (format.Strike)
                    decoration = decoration is null ? TextDecorations.Strikethrough : new TextDecorationCollection(decoration.Concat(TextDecorations.Strikethrough));
                var properties = new GenericTextRunProperties(face, em, decoration, foreground, background);
                styles.Add(new ValueSpan<TextRunProperties>(offset, run.Text.Length, properties));
                offset += run.Text.Length;
            }
            if (offset != Text.Length) return base.CreateTextLayout();
            return new TextLayout(Text, new Typeface(FontFamily), FontSize, Foreground, textAlignment: TextAlignment,
                textWrapping: TextWrapping, flowDirection: FlowDirection, maxWidth: _width, textStyleOverrides: styles);
        }
    }

    private sealed class VisualComposeTextBox : TextBox
    {
        private ComposeTextPresenter? _presenter;
        internal Func<CharacterRun[]> DisplayRuns { get; set; } = () => [];
        internal Func<bool> HighContrast { get; set; } = () => false;
        protected override Type StyleKeyOverride => typeof(TextBox);

        internal VisualComposeTextBox()
        {
            AcceptsReturn = true;
            NewLine = "\n";
            ClearSelectionOnLostFocus = false;
            TextWrapping = TextWrapping.Wrap;
            IsUndoEnabled = false;
            MaxLength = SafeMailHtml.MaximumMarkup;
            MinHeight = 24;
            Padding = new Thickness(5, 2);
            BorderThickness = new Thickness(0);
            Background = Brushes.Transparent;
            Configure(this, "Nachrichtentext", "Visueller Textabschnitt. Markierten Text mit der Formatierungsleiste bearbeiten.");
            Template = new FuncControlTemplate<VisualComposeTextBox>((owner, scope) =>
            {
                var presenter = new ComposeTextPresenter(owner.DisplayRuns, owner.HighContrast) { Name = "PART_TextPresenter", ClipToBounds = true };
                scope.Register(presenter.Name, presenter);
                presenter.Bind(TextPresenter.TextProperty, owner.GetObservable(TextProperty));
                presenter.Bind(TextPresenter.SelectionStartProperty, owner.GetObservable(SelectionStartProperty));
                presenter.Bind(TextPresenter.SelectionEndProperty, owner.GetObservable(SelectionEndProperty));
                presenter.Bind(TextPresenter.CaretIndexProperty, owner.GetObservable(CaretIndexProperty));
                presenter.Bind(TextElement.ForegroundProperty, owner.GetObservable(ForegroundProperty));
                presenter.Bind(TextElement.FontFamilyProperty, owner.GetObservable(FontFamilyProperty));
                presenter.Bind(TextElement.FontSizeProperty, owner.GetObservable(FontSizeProperty));
                presenter.Bind(TextPresenter.SelectionBrushProperty, owner.GetObservable(SelectionBrushProperty));
                presenter.Bind(TextPresenter.SelectionForegroundBrushProperty, owner.GetObservable(SelectionForegroundBrushProperty));
                presenter.Bind(TextPresenter.CaretBrushProperty, owner.GetObservable(CaretBrushProperty));
                presenter.Bind(TextPresenter.TextWrappingProperty, owner.GetObservable(TextWrappingProperty));
                presenter.Bind(TextPresenter.TextAlignmentProperty, owner.GetObservable(TextAlignmentProperty));
                owner._presenter = presenter;
                var border = new Border { Child = presenter };
                border.Bind(Border.PaddingProperty, owner.GetObservable(PaddingProperty));
                border.Bind(Border.BackgroundProperty, owner.GetObservable(BackgroundProperty));
                return border;
            });
        }

        internal void RefreshRuns() => _presenter?.Refresh();
    }
}
