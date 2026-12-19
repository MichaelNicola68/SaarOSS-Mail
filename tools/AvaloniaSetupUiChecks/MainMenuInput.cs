// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class MainMenuInput
{
    internal static MenuItem[] Path(Window window, string name)
    {
        var menu = window.GetVisualDescendants().OfType<Menu>()
            .Single(item => AutomationProperties.GetName(item) == "Hauptmenü");
        return Find(menu.Items.OfType<MenuItem>(), name) ?? throw new InvalidOperationException("Menübefehl fehlt: " + name);
    }

    private static MenuItem[]? Find(IEnumerable<MenuItem> items, string name)
    {
        foreach (var item in items)
        {
            if (Equals(AutomationProperties.GetName(item), name) || Equals(item.Header, name)) return [item];
            if (Find(item.Items.OfType<MenuItem>(), name) is { } path) return [item, .. path];
        }
        return null;
    }

    internal static Control Command(Window window, string name) =>
        (Control?)window.GetVisualDescendants().OfType<Button>().FirstOrDefault(item =>
            AutomationProperties.GetName(item) == name && item.IsEffectivelyVisible) ?? Path(window, name)[^1];

    internal static void Click(Window window, Control control)
    {
        if (control is MenuItem item && TopLevel.GetTopLevel(item) is null)
        {
            var branch = Path(window, AutomationProperties.GetName(item) ?? item.Header?.ToString() ?? "");
            foreach (var entry in branch)
            {
                if (entry.Items.Count == 0 || !entry.IsSubMenuOpen) ClickVisible(entry);
                Dispatcher.UIThread.RunJobs();
            }
        }
        else ClickVisible(control);
    }

    internal static void ClickVisible(Control control, MouseButton mouse = MouseButton.Left)
    {
        Dispatcher.UIThread.RunJobs();
        var top = TopLevel.GetTopLevel(control) ?? throw new InvalidOperationException("Menü noch nicht sichtbar.");
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), top);
        SetupWindowChecks.Require(point.HasValue && control.IsEffectivelyVisible && control.IsEffectivelyEnabled,
            "Zielelement ist nicht sichtbar oder aktiv: " + AutomationProperties.GetName(control));
        top.MouseMove(point!.Value, RawInputModifiers.None);
        top.MouseDown(point.Value, mouse, mouse == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.None);
        top.MouseUp(point.Value, mouse, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
