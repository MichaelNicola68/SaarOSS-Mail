// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed partial class RichMailEditor
{
    private void EditLink()
    {
        var link = ParentOf<Hyperlink>(_box.Selection.Start.Parent);
        var display = new TextBox { Text = link is null ? _box.Selection.Text.Trim() : new TextRange(link.ContentStart, link.ContentEnd).Text, MaxLength = 400 };
        var target = new TextBox { Text = link?.Tag as string ?? "", MaxLength = 2048 };
        var selected = _box.Selection.Start;
        if (!Ask("Internetadresse bearbeiten", [("Anzeigetext", display), ("Zieladresse", target)], () =>
            SafeMailHtml.TryLink(target.Text.Trim(), out _) ? null : "Erlaubt sind vollständige HTTP- und HTTPS-Adressen ohne Zugangsdaten.")) return;
        var address = target.Text.Trim();
        using (_box.DeclareChangeBlock())
        {
            if (link is null)
            {
                if (!_box.Selection.IsEmpty) _box.Selection.Text = "";
                selected = _box.CaretPosition.GetInsertionPosition(LogicalDirection.Forward) ?? selected;
                link = new Hyperlink(selected, selected) { Focusable = false };
            }
            link.Tag = address;
            link.ToolTip = address;
            link.Inlines.Clear();
            link.Inlines.Add(new Run(display.Text.Length == 0 ? address : display.Text));
        }
        MarkChanged();
    }

    private void RemoveLink()
    {
        var link = ParentOf<Hyperlink>(_box.Selection.Start.Parent);
        var inlines = link?.Parent switch { Paragraph paragraph => paragraph.Inlines, Span parent => parent.Inlines, _ => null };
        if (link is null || inlines is null) { Explain("Setze den Cursor in den Link, den du entfernen möchtest."); return; }
        using (_box.DeclareChangeBlock())
        {
            foreach (var inline in link.Inlines.ToArray())
            {
                link.Inlines.Remove(inline);
                inlines.InsertBefore(link, inline);
            }
            inlines.Remove(link);
        }
        MarkChanged();
    }

    private void AddImage()
    {
        if (ChooseImage() is {} picture) InsertImage(picture);
    }

    private EmbeddedMailImage? ChooseImage()
    {
        var picker = new OpenFileDialog { Filter = "Bilder (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg", CheckFileExists = true,
            Title = "Lokales Bild auswählen", DereferenceLinks = false };
        return picker.ShowDialog(Window.GetWindow(this)) == true ? EditorImageAdapter.Read(picker.FileName) : null;
    }

    private void InsertImage(EmbeddedMailImage image)
    {
        CheckImageBudget(image);
        var picture = new MailImageElement(image, "", 0, 0);
        BindImage(picture);
        if (_box.CaretPosition.Paragraph is null) InsertBlock(new Paragraph());
        var caret = _box.CaretPosition.GetInsertionPosition(LogicalDirection.Forward) ?? _box.CaretPosition;
        _ = new InlineUIContainer(picture, caret) { BaselineAlignment = BaselineAlignment.Center };
        _selectedImage = picture;
        MarkChanged();
    }

    private void CheckImageBudget(EmbeddedMailImage image, Guid? replaced = null)
    {
        var current = Images(_box.Document.Blocks).Select(item => item.Asset).DistinctBy(item => item.Id).ToArray();
        var retained = current.Where(item => item.Id != replaced).ToArray();
        if (retained.Length >= SafeMailHtml.MaximumImages || retained.Sum(item => (long)item.Png.Length) + image.Png.Length > SafeMailHtml.MaximumImageTotal)
            throw new InvalidDataException("Die Anzahl oder Gesamtgröße eingebetteter Bilder ist zu hoch.");
    }

    private void BindImage(MailImageElement picture)
    {
        picture.PreviewMouseLeftButtonDown += (_, _) => _selectedImage = picture;
        picture.CanResize = () => !_box.IsReadOnly;
        picture.Resized += (_, _) => MarkChanged();
        picture.ContextMenu = new ContextMenu();
        foreach (var (title, action) in new (string, Action)[] { ("Bild bearbeiten …", EditImage), ("Bild ersetzen …", ReplaceImage),
            ("Ursprüngliche Bildgröße", RestoreImageSize), ("Bild entfernen", RemoveImage) })
        {
            var item = new MenuItem { Header = title, ToolTip = title };
            item.Click += (_, _) => { _selectedImage = picture; Handle(action); };
            picture.ContextMenu.Items.Add(item);
        }
    }

    private MailImageElement? ActivePicture()
    {
        var pictures = Images(_box.Document.Blocks).ToArray();
        var found = pictures.FirstOrDefault(image => ReferenceEquals(image, _selectedImage)) ?? (pictures.Length == 1 ? pictures[0] : null);
        if (found is null) Explain("Klicke zuerst auf das Bild, das du bearbeiten möchtest.");
        return found;
    }

    private void EditImage()
    {
        if (ActivePicture() is not {} picture) return;
        var alt = new TextBox { Text = picture.Alternative, MaxLength = 200 };
        var width = new TextBox { Text = ((int)picture.Width).ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        var height = new TextBox { Text = ((int)picture.Height).ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        var ratio = new CheckBox { Content = "Seitenverhältnis erhalten", IsChecked = picture.KeepRatio };
        var alignment = new ComboBox { ItemsSource = new[] { "Linksbündig", "Zentriert", "Rechtsbündig" }, SelectedIndex = 0 };
        var paragraph = ParentOf<Paragraph>(ImageContainer(picture));
        if (paragraph?.TextAlignment == TextAlignment.Center) alignment.SelectedIndex = 1;
        if (paragraph?.TextAlignment == TextAlignment.Right) alignment.SelectedIndex = 2;
        height.IsEnabled = ratio.IsChecked != true;
        ratio.Checked += (_, _) => height.IsEnabled = false;
        ratio.Unchecked += (_, _) => height.IsEnabled = true;
        if (!Ask("Eingebettetes Bild bearbeiten", [("Alternativtext", alt), ("Breite in Pixeln", width), ("Höhe in Pixeln", height),
            ("Skalierung", ratio), ("Absatz ausrichten", alignment)], () =>
            Value(width, 16, SafeMailHtml.MaximumImageSide) && (ratio.IsChecked == true || Value(height, 16, SafeMailHtml.MaximumImageSide))
                ? null : "Die Bildmaße müssen zwischen 16 und 1.600 Pixeln liegen.")) return;
        picture.KeepRatio = ratio.IsChecked == true;
        picture.SetAlternative(alt.Text);
        picture.SetDimensions(int.Parse(width.Text, CultureInfo.InvariantCulture), int.Parse(height.Text, CultureInfo.InvariantCulture));
        if (paragraph is not null) paragraph.TextAlignment = alignment.SelectedIndex switch
        { 1 => TextAlignment.Center, 2 => TextAlignment.Right, _ => TextAlignment.Left };
        MarkChanged();
    }

    private void ReplaceImage()
    {
        if (ActivePicture() is not {} picture || ChooseImage() is not {} replacement) return;
        CheckImageBudget(replacement, picture.Asset.Id);
        var previousWidth = picture.Width;
        var previousHeight = picture.Height;
        picture.Replace(replacement);
        picture.SetDimensions(previousWidth, previousHeight);
        MarkChanged();
    }

    private void RestoreImageSize()
    {
        if (ActivePicture() is not {} picture) return;
        picture.SetSize(picture.OriginalWidth, picture.OriginalHeight);
        MarkChanged();
    }

    private InlineUIContainer? ImageContainer(MailImageElement picture) => AllInlines(_box.Document.Blocks)
        .OfType<InlineUIContainer>().FirstOrDefault(container => ReferenceEquals(container.Child, picture));

    private void RemoveImage()
    {
        if (ActivePicture() is not {} picture || ImageContainer(picture) is not {} container) return;
        var inlines = container.Parent switch { Paragraph paragraph => paragraph.Inlines, Span span => span.Inlines, _ => null };
        inlines?.Remove(container);
        _selectedImage = null;
        MarkChanged();
    }

    private static IEnumerable<MailImageElement> Images(IEnumerable<Block> blocks) => AllInlines(blocks)
        .OfType<InlineUIContainer>().Select(container => container.Child).OfType<MailImageElement>();

    private static IEnumerable<Inline> AllInlines(IEnumerable<Block> blocks)
    {
        foreach (var block in blocks)
        {
            var nested = block switch
            {
                Paragraph paragraph => Inlines(paragraph.Inlines),
                Section section => AllInlines(section.Blocks),
                System.Windows.Documents.List list => list.ListItems.SelectMany(item => AllInlines(item.Blocks)),
                Table table => table.RowGroups.SelectMany(group => group.Rows.SelectMany(row => row.Cells.SelectMany(cell => AllInlines(cell.Blocks)))),
                _ => []
            };
            foreach (var inline in nested) yield return inline;
        }
        static IEnumerable<Inline> Inlines(IEnumerable<Inline> source)
        {
            foreach (var inline in source)
            {
                yield return inline;
                if (inline is Span span)
                    foreach (var child in Inlines(span.Inlines)) yield return child;
            }
        }
    }

    private void AddTable()
    {
        var rows = new TextBox { Text = "2", MaxLength = 2 };
        var columns = new TextBox { Text = "2", MaxLength = 2 };
        if (!Ask("Tabelle einfügen", [("Zeilen", rows), ("Spalten", columns)], () =>
            Value(rows, 1, 30) && Value(columns, 1, 12) ? null : "Erlaubt sind 1 bis 30 Zeilen und 1 bis 12 Spalten.")) return;
        var count = int.Parse(columns.Text, CultureInfo.InvariantCulture);
        var table = new Table { CellSpacing = 0 };
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        for (var index = 0; index < int.Parse(rows.Text, CultureInfo.InvariantCulture); index++)
        {
            var row = new TableRow();
            for (var column = 0; column < count; column++) row.Cells.Add(NewCell());
            group.Rows.Add(row);
        }
        SetTableWidth(table, count, 420);
        InsertBlock(table);
        _box.CaretPosition = group.Rows[0].Cells[0].Blocks.FirstBlock!.ContentStart;
    }

    private void EditTable()
    {
        if (TableAtCaret() is not (Table table, TableCell cell)) return;
        var width = new TextBox { Text = (table.Columns.Count == 0 ? 420 : (int)table.Columns.Sum(column => column.Width.Value)).ToString(CultureInfo.InvariantCulture), MaxLength = 4 };
        var border = new TextBox { Text = ((int)cell.BorderThickness.Left).ToString(CultureInfo.InvariantCulture), MaxLength = 1 };
        var color = new TextBox { Text = "#808080", MaxLength = 7 };
        var background = new TextBox { Text = "", MaxLength = 7, ToolTip = "Leer entfernt die Zellfüllung." };
        var alignment = new ComboBox { ItemsSource = new[] { "Linksbündig", "Zentriert", "Rechtsbündig" }, SelectedIndex = 0 };
        var style = new ComboBox { ItemsSource = new[] { "Durchgezogen", "Gestrichelt", "Gepunktet" }, SelectedIndex = 0 };
        if (!Ask("Tabelle gestalten", [("Tabellenbreite", width), ("Rahmenbreite", border), ("Rahmenfarbe", color),
            ("Rahmenstil", style), ("Zellhintergrund", background), ("Zelle ausrichten", alignment)], () =>
            Value(width, 100, SafeMailHtml.MaximumImageSide) && Value(border, 0, 8) &&
            RgbColor.TryParse(color.Text, out _) && (background.Text.Length == 0 || RgbColor.TryParse(background.Text, out _))
                ? null : "Prüfe Breite und RGB-Farben im Format #RRGGBB.")) return;
        var tableRows = table.RowGroups.SelectMany(group => group.Rows).ToArray();
        SetTableWidth(table, Math.Max(1, tableRows.Max(row => row.Cells.Sum(item => item.ColumnSpan))), int.Parse(width.Text, CultureInfo.InvariantCulture));
        foreach (var item in tableRows.SelectMany(row => row.Cells))
        {
            item.BorderThickness = new(int.Parse(border.Text, CultureInfo.InvariantCulture));
            item.BorderBrush = WpfMailDocument.Brush(color.Text);
            item.Tag = style.SelectedIndex switch { 1 => "dashed", 2 => "dotted", _ => "solid" };
        }
        cell.Background = background.Text.Length == 0 ? Brushes.Transparent : WpfMailDocument.Brush(background.Text);
        var direction = alignment.SelectedIndex switch { 1 => TextAlignment.Center, 2 => TextAlignment.Right, _ => TextAlignment.Left };
        foreach (var block in cell.Blocks) block.TextAlignment = direction;
        MarkChanged();
    }

    private void ChangeTable(bool rowChange, bool add)
    {
        if (TableAtCaret() is not (Table table, TableCell cell) || cell.Parent is not TableRow row || row.Parent is not TableRowGroup group) return;
        var rows = table.RowGroups.SelectMany(candidate => candidate.Rows).ToArray();
        if (rows.Any(item => item.Cells.Count != row.Cells.Count || item.Cells.Any(candidate => candidate.ColumnSpan != 1 || candidate.RowSpan != 1)))
        { Explain("Importierte Tabellen mit verbundenen Zellen können hier formatiert, aber nicht strukturell geändert werden."); return; }
        var columns = row.Cells.Count;
        var oldWidth = table.Columns.Count == 0 ? 420 : table.Columns.Sum(column => column.Width.Value);
        using (_box.DeclareChangeBlock())
        {
            if (rowChange && add && rows.Length < 30)
            {
                var newRow = new TableRow();
                for (var index = 0; index < columns; index++) newRow.Cells.Add(NewCell());
                group.Rows.Insert(group.Rows.IndexOf(row) + 1, newRow);
                _box.CaretPosition = newRow.Cells[0].Blocks.FirstBlock!.ContentStart;
            }
            else if (rowChange && !add && rows.Length > 1)
            {
                _box.CaretPosition = rows.First(item => item != row).Cells[0].Blocks.FirstBlock!.ContentStart;
                group.Rows.Remove(row);
            }
            else if (!rowChange && ((add && columns < 12) || (!add && columns > 1)))
            {
                var index = row.Cells.IndexOf(cell);
                if (!add) _box.CaretPosition = row.Cells[index == 0 ? 1 : 0].Blocks.FirstBlock!.ContentStart;
                foreach (var current in rows)
                {
                    if (add) current.Cells.Insert(index + 1, NewCell());
                    else current.Cells.RemoveAt(index);
                }
                SetTableWidth(table, columns + (add ? 1 : -1), oldWidth);
            }
            else { Explain("Die Tabelle muss mindestens eine Zeile und eine Spalte behalten. Maximal sind 30 Zeilen und 12 Spalten möglich."); return; }
        }
        MarkChanged();
    }

    private void RemoveTable()
    {
        if (TableAtCaret() is not (Table table, _)) return;
        var blocks = table.Parent switch
        {
            FlowDocument document => document.Blocks, Section section => section.Blocks, TableCell cell => cell.Blocks,
            ListItem list => list.Blocks, _ => null
        };
        blocks?.Remove(table);
        if (_box.Document.Blocks.Count == 0) _box.Document.Blocks.Add(new Paragraph());
        MarkChanged();
    }

    private (Table, TableCell)? TableAtCaret()
    {
        if (ParentOf<TableCell>(_box.CaretPosition.Parent) is {} cell && ParentOf<Table>(cell) is {} table) return (table, cell);
        Explain("Setze den Cursor in die Tabelle oder in die gewünschte Zelle.");
        return null;
    }
    private static TableCell NewCell() => new(new Paragraph()) { BorderBrush = Brushes.Gray, BorderThickness = new(1), Padding = new(4) };
    private static void SetTableWidth(Table table, int columns, double width)
    {
        table.Columns.Clear();
        for (var index = 0; index < columns; index++) table.Columns.Add(new TableColumn { Width = new GridLength(width / columns) });
    }
    private static bool Value(TextBox text, int min, int max) => int.TryParse(text.Text, NumberStyles.None,
        CultureInfo.InvariantCulture, out var value) && value >= min && value <= max;
}
