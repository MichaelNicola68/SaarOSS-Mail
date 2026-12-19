// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

internal sealed class ContactWatcherWindow : Window
{
    internal ContactWatcherWindow(IEnumerable<ContactFinding> findings)
    {
        Title = "SaarOSS Kontakt-Wächter";
        Width = 700;
        Height = 545;
        MinWidth = 470;
        MinHeight = 330;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ComposeUi.Brush("Canvas");
        var shell = new DockPanel { Margin = new(17) };
        var header = new StackPanel();
        header.Children.Add(ComposeUi.Text("SaarOSS Kontakt-Wächter", 22, true));
        header.Children.Add(ComposeUi.Text(ContactWatcher.Limits, 12));
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);
        var close = ComposeUi.Button("Schließen", "Das Ergebnis der lokalen Kontaktprüfung schließen.", Close);
        close.IsCancel = true;
        close.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(close, Dock.Bottom);
        shell.Children.Add(close);
        var body = new StackPanel();
        foreach (var finding in findings.DefaultIfEmpty(new ContactFinding(ContactStatus.Incomplete,
                     "Für die aktuelle Auswahl liegt keine vollständige Kontaktprüfung vor.", "", "Öffne eine empfangene Nachricht oder starte die Versandprüfung.")))
        {
            var card = new StackPanel();
            var color = ComposeUi.Brush(finding.AttentionRequired ? "Attention" : "Info");
            var level = finding.AttentionRequired ? SecurityFindingLevel.Suspicion : SecurityFindingLevel.Information;
            card.Children.Add(ComposeUi.Text(level.Caption() + " · " + finding.Label, 14, true, color));
            card.Children.Add(ComposeUi.Text(finding.Detail, 12));
            if (finding.Compared.Length > 0)
                card.Children.Add(new Expander { Header = "Verglichene Adressen", Content = ComposeUi.Text(finding.Compared, 11),
                    ToolTip = "Die vollständigen lokal verglichenen Adressen anzeigen." });
            card.Children.Add(ComposeUi.Text(finding.Advice, 12, true));
            body.Children.Add(new Border { Background = ComposeUi.Brush("Panel"), CornerRadius = new(8), Padding = new(11), Margin = new(0, 6, 0, 0), Child = card });
        }
        shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = shell;
    }
}

