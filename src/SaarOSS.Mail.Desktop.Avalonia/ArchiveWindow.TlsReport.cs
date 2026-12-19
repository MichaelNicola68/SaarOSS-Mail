// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    // Reine Anzeige. Eine Farbe kann weder den Transport noch eine Ausnahme freigeben.
    internal static string TlsTone(TlsEndpointSecurityState? state, ConnectionCheck? check, string status)
    {
        if (status is "Blockiert" or "DNS fehlgeschlagen" or "Nicht erreichbar" or "TLS fehlt" or "TLS fehlgeschlagen" ||
            state is { Accepted: false }) return "Danger";
        if (state is null && check is null) return "Info";
        if (state is not { Accepted: true, TemporaryException: false, CertificatePresent: true } ||
            state.PolicyErrors != System.Net.Security.SslPolicyErrors.None ||
            state.StatusFlags.Any(flag => flag != System.Security.Cryptography.X509Certificates.X509ChainStatusFlags.NoError) ||
            check is { Tls: not true } || check?.Certificate == false || InspectionHint(state).Length != 0)
            return "Attention";
        return "Success";
    }

    private static Border TlsBanner(string tone, string heading, string? detail = null)
    {
        var badge = detail is null;
        var body = new StackPanel { Spacing = 3 };
        body.Children.Add(Text(heading, badge ? 12 : 15, tone, wrap: true, weight: FontWeight.SemiBold));
        if (detail is not null) body.Children.Add(Text(detail, 13, tone, wrap: true));
        var panel = new Border
        {
            Padding = badge ? new Thickness(8,3) : new Thickness(12,9),
            BorderThickness = new Thickness(3,0,0,0), CornerRadius = new CornerRadius(5),
            Child = body
        };
        BindBrush(panel, Border.BackgroundProperty, tone + "Fill");
        BindBrush(panel, Border.BorderBrushProperty, tone);
        return panel;
    }

    private async Task ShowTlsReportAsync(Window owner, string preview)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Anonymisierter Verbindungsbericht", 690, 540);
        var note = Text("Die Vorschau nutzt vorhandene Befunde. Sie öffnet keine Verbindung und versendet keine Daten.", 13, "Muted", wrap: true);
        var output = Text(preview, 13, "Ink", wrap: true);
        var feedback = Text("Kopieren legt genau diesen Text in die Zwischenablage.", 12, "Muted", wrap: true);
        var copy = Button("Bericht kopieren", "Nur die angezeigte Vorschau in die Zwischenablage kopieren.", async () =>
        {
            try
            {
                if (dialog.Clipboard is not { } clipboard)
                {
                    feedback.Text = "Die Zwischenablage ist nicht verfügbar.";
                    return;
                }
                await clipboard.SetTextAsync(preview);
                feedback.Text = "Anonymisierter Bericht kopiert.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException or
                UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OperationCanceledException)
            {
                feedback.Text = "Kopieren fehlgeschlagen. Die Vorschau bleibt geöffnet.";
            }
        });
        copy.Classes.Add("primary");
        var sheet = new Border { Padding = new Thickness(14), CornerRadius = new CornerRadius(7), Child = output };
        BindBrush(sheet, Border.BackgroundProperty, "Panel");
        var content = new StackPanel { Spacing = 10, Children = { note, sheet, feedback } };
        dialog.Content = StackGrid("*,Auto", ComposeScroll(content), Actions(copy, CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(14);
        await dialog.ShowDialog(owner);
    }
}
