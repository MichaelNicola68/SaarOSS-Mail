// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    internal static string CertificateSummary(TlsEndpointSecurityState state)
    {
        if (!state.CertificatePresent || state.PolicyErrors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNotAvailable))
            return "Kein Serverzertifikat verfügbar. Der Servername konnte nicht geprüft werden.";
        if (state.PolicyErrors.HasFlag(System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch))
            return "Der Servername passt nicht zum Zertifikat. Die Verbindung bleibt gesperrt.";
        var result = "Die TLS-Prüfung meldet für " + state.Host + " keinen Namensfehler. Ein Zertifikat kann mehrere Servernamen enthalten.";
        if (state.TemporaryException)
            return result + "\nDer Widerrufsstatus ist weiterhin offen. Die Ausnahme endet beim Beenden von SaarOSS Mail.";
        if (state.Accepted) return result + "\nDas Zertifikat wurde ohne Ausnahme akzeptiert.";
        if (!SessionTlsApprovals.CanConfirm(state))
            return result + "\nDie Zertifikatsprüfung ist fehlgeschlagen. Keine Sitzungsausnahme möglich.";
        return result + "\nEs ist unklar, ob das Zertifikat widerrufen wurde. Eine Ausnahme gilt nur für diesen Anschluss und endet beim Schließen des Programms.";
    }

    private CertificateConsentPrompt CertificatePromptFor(Window owner, string? address = null) => async (state, token) =>
    {
        try
        {
            var decision = await Dispatcher.UIThread.InvokeAsync<Task<bool>>(
                () => AskCertificateAsync(owner, state, address, token), DispatcherPriority.Normal, token);
            return await decision;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (InvalidOperationException) { return false; }
    };

    private async Task<bool> AskCertificateAsync(Window owner, TlsEndpointSecurityState state, string? address, CancellationToken token)
    {
        if (token.IsCancellationRequested || !CanConnect || !owner.IsVisible || !SessionTlsApprovals.CanConfirm(state))
            return false;
        var dialog = CreateDialog("SaarOSS Mail · Zertifikatsausnahme bestätigen", 645);
        BindBrush(dialog, BackgroundProperty, "Canvas");
        BindBrush(dialog, ForegroundProperty, "Ink");
        dialog.MaxHeight = Math.Min(630, owner.MaxHeight);
        dialog.MaxWidth = owner.MaxWidth;
        var encryption = state.Encryption == MailEncryption.Tls ? "TLS ab Beginn" : "STARTTLS erforderlich";
        var account = address ?? _liveAccounts.FirstOrDefault(item => item.Id == state.AccountId)?.Email ?? "Aktiv geprüftes Konto";
        var explanation = new StackPanel { Spacing = 8 };
        var direction = state.Protocol == "SMTP" ? "Versand" : "Empfang";
        explanation.Children.Add(TlsBanner("Attention", direction + " · Zertifikat nicht vollständig geprüft",
            RevocationFinding(state) + " Wähle im Zweifel „Verbindung ablehnen“."));
        explanation.Children.Add(Text($"Konto · {account}\n{state.Protocol} · {state.Host}:{state.Port} · {encryption}", wrap: true));
        var hint = InspectionHint(state);
        if (hint.Length > 0) explanation.Children.Add(Text(hint, 13, "Attention", wrap: true));
        explanation.Children.Add(Text("Mit deiner Zustimmung wird die Verbindung trotz des ungeklärten Status fortgesetzt. Die Ausnahme gilt nur für dieses Konto, diesen Anschluss und dieses Zertifikat. Sie endet beim Beenden von SaarOSS Mail.", wrap: true));
        explanation.Children.Add(Text("Aussteller · " + state.Issuer, 12, "Muted", wrap: true));
        explanation.Children.Add(Text("SHA-256 · " + state.Sha256Fingerprint, 12, wrap: true));
        var details = Section("Technische Einzelheiten", Text(CertificateSummary(state) +
            $"\nZertifikatsinhaber · {state.Subject}\n{state.RevocationResult}\n{ConnectionDiagnosis.RevocationSources(state)}\n" +
            string.Join("\n", state.ChainDetails), 12, "Muted", wrap: true));
        details.IsExpanded = false;
        explanation.Children.Add(details);
        var reject = Button("Verbindung ablehnen", "Den laufenden TLS-Aufbau ohne Freigabe beenden.", () =>
        {
            dialog.Close(false);
            return Task.CompletedTask;
        });
        reject.IsCancel = reject.IsDefault = true;
        var approve = Button("Für diese Sitzung zulassen und prüfen", "Ausschließlich den angezeigten Fingerabdruck für den aktuellen Verbindungsaufbau und dieselbe Sitzung zulassen.", () =>
        {
            dialog.Close(true);
            return Task.CompletedTask;
        });
        var choices = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { reject, approve } };
        reject.Margin = new Thickness(0, 0, 6, 3);
        var content = StackGrid("*,Auto", new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = explanation
        }, choices);
        content.Margin = new Thickness(14);
        dialog.Content = content;
        using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(owner) && !token.IsCancellationRequested && CanConnect;
    }
}
