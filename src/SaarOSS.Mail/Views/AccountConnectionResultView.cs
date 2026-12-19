// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Views;

internal sealed class AccountConnectionResultView : Border
{
    private readonly string _protocol;
    private readonly TextBlock _result = ComposeUi.Text("", 12);
    private readonly TextBlock _details = ComposeUi.Text("", 12);
    private readonly Expander _chain;
    internal Button Retry { get; }

    internal AccountConnectionResultView(string title)
    {
        _protocol = title.StartsWith("SMTP", StringComparison.Ordinal) ? "SMTP" : "IMAP";
        Background = ComposeUi.Brush("Panel");
        BorderBrush = ComposeUi.Brush("Line");
        BorderThickness = new(1);
        CornerRadius = new(9);
        Padding = new(11, 6, 11, 7);
        Margin = new(0, 5, 0, 0);
        var items = new StackPanel();
        items.Children.Add(ComposeUi.Text(title, 14, true));
        items.Children.Add(_result);
        _chain = new Expander { Header = "Zertifikat und Kette", Content = _details,
            ToolTip = "Aussteller, genaue Kettenfehler, Sperrstatus und SHA-256-Fingerabdrücke anzeigen.", Visibility = Visibility.Collapsed };
        items.Children.Add(_chain);
        Retry = ComposeUi.Button(_protocol + " erneut prüfen", $"Gezielt nur {_protocol} mit den aktuellen Einstellungen erneut prüfen.");
        Retry.HorizontalAlignment = HorizontalAlignment.Left;
        items.Children.Add(Retry);
        Child = items;
        Reset();
    }

    internal void Working() => Reset("Prüfung läuft …");

    internal void Reset(string detail = "Ungeprüft.")
    {
        _result.Text = detail;
        _details.Text = "";
        _chain.Visibility = Visibility.Collapsed;
        _chain.IsExpanded = false;
    }

    internal void Show(ConnectionCheck report)
    {
        var detail = report.CertificateDetails;
        _result.Text = (detail is not null ? $"{detail.Host}:{detail.Port}\n" : "") + report.Summary(_protocol);
        if (report.Elapsed.TotalMilliseconds > 0) _result.Text += $"\n{report.Phase} · {report.Elapsed.TotalSeconds:0.0} s";
        if (detail is null) return;
        _chain.Visibility = Visibility.Visible;
        _details.Text = Describe(detail);
        _result.Text += $"\nAussteller: {detail.Issuer}\nSperrstatus: {detail.RevocationResult}";
        if (detail.InspectionSuspected) _result.Text += "\nHinweis auf mögliche lokale AVG-TLS-Inspektion.";
        _chain.IsExpanded = false;
    }

    internal void AddHint(string hint) => _result.Text += "\n" + hint;

    internal static string Describe(TlsEndpointSecurityState state) =>
        $"Aussteller: {state.Issuer}\nGültig: {state.ValidFrom} bis {state.ValidUntil}\n" +
        $"SHA-256: {state.Sha256Fingerprint}\nSperrstatus: {state.RevocationResult}\n" +
        $"Kettenfehler: {string.Join(" · ", state.ChainErrors.DefaultIfEmpty("Keine gemeldet"))}\n" +
        $"{state.InspectionAssessment}\n\n{string.Join("\n\n", state.ChainDetails)}";
}

