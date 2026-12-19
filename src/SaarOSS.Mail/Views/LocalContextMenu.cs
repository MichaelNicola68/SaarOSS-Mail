// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SaarOSS.Mail.Views;

internal static class LocalContextMenu
{
    public static void SelectUnderPointer(ItemsControl control)
    {
        control.PreviewMouseRightButtonDown += (_, args) =>
        {
            if (args.OriginalSource is not DependencyObject source) return;
            switch (ItemsControl.ContainerFromElement(control, source))
            {
                case DataGridRow row: row.IsSelected = true; break;
                case ListBoxItem item: item.IsSelected = true; break;
            }
        };
    }

    public static MenuItem Action(string text, string tip, Action run, bool enabled)
    {
        var item = new MenuItem { Header = text, ToolTip = tip, IsEnabled = enabled };
        ToolTipService.SetShowOnDisabled(item, true);
        item.Click += (_, _) => run();
        return item;
    }

    public static void TextEditing(TextBox field)
    {
        var menu = new ContextMenu();
        field.ContextMenu = menu;
        Add("Rückgängig", "Die letzte Bearbeitung zurücknehmen.", ApplicationCommands.Undo, "Strg+Z");
        Add("Ausschneiden", "Die ausgewählte Eingabe ausschneiden.", ApplicationCommands.Cut, "Strg+X");
        Add("Kopieren", "Die ausgewählte Eingabe kopieren.", ApplicationCommands.Copy, "Strg+C");
        Add("Einfügen", "Text aus der Zwischenablage einfügen.", ApplicationCommands.Paste, "Strg+V");
        Add("Alles markieren", "Den gesamten Feldinhalt auswählen.", ApplicationCommands.SelectAll, "Strg+A");
        void Add(string name, string tip, RoutedUICommand command, string shortcut) =>
            menu.Items.Add(new MenuItem { Header = name, ToolTip = tip, Command = command, CommandTarget = field, InputGestureText = shortcut });
    }
}
