// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

public sealed class PhishingProtectionWindow : Window
{
    public PhishingProtectionWindow(PhishingAssessment assessment, string technicalDetails,
        Action<Window> openLinks, Action<Window> openAttachments, Action<Window>? openContact = null)
    {
        Title = "SaarOSS Phishing-Schutz";
        Width = 750;
        Height = 620;
        MinWidth = 380;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Brush("Canvas");
        var layout = new DockPanel { Margin = new Thickness(16) };
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        AddAction(actions, "Link-Wächter", "Vollständige Linkziele und lokale Hinweise ansehen.", () => openLinks(this));
        AddAction(actions, "Anhang-Wächter", "Anhangsangaben ansehen. Es wird keine Datei automatisch geladen.", () => openAttachments(this));
        if (openContact is not null)
            AddAction(actions, "Kontakt-Wächter", "Lokale Absendervergleiche und ihre Grenzen ansehen.", () => openContact(this));
        AddAction(actions, "Schließen", "Zum vorherigen Fenster zurückkehren.", Close).IsCancel = true;
        layout.Children.Add(actions);

        var sections = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        sections.Children.Add(new Border
        {
            Background = BackgroundFor(assessment),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Child = Text($"{assessment.Symbol}  {assessment.Label}", 19, ForegroundFor(assessment), true)
        });
        sections.Children.Add(Text(assessment.Status == PhishingStatus.NotChecked
            ? "Wähle eine Nachricht aus, um lokale Prüfergebnisse zu sehen."
            : "Die Prüfung bewertet Muster in der Nachricht. Sie gibt keine Sicherheitsgarantie.", 13));
        foreach (var limitation in assessment.Limitations)
            sections.Children.Add(Text("Prüfgrenze · " + limitation, 12, Brush("Attention")));
        foreach (var finding in assessment.Findings)
        {
            var card = new StackPanel();
            card.Children.Add(Text(finding.Level.Caption() + " · " + finding.Title, 15, Brush("Ink"), true));
            card.Children.Add(Text(finding.Reason, 13));
            card.Children.Add(Text("Empfehlung · " + finding.Advice, 13, Brush("Info"), true));
            card.Children.Add(Text("Nicht geprüft · " + finding.Unchecked, 12));
            sections.Children.Add(new Border { Child = card, Padding = new Thickness(12, 6, 12, 8),
                Background = AppearanceTheme.Brush("Panel"), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 6, 0, 0) });
        }
        var technical = new Expander
        {
            Header = "Technische Einzelheiten",
            ToolTip = "Adress-, Link- und Authentifizierungsangaben einblenden. Ein Nachrichtenheader ist kein Identitätsnachweis.",
            Margin = new Thickness(0, 10, 0, 5),
            Content = Text(technicalDetails, 12)
        };
        sections.Children.Add(technical);
        sections.Children.Add(Text("SPF, DKIM und DMARC wurden nicht eigenständig verifiziert. Linkziele wurden nicht abgerufen. Anhangsinhalte wurden nicht untersucht.", 12));
        layout.Children.Add(new ScrollViewer { Content = sections, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = layout;
    }

    private static Button AddAction(Panel panel, string label, string tip, Action action)
    {
        var button = new Button { Content = label, ToolTip = tip };
        button.Click += (_, _) => action();
        panel.Children.Add(button);
        return button;
    }

    internal static Brush ForegroundFor(PhishingAssessment assessment) => assessment.Status switch
    {
        PhishingStatus.Severe => Brush("Danger"),
        PhishingStatus.Attention or PhishingStatus.Multiple or PhishingStatus.Incomplete => Brush("Attention"),
        _ => Brush("Info")
    };

    internal static Brush BackgroundFor(PhishingAssessment assessment) => assessment.Status switch
    {
        PhishingStatus.Severe => Brush("DangerFill"),
        PhishingStatus.Attention or PhishingStatus.Multiple or PhishingStatus.Incomplete => Brush("AttentionFill"),
        _ => Brush("InfoFill")
    };

    private static TextBlock Text(string value, double size, Brush? foreground = null, bool bold = false) => new()
    {
        Text = value,
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap,
        Foreground = foreground ?? Brush("Ink"),
        Margin = new Thickness(0, 4, 0, 0)
    };

    private static Brush Brush(string role) => AppearanceTheme.Brush(role);
}
