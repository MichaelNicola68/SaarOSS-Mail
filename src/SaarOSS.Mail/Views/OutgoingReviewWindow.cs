// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MimeKit;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

public sealed class OutgoingReviewWindow : Window
{
    public bool Cancelled { get; private set; }

    public OutgoingReviewWindow(OutgoingReview review, Action<Window>? openContactWatcher = null)
    {
        Title = "SaarOSS Versand-Wächter";
        Width = 790;
        Height = 650;
        MinWidth = 550;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");
        var shell = new DockPanel { Margin = new Thickness(16) };
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        actions.Children.Add(ComposeUi.Button("Nachricht bearbeiten", "Zum unveränderten Entwurf zurückkehren.", () => DialogResult = false));
        actions.Children.Add(ComposeUi.Button("Versand abbrechen", "Diese Freigabe abbrechen. Der Entwurf bleibt im Editor.", () =>
        {
            Cancelled = true;
            DialogResult = false;
        }));
        var confirm = ComposeUi.Button("Nachricht verbindlich senden",
            review.CanSend ? "Die gezeigte Nachricht jetzt einmalig an den SMTP-Server übergeben."
                : "Behebe zuerst die rot gekennzeichneten Sperrgründe.", () => DialogResult = true, primary: true);
        confirm.IsEnabled = review.CanSend;
        if (openContactWatcher is not null)
            actions.Children.Add(ComposeUi.Button("Kontakt-Wächter", "Die lokalen Vergleiche der Empfängeradressen mit gespeicherten Kontakten ansehen.", () => openContactWatcher(this)));
        actions.Children.Add(confirm);
        shell.Children.Add(actions);

        var details = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        details.Children.Add(ComposeUi.Text("Versand freigeben", 21, true));
        details.Children.Add(ComposeUi.Text("Vergleiche Absender, Empfänger und Anhänge mit deiner Absicht. Die Prüfung wertet nur lokale Angaben aus.", 12));
        var summary = new StackPanel { Margin = new Thickness(0, 8, 0, 6) };
        Add("Absender", review.Account is { } account ? $"{account.DisplayName} <{account.Email}>" : "Nicht ausgewählt");
        Add("An", Addresses(review.To));
        Add("CC · sichtbar", Addresses(review.Cc));
        Add("BCC · verdeckt", Addresses(review.Bcc));
        Add("Betreff", review.Subject.Length == 0 ? "(Ohne Betreff)" : review.Subject);
        Add("OpenPGP", OpenPgpDesktop.Label(review.OpenPgp));
        if (review.KeyPlan is { } keys)
        {
            Add("Beteiligte Schlüsselfingerabdrücke", string.Join("\n", keys.Fingerprints));
            Add("Sichtbare Metadaten", "Betreff, Absender, sichtbare Empfänger und weitere Nachrichtenkopfzeilen bleiben sichtbar.");
        }
        Add("Nachrichtenformat", review.Formatted is null ? "Nurtext" : $"Formatiertes HTML mit Nurtextalternative · {review.Formatted.Images.Length} eingebettete Bilder");
        if (review.Approved is {} approved) Add("Vorbereitete MIME-Größe", $"{approved.Size:N0} Byte einschließlich eingebetteter Bilder und Anhänge");
        Add("Versandfertige Anhänge", $"{review.Files.Length} · {review.AttachmentBytes:N0} Byte" +
            (review.Files.Length == 0 ? "" : "\n" + string.Join("\n", review.Files.Select(file => $"{file.Name} · {file.Bytes.Length:N0} Byte"))));
        details.Children.Add(new Border { Background = AppearanceTheme.Brush("Panel"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = summary });
        void Add(string label, string value)
        {
            summary.Children.Add(ComposeUi.Text(label, 12, true));
            summary.Children.Add(ComposeUi.Text(value, 12));
        }

        foreach (var finding in review.Findings.OrderByDescending(finding => finding.Blocking).ThenByDescending(finding => finding.Level))
        {
            var flag = new StackPanel();
            var critical = finding.Blocking || finding.Level == SecurityFindingLevel.Severe;
            var informational = !finding.Blocking && finding.Level == SecurityFindingLevel.Information;
            var label = finding.Blocking ? "Versand gesperrt" : finding.Level.Caption();
            flag.Children.Add(ComposeUi.Text(label + " · " + finding.Title, 13, true,
                ComposeUi.Brush(critical ? "Danger" : informational ? "Info" : "Attention")));
            flag.Children.Add(ComposeUi.Text(finding.Advice, 12));
            details.Children.Add(new Border { Background = ComposeUi.Brush(critical ? "DangerFill" : informational ? "InfoFill" : "AttentionFill"),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 5, 10, 7), Margin = new Thickness(0, 5, 0, 0), Child = flag });
        }
        if (review.Findings.Length == 0) details.Children.Add(ComposeUi.Text("Die lokalen Regeln haben keine Auffälligkeiten erkannt.", 12));
        if (review.LinkChecks.Length > 0)
        {
            var links = new StackPanel();
            foreach (var link in review.LinkChecks.Take(100))
                links.Children.Add(ComposeUi.Text(link.VisibleText + "\nZiel: " + link.OriginalAddress +
                    (link.Findings.Length == 0 ? "" : "\n" + string.Join(" · ", link.Findings)), 12));
            details.Children.Add(new Expander { Header = "Link-Wächter · vollständige Zieladressen",
                ToolTip = "Sichtbaren Linktext, tatsächliche Zieladresse und Hinweise vor der Freigabe prüfen.",
                Content = links, Margin = new(0, 8, 0, 3) });
        }
        var messagePreview = new Expander { Header = "Nurtext einschließlich Signatur anzeigen",
            ToolTip = "Den Nachrichtentext prüfen, der bei Bestätigung übergeben wird.", Content = ComposeUi.Text(review.Body, 12), Margin = new Thickness(0, 9, 0, 2) };
        details.Children.Add(messagePreview);
        shell.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = shell;
    }

    private static string Addresses(MailboxAddress[] addresses) =>
        addresses.Length == 0 ? "Keine" : string.Join("; ", addresses.Select(mailbox => mailbox.Address));
}

internal static class ComposeUi
{
    internal static Brush Brush(string role) => AppearanceTheme.Brush(role);

    internal static TextBlock Text(string value, double size, bool bold = false, Brush? color = null) => new()
    {
        Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = color ?? Brush("Ink")
    };

    internal static Button Button(string title, string hint, Action? action = null, bool primary = false)
    {
        var button = new Button { Content = title, ToolTip = hint, MinHeight = 30, Padding = new Thickness(8, 4, 8, 4) };
        ToolTipService.SetShowOnDisabled(button, true);
        if (primary && Application.Current.TryFindResource("PrimaryButton") is Style style) button.Style = style;
        if (action is not null) button.Click += (_, _) => action();
        return button;
    }

    internal static Grid Field(string label, Control field)
    {
        AutomationProperties.SetName(field, label);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var caption = Text(label, 12, true);
        caption.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(caption);
        field.MinHeight = 28;
        field.Padding = new Thickness(6, 3, 6, 3);
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    internal static Window Dialog(Window owner, string title, double width, double height) => new()
    {
        Owner = owner, Title = title, Width = width, Height = height, ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brush("Canvas")
    };
}
