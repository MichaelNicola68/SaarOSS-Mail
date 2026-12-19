// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed class ProfileCleanupWindow : Window
{
    public ProfileCleanupWindow(string profile)
    {
        Title = "SaarOSS Mail – Lokale Bereinigung";
        Width = 690; Height = 500; MinWidth = 530; MinHeight = 390;
        ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var service = new ProfileCleanup(profile);
        var root = new DockPanel { Margin = new Thickness(14) };
        var top = new StackPanel();
        top.Children.Add(ComposeUi.Text("Lokale Bereinigung", 21, true));
        top.Children.Add(ComposeUi.Text("Angezeigt werden bekannte temporäre Dateien und das alte rotierte Diagnoseprotokoll ab einem Tag Alter. Markierte Dateien werden innerhalb des Profils in „bereinigung-ablage“ verschoben.", 12));
        var status = ComposeUi.Text("", 12);
        top.Children.Add(status);
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        var candidates = new ListBox { SelectionMode = SelectionMode.Multiple };
        var actions = new WrapPanel();
        actions.Children.Add(ComposeUi.Button("Aktualisieren", "Mögliche Dateien und ihre Größen erneut auflisten.", Refresh));
        actions.Children.Add(ComposeUi.Button("Auswahl in Ablage verschieben …", "Nur die ausgewählten Dateien nach Bestätigung in die lokale Ablage verschieben.", () =>
        {
            var selected = candidates.SelectedItems.Cast<ListBoxItem>().Select(item => (CleanupItem)item.Tag).ToArray();
            if (selected.Length == 0) { status.Text = "Wähle die Dateien aus, die du verschieben möchtest."; return; }
            var details = string.Join("\n", selected.Select(item => item.RelativePath));
            if (MessageBox.Show(this, details + $"\n\n{selected.Sum(item => item.Bytes):N0} Byte in die lokale Ablage verschieben?",
                "Bereinigung bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            try
            {
                var result = service.SetAside(selected);
                Refresh();
                status.Text = $"{result.Moved} verschoben, {result.Skipped} übersprungen. Die Ablage bleibt im Profilordner erhalten.";
            }
            catch (Exception) { status.Text = "Die Auswahl konnte nicht vollständig verschoben werden. Prüfe den Ablageordner."; }
        }));
        actions.Children.Add(ComposeUi.Button("Schließen", "Das Fenster schließen.", Close));
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        root.Children.Add(candidates);
        Content = root;
        Refresh();

        void Refresh()
        {
            candidates.Items.Clear();
            try
            {
                var files = service.Inspect();
                foreach (var file in files) candidates.Items.Add(new ListBoxItem
                {
                    Tag = file, Content = $"{file.RelativePath} · {file.Bytes:N0} Byte · {file.LastWriteUtc.ToLocalTime():dd.MM.yyyy HH:mm}"
                });
                status.Text = $"{files.Length} mögliche Dateien · {files.Sum(file => file.Bytes):N0} Byte";
            }
            catch (Exception) { status.Text = "Die Dateiliste konnte nicht gelesen werden."; }
        }
    }
}
