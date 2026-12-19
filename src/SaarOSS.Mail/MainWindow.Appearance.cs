// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private bool _appearancePreview;
    private (Button Button, string Label, string Symbol, object Original, Thickness Padding, double Height)[]? _appearanceButtons;

    private (MessageColumn Key, DataGridColumn Column)[] GetMessageColumns() =>
    [
        (MessageColumn.Status, StatusColumn), (MessageColumn.Account, AccountColumn), (MessageColumn.Sender, SenderColumn),
        (MessageColumn.Subject, SubjectColumn), (MessageColumn.Date, DateColumn), (MessageColumn.Size, SizeColumn),
        (MessageColumn.Attachment, AttachmentColumn), (MessageColumn.Flag, FlagColumn),
        (MessageColumn.Recipient, RecipientColumn), (MessageColumn.Folder, FolderColumn)
    ];

    private async void OpenAppearance(Window owner)
    {
        if (_appearancePreview || !_uiSettingsLoaded) return;
        var old = _uiLayoutSettings.Appearance;
        _appearancePreview = true;
        var choice = old;
        try
        {
            var dialog = new AppearanceWindow(old, ApplyAppearance) { Owner = owner };
            if (dialog.ShowDialog() == true) choice = dialog.Choice;
        }
        finally
        {
            _appearancePreview = false;
            ApplyAppearance(choice);
        }
        if (ReferenceEquals(old, choice)) return;
        _uiLayoutSettings = _uiLayoutSettings with { Appearance = choice };
        await SaveUiLayoutSettingsAsync();
    }

    private void ApplyAppearance(AppearanceSettings settings)
    {
        AppearanceTheme.Apply(settings);
        ApplyListDensity(settings);
        ApplyColumnVisibility(settings);
        ApplyToolbarAppearance(settings.Toolbar);
    }

    private void ApplyListDensity(AppearanceSettings settings)
    {
        var (font, height) = settings.Density switch
        {
            MessageDensity.Compact => (10, 27),
            MessageDensity.Comfortable => (12, 38),
            MessageDensity.Large => (15, 52),
            _ => _uiLayoutSettings.ViewMode switch
            {
                "Compact" => (10, 27),
                "Normal" => (12, 40),
                _ => (11, 32)
            }
        };
        if (settings.ListSize > 0) font = settings.ListSize;
        MessageList.FontSize = font;
        MessageList.RowHeight = Math.Max(settings.RowHeight > 0 ? settings.RowHeight : height, font * 1.65 + 6);
        MessageList.GridLinesVisibility = _uiLayoutSettings.ViewMode == "Table"
            ? DataGridGridLinesVisibility.All : DataGridGridLinesVisibility.Horizontal;
    }

    private void ApplyColumnVisibility(AppearanceSettings settings)
    {
        foreach (var (key, column) in GetMessageColumns())
        {
            var defaultVisible = key switch
            {
                MessageColumn.Account => _uiLayoutSettings.ShowAccountColumn,
                MessageColumn.Recipient or MessageColumn.Folder => false,
                _ => true
            };
            var visible = settings.Visibility.GetValueOrDefault(key, defaultVisible) || key == MessageColumn.Account && InSmartFolder;
            column.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
        AccountColumnVisibilityItem.IsChecked = settings.Visibility.GetValueOrDefault(MessageColumn.Account, _uiLayoutSettings.ShowAccountColumn);
        Resources["SaarFolderDetailVisibility"] = FolderColumn.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        ScrollViewer.SetHorizontalScrollBarVisibility(MessageList, settings.Visibility.Count > 0
            ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden);
    }

    private void ApplyStoredColumnLayout()
    {
        var columns = GetMessageColumns();
        if (_uiLayoutSettings.TableColumns.Length == 0)
        {
            var legacy = columns.Where(item => item.Key is not (MessageColumn.Account or MessageColumn.Recipient or MessageColumn.Folder)).ToArray();
            for (var index = 0; index < legacy.Length && index < _uiLayoutSettings.MessageColumnWidths.Length; index++)
            {
                var (key, column) = legacy[index];
                // Profiles that saved the original default keep the flexible subject width.
                var width = _uiLayoutSettings.MessageColumnWidths[index];
                if (key != MessageColumn.Subject || width != 260) column.Width = new DataGridLength(width);
            }
            AccountColumn.Width = new DataGridLength(_uiLayoutSettings.AccountColumnWidth);
            return;
        }
        var saved = _uiLayoutSettings.TableColumns.ToDictionary(item => item.Column);
        var ordered = columns.OrderBy(item => saved.TryGetValue(item.Key, out var state) ? state.DisplayIndex : int.MaxValue).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var (key, column) = ordered[index];
            column.DisplayIndex = index + 1;
            if (saved.TryGetValue(key, out var state) && state.Width is { } width)
                column.Width = new DataGridLength(width);
        }
    }

    private MessageColumnLayout[] CaptureColumnLayout() => GetMessageColumns()
        .Select(item => new MessageColumnLayout(item.Key, item.Column.DisplayIndex,
            item.Column.Width.IsAbsolute ? item.Column.Width.Value : null)).ToArray();

    private void ApplyToolbarAppearance(ToolbarAppearance appearance)
    {
        _appearanceButtons ??= new[]
        {
            (ComposeButton, "Neue Nachricht", "✎"), (AddressBookButton, "Adressbuch", "▤"),
            (ReplyButton, "Antworten", "↶"), (ReplyAllButton, "Allen antworten", "↫"), (ForwardButton, "Weiterleiten", "↗"), (RefreshButton, "Abrufen", "⟳"),
            (RefreshAllButton, "Alle Konten", "⟳"), (SmartSearchButton, "Suche & Konten", "⌕"),
            (ReadButton, "Gelesen / Ungelesen", "◉"), (FlagButton, "Kennzeichnen", "☆"),
            (ArchiveButton, "Archivieren", "▣"), (TrashButton, "Papierkorb", "⌫"), (ViewButton, "Ansicht", "☷"), (RulesButton, "Regel-Zentrum", "≡"),
            (SettingsButton, "Einstellungen", "⚙"), (HeaderAccountsButton, "Konten", "☷"),
            (HeaderUpdateButton, "Fehler & Aktualisierungen", "⚠"), (HeaderAboutButton, "Über SaarOSS", "ⓘ")
        }.Select(item => (item.Item1, item.Item2, item.Item3, item.Item1.Content, item.Item1.Padding, item.Item1.MinHeight)).ToArray();
        foreach (var (button, label, symbol, original, padding, height) in _appearanceButtons)
        {
            AutomationProperties.SetName(button, label);
            button.Content = appearance switch
            {
                ToolbarAppearance.Existing => original,
                ToolbarAppearance.Icons => symbol,
                _ => symbol + "  " + label
            };
            button.Padding = appearance == ToolbarAppearance.Compact ? new Thickness(5, 2, 5, 2) : padding;
            button.MinHeight = appearance == ToolbarAppearance.Compact ? 25 : height;
        }
    }
}
