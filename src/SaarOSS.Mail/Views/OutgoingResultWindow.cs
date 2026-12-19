// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class OutgoingResultWindow : Window
{
    public bool CloseComposer { get; private set; }
    public bool CopyAsDraft { get; private set; }

    public OutgoingResultWindow(OutgoingResult result)
    {
        Title = "SaarOSS Mail – Versandergebnis";
        Width = 620; Height = 410; MinWidth = 490; MinHeight = 310;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var root = new DockPanel { Margin = new(18) };
        var commands = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        commands.Children.Add(ComposeUi.Button("Zum Nachrichtenfenster", "Ergebnis schließen und den bisherigen Zustand ansehen.", Close));
        if (result.State != OutgoingState.Editable)
            commands.Children.Add(ComposeUi.Button("Als neuen Entwurf kopieren", "Eine neue Nachricht aus dem bisherigen Inhalt anlegen. Ein Versand erfordert eine neue Freigabe.",
                () => { CopyAsDraft = true; Close(); }));
        commands.Children.Add(ComposeUi.Button("Nachrichtenfenster schließen", "Ergebnis und Nachrichtenfenster schließen.",
            () => { CloseComposer = true; Close(); }, primary: true));
        DockPanel.SetDock(commands, Dock.Bottom); root.Children.Add(commands);
        var details = new StackPanel();
        details.Children.Add(ComposeUi.Text("Versandergebnis", 22, true));
        details.Children.Add(ComposeUi.Text(result.State switch
        {
            OutgoingState.Accepted => "✓ SMTP-Übergabe bestätigt",
            OutgoingState.Uncertain => "⚠ SMTP-Übergabestatus unklar",
            _ => "✕ SMTP-Übergabe fehlgeschlagen"
        }, 15, true, AppearanceTheme.Brush(result.State == OutgoingState.Accepted ? "Success" : "Attention")));
        details.Children.Add(ComposeUi.Text(result.State != OutgoingState.Accepted ? "ⓘ Gesendet-Kopie nicht bestätigt" :
            result.CopySaved switch { true => "✓ Gesendet-Kopie gespeichert", false => "⚠ Gesendet-Kopie fehlgeschlagen", _ => "ⓘ Gesendet-Kopie nicht bestätigt" }, 14, true));
        details.Children.Add(ComposeUi.Text(result.Detail, 13));
        if (result.State == OutgoingState.Accepted)
            details.Children.Add(ComposeUi.Text("Die bestätigte Annahme durch den SMTP-Server ist kein Zustellnachweis beim Empfänger.", 12));
        var technical = new Expander { Header = "Technische Einzelheiten", ToolTip = "Nachrichtenkennung und lokal bestätigten Versandzustand anzeigen.",
            Margin = new(0, 9, 0, 0), Content = ComposeUi.Text("Nachrichtenkennung: " + result.Draft.MessageId + "\n" + result.Draft.StateLabel, 12) };
        details.Children.Add(technical);
        root.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
    }
}
