// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private readonly ContentControl _messageHeader = new();
    private MessageColumn _messageSort = MessageColumn.Date;
    private bool _sortDescending = true;
    private static readonly MessageColumn[] DefaultColumns = [MessageColumn.Status, MessageColumn.Sender, MessageColumn.Subject,
        MessageColumn.Date, MessageColumn.Size, MessageColumn.Account];

    private static string ColumnTitle(MessageColumn column) => column switch
    {
        MessageColumn.Status => "Status", MessageColumn.Sender => "Absender", MessageColumn.Subject => "Betreff",
        MessageColumn.Date => "Datum / Uhrzeit", MessageColumn.Size => "Größe", MessageColumn.Account => "Konto",
        MessageColumn.Attachment => "Anhang", MessageColumn.Flag => "Wichtig", MessageColumn.Recipient => "Empfänger",
        _ => "Ordner"
    };

    private static GridLength DefaultColumnWidth(MessageColumn column) => column switch
    {
        MessageColumn.Status => new(49), MessageColumn.Date => new(133), MessageColumn.Size => new(94),
        MessageColumn.Attachment or MessageColumn.Flag => new(65),
        MessageColumn.Subject => new(2.75, GridUnitType.Star), MessageColumn.Sender => new(1.35, GridUnitType.Star),
        _ => new(.85, GridUnitType.Star)
    };

    private IEnumerable<MessageColumnLayout> VisibleColumns() => _layout.TableColumns.Length == 0
        ? DefaultColumns.Select((column, index) => new MessageColumnLayout(column, index + 1, null))
        : _layout.TableColumns.OrderBy(item => item.DisplayIndex);

    private Grid TableRow(Control check, Dictionary<MessageColumn, Control> controls, bool header = false)
    {
        var grid = new Grid { ColumnDefinitions = new("32"), ColumnSpacing = 5, Children = { check } };
        foreach (var column in VisibleColumns())
        {
            if (!controls.TryGetValue(column.Column, out var item)) continue;
            Grid.SetColumn(item, grid.ColumnDefinitions.Count);
            var definition = new ColumnDefinition(column.Width is { } pixels ? new GridLength(pixels) : DefaultColumnWidth(column.Column));
            grid.ColumnDefinitions.Add(definition);
            grid.Children.Add(item);
            if (header)
            {
                item.Margin = new Thickness(0, 0, 9, 0);
                var grip = MessageColumnGrip(ColumnTitle(column.Column),
                    () => definition.Width.IsAbsolute ? definition.Width.Value : definition.ActualWidth - grid.ColumnSpacing, width =>
                {
                    _layout = _layout with { TableColumns = VisibleColumns().Select(entry => entry.Column == column.Column
                        ? entry with { Width = width } : entry).ToArray() };
                    SaveMessageColumns();
                });
                Grid.SetColumn(grip, Grid.GetColumn(item));
                grid.Children.Add(grip);
            }
        }
        // Eine schmale Standardliste behält alle sechs Felder. Eigene Spalteneinstellungen haben Vorrang.
        if (_layout.TableColumns.Length == 0) AdaptDefaultRow(grid, check);
        return grid;
    }

    private void AdaptDefaultRow(Grid grid, Control check)
    {
        var original = grid.ColumnDefinitions;
        var cells = grid.Children.Where(child => child != check).Select(child => (child, column: Grid.GetColumn(child))).ToArray();
        var stacked = false;
        // Kopf und Zeilen wechseln gemeinsam, unabhängig von Scrollleiste und Kontofarbe.
        void OnWidth(object? sender, SizeChangedEventArgs e) => ArrangeRow(e.NewSize.Width);
        grid.AttachedToVisualTree += (_, _) =>
        {
            _listPanel.SizeChanged += OnWidth;
            ArrangeRow(_listPanel.Bounds.Width);
        };
        grid.DetachedFromVisualTree += (_, _) => _listPanel.SizeChanged -= OnWidth;
        void ArrangeRow(double width)
        {
            var narrow = width < 575;
            if (width <= 0 || narrow == stacked) return;
            stacked = narrow;
            grid.ColumnDefinitions = narrow ? new ColumnDefinitions("32,49,*,128") : original;
            grid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto,Auto" : "Auto");
            grid.RowSpacing = narrow ? 2 : 0;
            Grid.SetRowSpan(check, narrow ? 3 : 1);
            foreach (var (cell, column) in cells)
            {
                var place = !narrow ? (0, column, 1) : DefaultColumns[column - 1] switch
                {
                    MessageColumn.Status => (0, 1, 1),
                    MessageColumn.Sender => (0, 2, 1),
                    MessageColumn.Date => (0, 3, 1),
                    MessageColumn.Subject => (1, 1, 3),
                    MessageColumn.Account => (2, 1, 2),
                    _ => (2, 3, 1)
                };
                Grid.SetRow(cell, place.Item1);
                Grid.SetColumn(cell, place.Item2);
                Grid.SetColumnSpan(cell, place.Item3);
            }
        }
    }

    internal static Thumb MessageColumnGrip(string title, Func<double> currentWidth, Action<double> save)
    {
        var grip = new Thumb
        {
            Width = 9,
            HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = new Cursor(StandardCursorType.SizeWestEast),
            Template = new FuncControlTemplate<Thumb>((_, _) =>
            {
                var line = new Border { Width = 1, Margin = new Thickness(0, 5), HorizontalAlignment = HorizontalAlignment.Center };
                BindBrush(line, Border.BackgroundProperty, "Line");
                return new Border { Background = Brushes.Transparent, Child = line };
            })
        };
        Configure(grip, "Breite ändern · " + title, "Die Spaltenbreite mit der Maus ziehen. Alternativ Nachrichtenspalten öffnen.");
        var start = 0d;
        var delta = 0d;
        grip.DragStarted += (_, _) => { start = currentWidth(); delta = 0; };
        // Thumb meldet den Abstand zum Ziehbeginn, auch bei mehreren Mausbewegungen.
        grip.DragDelta += (_, args) => delta = args.Vector.X;
        grip.DragCompleted += (_, _) =>
        {
            if (Math.Abs(delta) >= 1) save(Math.Clamp(start + delta, 44, 1000));
        };
        return grip;
    }

    private void UpdateMessageTable(bool rebuildRows = true)
    {
        _messageHeader.Content = null;
        var labels = Enum.GetValues<MessageColumn>().ToDictionary(column => column, column => (Control)Text(ColumnTitle(column), 11, "Muted"));
        foreach (var column in new[] { MessageColumn.Date, MessageColumn.Sender, MessageColumn.Subject, MessageColumn.Size })
        {
            var title = ColumnTitle(column);
            var button = Button(title + (column == _messageSort ? (_sortDescending ? " ↓" : " ↑") : ""),
                $"Bereits geladene Nachrichten nach {title} sortieren. Erneut klicken, um die Richtung zu ändern.", () => Run(() =>
                {
                    _sortDescending = _messageSort == column ? !_sortDescending : column == MessageColumn.Date;
                    _messageSort = column;
                    SortLoadedMessages();
                    UpdateMessageTable(rebuildRows: false);
                }));
            button.Padding = new Thickness(2);
            button.FontSize = 11;
            button.MinHeight = 24;
            labels[column] = button;
        }
        if (_all.Parent is Grid previous) previous.Children.Remove(_all);
        foreach (var (column, label) in labels)
        {
            if (label is not Avalonia.Controls.Button)
                Configure(label, ColumnTitle(column), "Umschalt+F10 oder Rechtsklick öffnet das Spaltenmenü.");
            label.Focusable = true;
            var context = new ContextMenu();
            if (label is Button sort)
                context.Items.Add(Menu("Nach dieser Spalte sortieren", "Nach dieser Spalte sortieren oder die Richtung umkehren.",
                    () => sort.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent))));
            context.Items.Add(AsyncItem("Nachrichtenspalten …", "Spaltenbreiten, Sichtbarkeit und Reihenfolge ändern.", EditMessageColumnsAsync));
            SetContext(label, context);
        }

        if (_messageHeader.ContextMenu is null)
        {
            _messageHeader.Focusable = true;
            var headerMenu = new ContextMenu();
            headerMenu.Items.Add(AsyncItem("Nachrichtenspalten …", "Spaltenbreiten, Sichtbarkeit und Reihenfolge ändern.", EditMessageColumnsAsync));
            SetContext(_messageHeader, headerMenu);
        }
        _messageHeader.Content = TableRow(_all, labels, header: true);
        if (rebuildRows)
            _messages.ItemTemplate = new FuncDataTemplate<OfflineMailHeader>((item, _) => MakeRow(item), supportsRecycling: false);
    }

    private void SortLoadedMessages()
    {
        var ordered = OrderForDisplay(_rows);
        for (var target = 0; target < ordered.Length; target++)
        {
            if (ReferenceEquals(_rows[target], ordered[target])) continue;
            _rows.Move(_rows.IndexOf(ordered[target]), target);
        }
    }

    private OfflineMailHeader[] OrderForDisplay(IEnumerable<OfflineMailHeader> rows)
    {
        return _messageSort switch
        {
            MessageColumn.Sender => OrderMessageRows(rows, row => row.Summary.Sender, StringComparer.CurrentCultureIgnoreCase),
            MessageColumn.Subject => OrderMessageRows(rows, row => row.Summary.Subject, StringComparer.CurrentCultureIgnoreCase),
            MessageColumn.Size => OrderMessageRows(rows, row => row.Summary.Size, Comparer<long>.Default),
            _ => OrderMessageRows(rows, row => row.Summary.Date, Comparer<DateTimeOffset>.Default)
        };
    }

    private OfflineMailHeader[] OrderMessageRows<T>(IEnumerable<OfflineMailHeader> rows, Func<OfflineMailHeader, T> selector, IComparer<T> comparer) =>
        (_sortDescending ? rows.OrderByDescending(selector, comparer) : rows.OrderBy(selector, comparer)).ToArray();

    private async Task EditMessageColumnsAsync()
    {
        var dialog = ComposeDialog("SaarOSS Mail · Nachrichtenspalten", 680, 615);
        var current = VisibleColumns().ToDictionary(item => item.Column);
        var rows = new StackPanel { Spacing = 5, Children = { Text(
            "Wähle die sichtbaren Spalten. Eine kleinere Position erscheint weiter links. Breite 0 nutzt die automatische Vorgabe.", wrap: true) } };
        var settings = Enum.GetValues<MessageColumn>().Select(column =>
        {
            var on = ContactCheck(ColumnTitle(column), "Diese Nachrichtenspalte anzeigen.", current.ContainsKey(column));
            var order = new NumericUpDown { Minimum = 1, Maximum = 10, Value = current.GetValueOrDefault(column)?.DisplayIndex ?? (int)column + 1 };
            Configure(order, "Position " + ColumnTitle(column), "Position dieser Spalte von links. Gleiche Positionen behalten eine feste Reihenfolge.");
            var width = new NumericUpDown { Minimum = 0, Maximum = 1000, Value = (decimal)(current.GetValueOrDefault(column)?.Width ?? 0) };
            Configure(width, "Breite " + ColumnTitle(column), "Spaltenbreite in Pixeln. Null verwendet die automatische Vorgabe.");
            var grid = new Grid { ColumnDefinitions = new("*,100,110"), ColumnSpacing = 6, Children = { on, order, width } };
            Grid.SetColumn(order, 1);
            Grid.SetColumn(width, 2);
            rows.Children.Add(grid);
            return (Column: column, On: on, Order: order, Width: width);
        }).ToArray();
        var accept = Button("Spalten übernehmen", "Gewählte Spalten und Breiten dauerhaft in diesem Profil speichern.", () => Run(() => dialog.Close(true)));
        var reset = Button("Standardspalten", "Die standardmäßigen Spalten und automatischen Breiten wiederherstellen.", () => Run(() =>
        {
            foreach (var item in settings)
            {
                var index = Array.IndexOf(DefaultColumns, item.Column);
                item.On.IsChecked = index >= 0;
                item.Order.Value = index >= 0 ? index + 1 : (int)item.Column + 1;
                item.Width.Value = 0;
            }
        }));
        dialog.Content = StackGrid("*,Auto", ComposeScroll(rows), ComposeBar(reset, Cancel(dialog), accept));
        ((Control)dialog.Content).Margin = new Thickness(12);
        if (!await dialog.ShowDialog<bool>(this)) return;
        var chosen = settings.Where(item => item.On.IsChecked == true).OrderBy(item => item.Order.Value).Select((item, index) =>
            new MessageColumnLayout(item.Column, index + 1, item.Width.Value is > 0 and { } value ? Math.Clamp((double)value, 44, 1000) : null)).ToArray();
        if (chosen.Length == 0)
        {
            await ComposeMessageAsync(this, "Nachrichtenspalten", "Wähle mindestens eine Nachrichtenspalte aus.");
            return;
        }
        _layout = _layout with { TableColumns = chosen };
        SaveMessageColumns();
    }

    private void SaveMessageColumns()
    {
        UpdateMessageTable();
        try { _profile.SaveLayout(_layout); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _activity.Text = "Die Nachrichtenspalten konnten nicht dauerhaft gespeichert werden."; }
    }
}
