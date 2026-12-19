// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static readonly DataFormat<string> FolderDrag = DataFormat.CreateStringApplicationFormat("saaross-folder-order");
    private readonly Dictionary<string, FolderNavigationSettings> _folderSettings = new(StringComparer.Ordinal);
    private (OfflineFolderScope Source, string Token)? _folderDrag;

    private FolderNavigationSettings FolderSettings(string accountId)
    {
        if (_folderSettings.TryGetValue(accountId, out var settings)) return settings;
        try { settings = _mailStore.LoadFolderNavigation(accountId); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            settings = new();
            _activity.Text = "Die gespeicherte Ordneransicht konnte nicht gelesen werden. Die Standardreihenfolge wird angezeigt.";
        }
        return _folderSettings[accountId] = settings;
    }

    private NavigationFolder[] OrderedFolders(string accountId) =>
        FolderNavigation.Order(_liveFolders.GetValueOrDefault(accountId) ?? [], FolderSettings(accountId));

    private static string LiveFolderTitle(NavigationFolder item)
    {
        var title = item.Role switch
        {
            NavigationFolderRole.Inbox => "Posteingang",
            NavigationFolderRole.Drafts => "Entwürfe",
            NavigationFolderRole.Outbox => "Postausgang",
            NavigationFolderRole.Sent => "Gesendet",
            NavigationFolderRole.Important => "Wichtig",
            NavigationFolderRole.Archive => "Archiv",
            NavigationFolderRole.Spam => "Spam",
            NavigationFolderRole.Trash => "Papierkorb",
            _ => item.Folder.Path
        };
        return item.Role.HasValue && !item.Primary ? $"{title} · {item.Folder.Path}" : title;
    }

    private static Control FolderCaption(string name, bool active, NavigationFolderRole? role, int? unread = null, SmartFolderKind? smart = null)
    {
        // Eigene Vektoren bleiben auch bei Windows-Skalierung und hohem Kontrast klar.
        var shape = smart switch
        {
            SmartFolderKind.Unread => "M2,5 H20 V18 H2 Z M2,5 L11,12 L20,5",
            SmartFolderKind.Flagged => "M4,20 V3 H19 L15,8 L19,13 H4",
            SmartFolderKind.All => "M5,3 H19 V16 H5 Z M2,7 V19 H16 M8,7 H16 M8,11 H14",
            _ => role switch
            {
                NavigationFolderRole.Inbox => "M2,12 L5,4 H17 L20,12 V18 H2 Z M2,12 H7 L9,15 H13 L15,12 H20",
                NavigationFolderRole.Drafts => "M3,5 H11 M3,5 V19 H17 V11 M8,14 L9,10 L17,2 L20,5 L12,13 Z M15,4 L18,7",
                NavigationFolderRole.Outbox => "M3,13 V19 H19 V13 M11,14 V2 M6,7 L11,2 L16,7",
                NavigationFolderRole.Sent => "M2,9 L20,2 L14,20 L10,12 Z M10,12 L20,2",
                NavigationFolderRole.Important => "M11,2 L14,8 L21,9 L16,14 L17,20 L11,17 L5,20 L6,14 L1,9 L8,8 Z",
                NavigationFolderRole.Archive => "M2,3 H20 V8 H2 Z M4,8 V19 H18 V8 M9,12 H13",
                NavigationFolderRole.Spam => "M11,2 L21,19 H1 Z M11,8 V12 M11,15 V16",
                NavigationFolderRole.Trash => "M3,6 H19 M8,6 V3 H14 V6 M5,6 L6,20 H16 L17,6 M9,10 V16 M13,10 V16",
                _ => "M2,4 H9 L11,7 H20 V18 H2 Z M2,9 H20"
            }
        };
        var icon = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(shape), Width = 17, Height = 17,
            Stretch = Stretch.Uniform, StrokeThickness = 1.65, StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        var tone = active ? "OnSelected" : role is NavigationFolderRole.Spam or NavigationFolderRole.Important ||
            smart == SmartFolderKind.Flagged ? "Attention" : role is null && smart is null ? "Muted" : "AccentInk";
        BindBrush(icon, Avalonia.Controls.Shapes.Shape.StrokeProperty, tone);
        var label = Text(name, tone: active ? "OnSelected" : "Ink", weight: active || unread > 0 ? FontWeight.SemiBold : FontWeight.Normal);
        Grid.SetColumn(label, 1);
        var row = new Grid { ColumnDefinitions = new("26,*,Auto"), Children = { icon, label } };
        if (unread is > 0)
        {
            var count = new Border { CornerRadius = new CornerRadius(10), Margin = new Thickness(4,0,0,0),
                Padding = new Thickness(6,1), VerticalAlignment = VerticalAlignment.Center,
                Child = Text($"{unread:N0}", 12, "OnAccent", weight: FontWeight.SemiBold) };
            BindBrush(count, Border.BackgroundProperty, "Accent");
            Grid.SetColumn(count, 2);
            row.Children.Add(count);
        }
        return row;
    }

    private static Control WithAccountColor(Expander section, AccountConfig account)
    {
        if (!RgbColor.TryParse(account.Color, out var color)) return section;
        return new Border
        {
            Child = section, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(4, 0, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue))
        };
    }

    private void AddFolderOrderMenu(ContextMenu menu, OfflineFolderScope scope, NavigationFolder item)
    {
        if (item.Role is null)
        {
            var up = Menu("In der Anzeige nach oben", "Diesen Ordner im Konto nach oben setzen. Tastatur Alt + Pfeil nach oben.",
                () => MoveFolderOrder(scope, -1));
            var down = Menu("In der Anzeige nach unten", "Diesen Ordner im Konto nach unten setzen. Tastatur Alt + Pfeil nach unten.",
                () => MoveFolderOrder(scope, 1));
            menu.Items.Add(new Separator());
            menu.Items.Add(up);
            menu.Items.Add(down);
            menu.Opening += (_, _) =>
            {
                var personal = PersonalPaths(scope.AccountId);
                var index = Array.IndexOf(personal, scope.Path);
                up.IsEnabled = index > 0;
                down.IsEnabled = index >= 0 && index < personal.Length - 1;
            };
            menu.Items.Add(Menu("Als Postausgang anzeigen …", "Diesen vorhandenen Ordner lokal als Postausgang anzeigen.",
                () => _ = SetOutboxAsync(scope)));
        }
        if (item.Role == NavigationFolderRole.Outbox && FolderSettings(scope.AccountId).OutboxPath == scope.Path)
            menu.Items.Add(Menu("Postausgang-Zuordnung entfernen", "Dem Ordner wieder seinen tatsächlichen Namen in der Navigation geben.",
                () => SaveFolderSettings(scope.AccountId, FolderSettings(scope.AccountId) with { OutboxPath = null }, scope)));
        AddFolderOrderReset(menu, scope.AccountId);
    }

    private void AddFolderOrderReset(ContextMenu menu, string accountId)
    {
        var reset = Menu("Standardreihenfolge wiederherstellen", "Persönliche Ordner in diesem Konto wieder alphabetisch anzeigen.",
            () => SaveFolderSettings(accountId, FolderSettings(accountId) with { PersonalOrder = null }));
        menu.Opening += (_, _) => reset.IsEnabled = FolderSettings(accountId).PersonalOrder is { Length: > 0 };
        menu.Items.Add(reset);
    }

    private string[] PersonalPaths(string accountId) => OrderedFolders(accountId).Where(item => item.Role is null)
        .Select(item => item.Folder.Path).ToArray();

    private void MoveFolderOrder(OfflineFolderScope source, int direction)
    {
        var personal = PersonalPaths(source.AccountId);
        var index = Array.IndexOf(personal, source.Path);
        if (index >= 0 && index + direction >= 0 && index + direction < personal.Length)
            ReorderFolders(source, personal[index + direction], after: direction > 0);
    }

    private void ReorderFolders(OfflineFolderScope source, string destination, bool after)
    {
        var current = PersonalPaths(source.AccountId);
        if (FolderNavigation.Move(current, source.Path, destination, after) is not { } moved) return;
        var settings = FolderSettings(source.AccountId);
        // Vorübergehend nicht gelistete Ordner behalten ihre Zuordnung für den nächsten Abruf.
        var known = current.ToHashSet(StringComparer.Ordinal);
        var order = moved.Concat((settings.PersonalOrder ?? []).Where(path => !known.Contains(path)))
            .Take(FolderNavigation.Limit).ToArray();
        SaveFolderSettings(source.AccountId, settings with { PersonalOrder = order }, source);
    }

    private void SaveFolderSettings(string accountId, FolderNavigationSettings settings, OfflineFolderScope? focus = null)
    {
        try { _mailStore.SaveFolderNavigation(accountId, settings); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _activity.Text = "Die lokale Ordnerreihenfolge konnte nicht gespeichert werden.";
            return;
        }
        _folderSettings[accountId] = settings;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || _archive is not null) return;
            RenderNavigation();
            if (focus is { } scope)
                _accounts.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => Equals(button.Tag, scope))?.Focus();
        });
    }

    private async Task SetOutboxAsync(OfflineFolderScope scope)
    {
        if (!PersonalPaths(scope.AccountId).Contains(scope.Path, StringComparer.Ordinal)) return;
        var dialog = CreateDialog("SaarOSS Mail · Postausgang zuordnen", 480);
        var approve = Button("Lokal zuordnen", "Diesen vorhandenen Ordner in der Ansicht als Postausgang kennzeichnen.", () =>
        {
            dialog.Close(true);
            return Task.CompletedTask;
        });
        var cancel = Cancel(dialog);
        cancel.IsDefault = true;
        dialog.Content = DialogContent(Text($"„{scope.Path}“ als Postausgang anzeigen? Die Einstellung gilt nur auf diesem Gerät. Sie verschiebt und versendet keine Nachrichten.", wrap: true),
            Actions(cancel, approve));
        if (await dialog.ShowDialog<bool>(this) && PersonalPaths(scope.AccountId).Contains(scope.Path, StringComparer.Ordinal))
            SaveFolderSettings(scope.AccountId, FolderSettings(scope.AccountId) with { OutboxPath = scope.Path }, scope);
    }

    private Control AddFolderDragHandle(Button button, OfflineFolderScope scope)
    {
        var grip = new Border
        {
            Background = Brushes.Transparent, Width = 22, Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = Text("⠿", 14, "Muted")
        };
        Configure(grip, "Ordnerreihenfolge ändern", "Diesen Ordner innerhalb desselben Kontos an eine andere Position ziehen.");
        var row = new Grid { ColumnDefinitions = new("*,Auto"), Children = { button, grip } };
        Grid.SetColumn(grip, 1);
        button.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)) return;
            MoveFolderOrder(scope, e.Key == Key.Up ? -1 : 1);
            e.Handled = true;
        };
        grip.PointerPressed += async (_, e) =>
        {
            if (_folderDrag is not null || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            var token = Guid.NewGuid().ToString("N");
            _folderDrag = (scope, token);
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(FolderDrag, token));
            e.Handled = true;
            try { await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move); }
            catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
            { _activity.Text = "Das Ziehen ist gerade nicht verfügbar. Verwende das Ordner-Kontextmenü."; }
            finally { _folderDrag = null; row.Opacity = 1; }
        };
        DragDrop.SetAllowDrop(row, true);
        DragDrop.AddDragOverHandler(row, (_, e) =>
        {
            var available = AcceptFolderDrop(scope, e);
            e.DragEffects = available ? DragDropEffects.Move : DragDropEffects.None;
            row.Opacity = available ? 0.75 : 1;
            e.Handled = true;
        });
        DragDrop.AddDragLeaveHandler(row, (_, _) => row.Opacity = 1);
        DragDrop.AddDropHandler(row, (_, e) =>
        {
            row.Opacity = 1;
            if (AcceptFolderDrop(scope, e) && _folderDrag is { } drag)
            {
                e.DragEffects = DragDropEffects.Move;
                ReorderFolders(drag.Source, scope.Path, e.GetPosition(row).Y >= row.Bounds.Height / 2);
            }
            else e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        });
        return row;
    }

    private bool AcceptFolderDrop(OfflineFolderScope target, DragEventArgs e) =>
        _folderDrag is { } drag && drag.Source.AccountId == target.AccountId && drag.Source != target &&
        StringComparer.Ordinal.Equals(e.DataTransfer.TryGetValue(FolderDrag), drag.Token);
}
