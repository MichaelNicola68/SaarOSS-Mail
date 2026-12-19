// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Projektleitung: Michael Nicola | KI-Programmierassistenz: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Threading;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class SessionRevocationApproval
{
    private static readonly SessionCertificateGrants Approved = new();

    public static bool IsRevocationOnlyError(SslPolicyErrors errors, IEnumerable<X509ChainStatusFlags> statuses)
        => TlsSecurityStatusStore.IsRevocationOnlyError(errors, statuses);

    internal static TlsEndpointSecurityState Decide(AccountConfig account, bool smtp, TlsEndpointSecurityState state,
        CancellationToken token, bool allowPrompt)
    {
        if (state.Accepted || !state.SuspensionExceptionEligible || token.IsCancellationRequested)
            return state;
        var endpoint = Endpoint(account, smtp, state.Sha256Fingerprint);
        var decision = Approved.Evaluate(endpoint, state.PolicyErrors, state.StatusFlags,
            () => allowPrompt && ConfirmForSession(state, token), token);
        return decision ? state with
        {
            Accepted = true,
            TemporaryException = true,
            ValidationResult = "Für diese Programmsitzung ausdrücklich zugelassen. Der Sperrstatus bleibt ungeklärt."
        } : state;
    }

    internal static SessionCertificateEndpoint Endpoint(AccountConfig account, bool smtp, string fingerprint) =>
        new(account.Id, (smtp ? account.SmtpHost : account.ImapHost).Trim().TrimEnd('.').ToLowerInvariant(),
            smtp ? account.SmtpPort : account.ImapPort, smtp, smtp ? account.SmtpSecurity : account.ImapSecurity, fingerprint);

    private static bool ConfirmForSession(TlsEndpointSecurityState state, CancellationToken token)
    {
        var application = Application.Current;
        if (application is null || application.Dispatcher.HasShutdownStarted) return false;

        bool Ask()
        {
            if (token.IsCancellationRequested) return false;
            var text = $"{state.Protocol} · {state.Host}:{state.Port}\nAussteller: {state.Issuer}\nSHA-256: {state.Sha256Fingerprint}\n\n" +
                $"{state.RevocationResult}\n\nNur für diesen Konto-Endpunkt und dieses Zertifikat bis zum Programmende zulassen? " +
                "Bei jeder Verbindung wird Windows erneut prüfen. Widerruf, Namensfehler und andere Zertifikatsfehler bleiben gesperrt.\n\n" +
                (state.InspectionSuspected ? state.InspectionAssessment + "\n\n" : "") +
                "Wähle „Nein“, wenn du den Aussteller oder die Verbindung nicht einordnen kannst.";
            var owner = application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
            const string title = "Sperrstatus ungeklärt – vorübergehende Zulassung";
            var result = owner is not null
                ? MessageBox.Show(owner, text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return result == MessageBoxResult.Yes && !token.IsCancellationRequested;
        }

        try
        {
            return application.Dispatcher.CheckAccess() ? Ask() : application.Dispatcher.Invoke(Ask, DispatcherPriority.Send);
        }
        catch (InvalidOperationException) { return false; }
        catch (OperationCanceledException) { return false; }
    }
}

internal readonly record struct SessionCertificateEndpoint(string Account, string Host, int Port, bool Smtp, MailEncryption Encryption, string Sha256);

internal sealed class SessionCertificateGrants
{
    private readonly ConcurrentDictionary<SessionCertificateEndpoint, byte> _approved = new();

    internal bool Evaluate(SessionCertificateEndpoint endpoint, SslPolicyErrors errors, IEnumerable<X509ChainStatusFlags> statuses,
        Func<bool> confirm, CancellationToken token)
    {
        if (!SessionRevocationApproval.IsRevocationOnlyError(errors, statuses) || token.IsCancellationRequested ||
            endpoint.Sha256.Length != 64 || !endpoint.Sha256.All(char.IsAsciiHexDigit)) return false;
        if (_approved.ContainsKey(endpoint)) return true;
        if (!confirm() || token.IsCancellationRequested) return false;
        _approved.TryAdd(endpoint, 0);
        return true;
    }
}

