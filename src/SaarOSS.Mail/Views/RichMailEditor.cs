// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed partial class RichMailEditor : UserControl
{
    private readonly RichTextBox _box = new()
    {
        Background = Brushes.White, Foreground = Brushes.Black, BorderThickness = new(0), AcceptsTab = false,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Language = XmlLanguage.GetLanguage("de-DE"), IsUndoEnabled = true, UndoLimit = 60,
        ToolTip = "Formatierter Nachrichtentext. Die weiße Schreibfläche zeigt die tatsächlichen Nachrichtenfarben. Links werden hier nie geöffnet."
    };
    private readonly WrapPanel _tools = new();
    private MailImageElement? _selectedImage;
    private bool _loading;
    public event EventHandler? Changed;
    public event EventHandler<string>? Notice;

    public RichMailEditor()
    {
        AutomationProperties.SetName(_box, "Formatierter Nachrichtentext");
        AppearanceTheme.SetArea(_box, TypographyArea.Editor);
        var linkStyle = new Style(typeof(Hyperlink));
        linkStyle.Setters.Add(new Setter(TextElement.ForegroundProperty, Brushes.DarkBlue));
        _box.Resources[typeof(Hyperlink)] = linkStyle;
        var root = new DockPanel();
        _tools.Margin = new(0, 0, 0, 4);
        DockPanel.SetDock(_tools, Dock.Top);
        root.Children.Add(_tools);
        root.Children.Add(_box);
        Content = root;
        var fonts = new ComboBox { Width = 108, MaxDropDownHeight = 320, Margin = new(2), ToolTip = "Schriftart für die aktuelle Auswahl oder den folgenden Text." };
        AutomationProperties.SetName(fonts, "Schriftart der Nachricht");
        fonts.Items.Add(new ComboBoxItem { Content = "Schriftart", IsEnabled = false });
        foreach (var name in AppearanceTheme.InstalledFonts().Where(name => name.Length <= 60 &&
            name.All(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_'))) fonts.Items.Add(name);
        fonts.SelectedIndex = 0;
        fonts.SelectionChanged += (_, _) => { if (fonts.SelectedItem is string name) Apply(TextElement.FontFamilyProperty, new FontFamily(name)); };
        _tools.Children.Add(fonts);
        var sizes = new ComboBox { Width = 70, Margin = new(2), ToolTip = "Schriftgröße für die aktuelle Auswahl oder den folgenden Text." };
        AutomationProperties.SetName(sizes, "Schriftgröße der Nachricht");
        sizes.Items.Add(new ComboBoxItem { Content = "Größe", IsEnabled = false });
        foreach (var size in new[] { 10, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 60, 72 }) sizes.Items.Add(size);
        sizes.SelectedIndex = 0;
        sizes.SelectionChanged += (_, _) => { if (sizes.SelectedItem is int size) Apply(TextElement.FontSizeProperty, (double)size); };
        _tools.Children.Add(sizes);
        Tool("F", "Fett · Strg+B", () => Run(EditingCommands.ToggleBold));
        Tool("K", "Kursiv · Strg+I", () => Run(EditingCommands.ToggleItalic));
        Tool("U", "Unterstrichen · Strg+U", () => ToggleDecoration(TextDecorationLocation.Underline));
        Tool("S", "Durchgestrichen", () => ToggleDecoration(TextDecorationLocation.Strikethrough));
        Menu("Farbe ▾", "Textfarbe oder Hervorhebung einstellen.",
            ("Textfarbe …", () => ChooseColor(TextElement.ForegroundProperty)),
            ("Hervorhebung …", () => ChooseColor(TextElement.BackgroundProperty)),
            ("Hervorhebung entfernen", () => Apply(TextElement.BackgroundProperty, Brushes.Transparent)));
        Menu("Absatz ▾", "Ausrichtung, Listen, Einzug und Absatzabstände.",
            ("Linksbündig", () => Run(EditingCommands.AlignLeft)), ("Zentriert", () => Run(EditingCommands.AlignCenter)),
            ("Rechtsbündig", () => Run(EditingCommands.AlignRight)), ("Blocksatz", () => Run(EditingCommands.AlignJustify)),
            ("Aufzählung", () => Run(EditingCommands.ToggleBullets)), ("Nummerierung", () => Run(EditingCommands.ToggleNumbering)),
            ("Einzug vergrößern", () => ChangeMargin(true, 16)), ("Einzug verkleinern", () => ChangeMargin(true, -16)),
            ("Absatzabstand vergrößern", () => ChangeMargin(false, 4)), ("Absatzabstand verkleinern", () => ChangeMargin(false, -4)));
        Menu("Einfügen ▾", "Trennlinie, Link, Tabelle oder Bild einfügen.",
            ("Horizontale Trennlinie", () => InsertBlock(new BlockUIContainer(new Separator()) { Margin = new(0, 4, 0, 4) })),
            ("Link einfügen oder bearbeiten …", EditLink), ("Link entfernen", RemoveLink),
            ("Bilddatei einfügen …", AddImage), ("Bild bearbeiten …", EditImage), ("Bild entfernen", RemoveImage),
            ("Tabelle einfügen …", AddTable), ("Tabelle gestalten …", EditTable), ("Zeile hinzufügen", () => ChangeTable(true, true)),
            ("Zeile entfernen", () => ChangeTable(true, false)), ("Spalte hinzufügen", () => ChangeTable(false, true)),
            ("Spalte entfernen", () => ChangeTable(false, false)), ("Tabelle entfernen", RemoveTable));
        Menu("Bearbeiten ▾", "Rückgängig, Wiederholen, Zwischenablage und Formatierung.",
            ("Rückgängig · Strg+Z", () => Run(ApplicationCommands.Undo)), ("Wiederholen · Strg+Y", () => Run(ApplicationCommands.Redo)),
            ("Alles auswählen · Strg+A", () => Run(ApplicationCommands.SelectAll)), ("Ausschneiden · Strg+X", () => Run(ApplicationCommands.Cut)),
            ("Kopieren · Strg+C", () => Run(ApplicationCommands.Copy)), ("Einfügen · Strg+V", () => Run(ApplicationCommands.Paste)),
            ("Formatierung entfernen", () => { _box.Selection.ClearAllProperties(); MarkChanged(); }));
        _box.TextChanged += (_, _) => MarkChanged();
        _box.PreviewTextInput += (_, args) =>
        {
            if (_box.Document.ContentStart.GetOffsetToPosition(_box.Document.ContentEnd) > SafeMailHtml.MaximumMarkup)
            { args.Handled = true; Explain("Die Nachricht hat ihre lokale Textgrenze erreicht."); }
        };
        DataObject.AddPastingHandler(_box, Paste);
        _box.AllowDrop = true;
        _box.PreviewDragOver += (_, args) =>
        {
            args.Effects = !_box.IsReadOnly && args.Data.GetDataPresent(DataFormats.FileDrop, false) ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        };
        _box.PreviewDrop += (_, args) =>
        {
            args.Handled = true;
            if (_box.IsReadOnly || args.Data.GetData(DataFormats.FileDrop, false) is not string[] paths) return;
            if (_box.GetPositionFromPoint(args.GetPosition(_box), snapToText: true) is {} caret) _box.CaretPosition = caret;
            Handle(() =>
            {
                if (paths.Length != 1) throw new InvalidDataException("Lege jeweils ein lokales PNG- oder JPG-Bild ab.");
                InsertImage(EditorImageAdapter.Read(paths[0]));
            });
        };
        Load(new(SafeMailHtml.PlainMarkup(""), []));
    }

    public bool IsReadOnly
    {
        get => _box.IsReadOnly;
        set { _box.IsReadOnly = value; _tools.IsEnabled = !value; }
    }
    public bool SpellCheckEnabled { set => _box.SpellCheck.IsEnabled = value; }
    public RichMailContent Snapshot() => WpfMailDocument.Snapshot(_box.Document);
    public void Load(RichMailDocument document)
    {
        _loading = true;
        try
        {
            _box.Document = WpfMailDocument.Read(document);
            _selectedImage = null;
            foreach (var image in Images(_box.Document.Blocks)) BindImage(image);
        }
        finally { _loading = false; }
    }
    public void FocusBody() => _box.Focus();

    private void Tool(string label, string tip, Action run)
    {
        var button = ComposeUi.Button(label, tip, () => Handle(run));
        AutomationProperties.SetName(button, tip);
        button.Padding = new(5, 2, 5, 2);
        button.MinHeight = 26;
        button.Margin = new(2);
        _tools.Children.Add(button);
    }

    private void Menu(string label, string tip, params (string Title, Action Action)[] options)
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        var button = ComposeUi.Button(label, tip);
        button.Padding = new(5, 2, 5, 2);
        button.MinHeight = 26;
        button.Margin = new(2);
        button.ContextMenu = menu;
        foreach (var (title, action) in options)
        {
            var item = new MenuItem { Header = title, ToolTip = title };
            item.Click += (_, _) => Handle(action);
            menu.Items.Add(item);
        }
        button.Click += (_, _) => { menu.PlacementTarget = button; menu.IsOpen = true; };
        _tools.Children.Add(button);
    }

    private void Run(RoutedCommand command)
    {
        _box.Focus();
        if (command.CanExecute(null, _box)) command.Execute(null, _box);
    }
    private void Apply(DependencyProperty property, object value)
    {
        if (_box.IsReadOnly) return;
        _box.Selection.ApplyPropertyValue(property, value);
        _box.Focus();
        MarkChanged();
    }
    private void ToggleDecoration(TextDecorationLocation location)
    {
        var current = _box.Selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
        var result = new TextDecorationCollection(current ?? []);
        var existing = result.FirstOrDefault(item => item.Location == location);
        if (existing is not null) result.Remove(existing);
        else result.Add(location == TextDecorationLocation.Underline ? TextDecorations.Underline[0] : TextDecorations.Strikethrough[0]);
        Apply(Inline.TextDecorationsProperty, result);
    }
    private void ChooseColor(DependencyProperty target)
    {
        var color = new TextBox { Text = target == TextElement.ForegroundProperty ? "#1769AA" : "#FFF0C9", MaxLength = 7 };
        if (Ask("Nachrichtenfarbe", [("RGB-Farbe (#RRGGBB)", color)], () =>
            RgbColor.TryParse(color.Text.Trim(), out _) ? null : "Gib einen Farbwert wie #1769AA ein."))
            Apply(target, WpfMailDocument.Brush(color.Text.Trim()));
    }
    private void ChangeMargin(bool left, int step)
    {
        var margin = _box.Selection.Start.Paragraph?.Margin ?? new Thickness();
        if (left) margin.Left = Math.Clamp(margin.Left + step, 0, 144);
        else margin.Bottom = Math.Clamp(margin.Bottom + step, 0, 64);
        Apply(Block.MarginProperty, margin);
    }

    private void Paste(object sender, DataObjectPastingEventArgs args)
    {
        args.CancelCommand();
        if (_box.IsReadOnly) return;
        Handle(() =>
        {
            if (args.SourceDataObject.GetDataPresent(DataFormats.Html, false) &&
                args.SourceDataObject.GetData(DataFormats.Html, false) is string clipboard)
            {
                if (clipboard.Length > SafeMailHtml.MaximumMarkup)
                    throw new InvalidDataException("Der formatierte Abschnitt der Zwischenablage ist zu groß.");
                var start = clipboard.IndexOf("<!--StartFragment-->", StringComparison.OrdinalIgnoreCase);
                var end = clipboard.IndexOf("<!--EndFragment-->", StringComparison.OrdinalIgnoreCase);
                var firstTag = clipboard.IndexOf('<');
                var html = start >= 0 && end > start ? clipboard[(start + "<!--StartFragment-->".Length)..end] :
                    firstTag >= 0 ? clipboard[firstTag..] : "";
                var parsed = SafeMailHtml.Import(html);
                InsertContent(parsed.Document);
                if (parsed.RemovedItems > 0) Explain("Unsichere oder nicht unterstützte Bestandteile der Zwischenablage wurden entfernt.");
                return;
            }
            if (args.SourceDataObject.GetDataPresent(DataFormats.Bitmap, false) &&
                args.SourceDataObject.GetData(DataFormats.Bitmap, false) is BitmapSource bitmap)
            { InsertImage(EditorImageAdapter.Clean(bitmap)); return; }
            if (args.SourceDataObject.GetData(DataFormats.UnicodeText, false) is string plain)
            {
                if (plain.Length > SafeMailHtml.MaximumMarkup ||
                    _box.Document.ContentStart.GetOffsetToPosition(_box.Document.ContentEnd) + plain.Length > SafeMailHtml.MaximumMarkup)
                    throw new InvalidDataException("Der eingefügte Text überschreitet die lokale Größenbegrenzung.");
                _box.Selection.Text = plain;
            }
        });
    }

    private void InsertContent(RichMailDocument document)
    {
        var staged = WpfMailDocument.Read(document);
        if (staged.ContentStart.GetOffsetToPosition(staged.ContentEnd) + _box.Document.ContentStart.GetOffsetToPosition(_box.Document.ContentEnd) > SafeMailHtml.MaximumMarkup)
            throw new InvalidDataException("Der eingefügte Text überschreitet die lokale Größenbegrenzung.");
        using (_box.DeclareChangeBlock())
        {
            if (!_box.Selection.IsEmpty) _box.Selection.Text = "";
            if (staged.Blocks.Count == 1 && staged.Blocks.FirstBlock is Paragraph one && _box.CaretPosition.Paragraph is not null)
            {
                var caret = _box.CaretPosition;
                foreach (var inline in one.Inlines.ToArray())
                {
                    one.Inlines.Remove(inline);
                    var holder = new Span(caret, caret);
                    holder.Inlines.Add(inline);
                    caret = holder.ElementEnd.GetInsertionPosition(LogicalDirection.Forward) ?? holder.ElementEnd;
                }
                _box.CaretPosition = caret;
            }
            else
                foreach (var block in staged.Blocks.ToArray())
                {
                    staged.Blocks.Remove(block);
                    InsertBlock(block);
                }
        }
        MarkChanged();
    }

    private void InsertBlock(Block block)
    {
        var parent = ParentOf<Block>(_box.CaretPosition.Parent);
        while (parent?.Parent is FrameworkContentElement and not FlowDocument)
            parent = ParentOf<Block>(parent.Parent);
        if (parent is null || !_box.Document.Blocks.Contains(parent)) _box.Document.Blocks.Add(block);
        else _box.Document.Blocks.InsertAfter(parent, block);
        _box.CaretPosition = block.ContentEnd.GetInsertionPosition(LogicalDirection.Backward) ?? block.ContentEnd;
        MarkChanged();
    }

    private static T? ParentOf<T>(object? value) where T : FrameworkContentElement
    {
        while (value is FrameworkContentElement child)
        {
            if (child is T match) return match;
            value = child.Parent;
        }
        return null;
    }
    private void MarkChanged() { if (!_loading) Changed?.Invoke(this, EventArgs.Empty); }
    private void Explain(string text) => Notice?.Invoke(this, text);
    private void Handle(Action operation)
    {
        if (_box.IsReadOnly) return;
        try { operation(); }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or FormatException or NotSupportedException or InvalidOperationException)
        { Explain(error is InvalidDataException ? error.Message : "Die Editoraktion konnte nicht sicher abgeschlossen werden."); }
    }

    private bool Ask(string title, (string Label, Control Control)[] fields, Func<string?> validate)
    {
        if (Window.GetWindow(this) is not {} owner) return false;
        var dialog = ComposeUi.Dialog(owner, title, 490, Math.Min(560, 170 + fields.Length * 45));
        var panel = new DockPanel { Margin = new(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var warning = ComposeUi.Text("", 12, true, AppearanceTheme.Brush("Danger"));
        var cancel = ComposeUi.Button("Abbrechen", "Verwirft Änderungen im Dialog.");
        cancel.IsCancel = true;
        var save = ComposeUi.Button("Übernehmen", "Verwendet die Angaben im Nachrichtentext.", () =>
        {
            var reason = validate();
            if (reason is null) dialog.DialogResult = true;
            else warning.Text = reason;
        }, primary: true);
        save.IsDefault = true;
        actions.Children.Add(cancel); actions.Children.Add(save);
        DockPanel.SetDock(actions, Dock.Bottom); panel.Children.Add(actions);
        var body = new StackPanel();
        foreach (var (label, field) in fields) body.Children.Add(ComposeUi.Field(label, field));
        body.Children.Add(warning);
        panel.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = panel;
        dialog.Loaded += (_, _) => fields.FirstOrDefault().Control?.Focus();
        return dialog.ShowDialog() == true;
    }
}
