// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public delegate Task<bool> CertificateConsentPrompt(TlsEndpointSecurityState certificate, CancellationToken token);

/// <summary>Freigaben für genau einen Konto-Endpunkt und ein Zertifikat im aktuellen Programmprozess.</summary>
public sealed class SessionTlsApprovals
{
    private readonly ConcurrentDictionary<Endpoint, byte> _confirmed = new();
    private readonly SemaphoreSlim _promptGate = new(1, 1);

    public static bool CanConfirm(TlsEndpointSecurityState state) =>
        state.CertificatePresent && !state.Accepted && !state.TemporaryException && state.SuspensionExceptionEligible &&
        state.Sha256Fingerprint.Length == 64 && state.Sha256Fingerprint.All(char.IsAsciiHexDigit) &&
        TlsSecurityStatusStore.IsRevocationOnlyError(state.PolicyErrors, state.StatusFlags);

    public bool Confirm(AccountConfig account, bool smtp, TlsEndpointSecurityState state, CancellationToken token)
    {
        if (token.IsCancellationRequested || !TryEndpoint(account, smtp, state, out var endpoint)) return false;
        _confirmed.TryAdd(endpoint, 0);
        return true;
    }

    public TlsEndpointSecurityState Apply(AccountConfig account, bool smtp, TlsEndpointSecurityState state, CancellationToken token)
    {
        if (token.IsCancellationRequested || !TryEndpoint(account, smtp, state, out var endpoint) || !_confirmed.ContainsKey(endpoint))
            return state;
        return state with
        {
            Accepted = true,
            TemporaryException = true,
            ValidationResult = "Für diese Programmsitzung ausdrücklich zugelassen. Der Sperrstatus bleibt ungeklärt."
        };
    }

    public async Task<TlsEndpointSecurityState> DecideAsync(AccountConfig account, bool smtp, TlsEndpointSecurityState state,
        CertificateConsentPrompt? prompt, CancellationToken token)
    {
        var existing = Apply(account, smtp, state, token);
        if (existing.Accepted || prompt is null || token.IsCancellationRequested || !TryEndpoint(account, smtp, state, out _))
            return existing;
        try
        {
            await _promptGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                existing = Apply(account, smtp, state, token);
                if (existing.Accepted || token.IsCancellationRequested) return existing;
                if (!await prompt(state, token).WaitAsync(token).ConfigureAwait(false) || !Confirm(account, smtp, state, token))
                    return state;
                return Apply(account, smtp, state, token);
            }
            finally { _promptGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return state; }
    }

    private static bool TryEndpoint(AccountConfig account, bool smtp, TlsEndpointSecurityState state, out Endpoint endpoint)
    {
        endpoint = default;
        if (!CanConfirm(state) || !StringComparer.Ordinal.Equals(account.Id, state.AccountId) ||
            !StringComparer.Ordinal.Equals(smtp ? "SMTP" : "IMAP", state.Protocol)) return false;
        var host = AccountManagement.Host(smtp ? account.SmtpHost : account.ImapHost);
        var port = smtp ? account.SmtpPort : account.ImapPort;
        var encryption = smtp ? account.SmtpSecurity : account.ImapSecurity;
        if (!StringComparer.Ordinal.Equals(host, state.Host) || port != state.Port || state.Encryption != encryption || !Enum.IsDefined(encryption)) return false;
        endpoint = new(account.Id, host, port, smtp, encryption, state.Sha256Fingerprint.ToUpperInvariant());
        return true;
    }

    private readonly record struct Endpoint(string Account, string Host, int Port, bool Smtp, MailEncryption Encryption, string Sha256);
}
