// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Security;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class MailService
{
    private readonly ConcurrentDictionary<(string Id, string Protocol), ConnectionCheck> _connectionChecks = new();
    public ConnectionCheck? LastConnectionFailure(string id) => new[] { LastConnectionCheck(id, "IMAP"), LastConnectionCheck(id, "SMTP") }
        .OfType<ConnectionCheck>().Where(report => report.Authenticated != true).MaxBy(report => report.Tested);

    private void RememberConnection(AccountConfig account, string protocol, ConnectionCheck report)
    {
        _connectionChecks[(account.Id, protocol)] = report;
    }

    public ConnectionCheck? LastConnectionCheck(string id, string protocol) => _connectionChecks.GetValueOrDefault((id, protocol));

    public void ForgetConnectionChecks(string id)
    {
        _connectionChecks.TryRemove((id, "IMAP"), out _);
        _connectionChecks.TryRemove((id, "SMTP"), out _);
        _smtpChecks.TryRemove(id, out _);
        TlsSecurityStatusStore.Forget(id);
    }

    private sealed class ConnectionProgress
    {
        public bool? Dns, Reached, Tls, Certificate, Authenticated;
        public TlsEndpointSecurityState? CertificateDetails;
        public bool AuthenticationStarted;
        public string Phase = "Vorbereitung";
        public bool ConnectionTimedOut;
        public Stopwatch Timer { get; } = Stopwatch.StartNew();
        public ConnectionCheck Result(AccountConfig account, string detail) =>
            new(Dns, Reached, Tls, Certificate, Authenticated, detail, DateTimeOffset.UtcNow,
                account.Authentication == AccountAuthentication.OAuth) { CertificateDetails = CertificateDetails, Phase = Phase, Elapsed = Timer.Elapsed };
        public string Failure(Exception error, bool timedOut = false)
        {
            if (Certificate == false)
                return "Das Serverzertifikat wurde abgelehnt. " + CertificateDetails?.ValidationResult + " Die Anmeldung wurde nicht versucht.";
            if (timedOut || ConnectionTimedOut)
            {
                if (Tls == false && CertificateDetails is null && Reached == true)
                    return "Nach der TCP-Verbindung wurde bis zum Zeitlimit kein Serverzertifikat empfangen. Prüfe Anschluss, TLS-Verfahren, Netzwerk und bei installiertem Virenschutz die Einstellungen für verschlüsselte E-Mails. Die Anmeldung wurde nicht versucht.";
                return $"Zeitlimit in der Phase „{Phase}“. " + (AuthenticationStarted ?
                    "Der Mailserver hat keine Ablehnung der Zugangsdaten bestätigt." : "Die Anmeldung wurde nicht versucht.");
            }
            if (error is OAuthMailException or SaarOSS.Mail.Platform.AccountCredentialMissingException) return error.Message;
            if (Dns == false) return "Der Servername ließ sich nicht auflösen. Prüfe Schreibweise, Internetverbindung und DNS-Einstellungen.";
            if (Reached == false) return "Der Mailserver antwortet an diesem Anschluss nicht. Prüfe Anschlussnummer und Firewall.";
            if (Tls == false) return "Die TLS-Verbindung oder der Protokollaufbau konnte nicht abgeschlossen werden. Prüfe Serveranschluss und Verschlüsselung. Die Anmeldung wurde nicht versucht.";
            if (Authenticated == false) return "Der Mailserver hat die Anmeldung abgelehnt. Prüfe die offizielle Anbieterhilfe zu App-Kennwort und Freigabe für E-Mail-Programme.";
            if (AuthenticationStarted) return "Die Anmeldung konnte nicht abgeschlossen werden. Eine Ablehnung der Zugangsdaten wurde nicht bestätigt.";
            return error is OperationCanceledException ? "Der Server hat nicht rechtzeitig geantwortet." : UserMessageFormatter.ToGerman(error);
        }
    }

    public Task<ConnectionCheck> CheckAccountEndpointAsync(AccountConfig account, bool smtp, AccountLogin? attempt,
        CancellationToken token, bool remember = true) => CheckEndpointAsync(account, smtp, attempt, token, remember, authenticate: true);

    public Task<ConnectionCheck> ProbeAccountTlsAsync(AccountConfig account, bool smtp, CancellationToken token) =>
        CheckEndpointAsync(account, smtp, null, token, remember: false, authenticate: false);

    private async Task<ConnectionCheck> CheckEndpointAsync(AccountConfig account, bool smtp, AccountLogin? attempt,
        CancellationToken token, bool remember, bool authenticate)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        var progress = new ConnectionProgress();
        var protocol = smtp ? "SMTP" : "IMAP";
        if (remember) TlsSecurityStatusStore.Begin(account.Id, protocol);
        ConnectionCheck report;
        try
        {
            OfflineNetwork.RequireOnline();
            var host = smtp ? account.SmtpHost : account.ImapHost;
            var port = smtp ? account.SmtpPort : account.ImapPort;
            progress.Phase = "DNS-Auflösung";
            progress.Dns = false;
            var addresses = await Dns.GetHostAddressesAsync(host, limit.Token);
            if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
            progress.Dns = true;
            progress.Phase = "TCP-Verbindungsaufbau";
            progress.Reached = false;
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(addresses, port, limit.Token);
            progress.Reached = true;
            if (smtp)
            {
                using var client = await OpenAuthenticatedSmtpAsync(account, limit.Token, attempt, progress, remember, socket, authenticate);
                // Die Verbindungsprüfung ist abgeschlossen. Beim Beenden ist kein weiterer Netzwerkdialog erforderlich.
                await client.DisconnectAsync(false, CancellationToken.None);
            }
            else
            {
                using var client = await ConnectImapAsync(account, limit.Token, attempt, progress, remember, socket, authenticate);
                // Die Verbindungsprüfung ist abgeschlossen. Beim Beenden ist kein weiterer Netzwerkdialog erforderlich.
                await client.DisconnectAsync(false, CancellationToken.None);
            }
            report = progress.Result(account, authenticate ? "Anmeldung bestätigt. Es wurde keine Nachricht übertragen." :
                "TLS und Serverzertifikat geprüft. Die Anmeldung wurde nicht versucht.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { report = progress.Result(account, progress.Failure(error, limit.IsCancellationRequested)); }
        if (remember) RememberConnection(account, protocol, report);
        return report;
    }

    private static async Task ConnectEncryptedAsync(IMailService connection, AccountConfig account, bool smtp,
        ConnectionProgress progress, bool remember, Socket? socket, CancellationToken token, bool allowSessionException)
    {
        var protocol = smtp ? "SMTP" : "IMAP";
        var host = smtp ? account.SmtpHost : account.ImapHost;
        var port = smtp ? account.SmtpPort : account.ImapPort;
        var security = SocketSecurity(smtp ? account.SmtpSecurity : account.ImapSecurity);
        if (remember) TlsSecurityStatusStore.Begin(account.Id, protocol);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var connectionToken = deadline.Token;
        connection.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            var evidence = TlsSecurityStatusStore.Observe(account.Id, protocol, host, port, certificate, chain, errors);
            if (allowSessionException) evidence = SessionRevocationApproval.Decide(account, smtp, evidence, connectionToken, allowPrompt: true);
            progress.Reached = true;
            progress.Certificate = evidence.Accepted;
            progress.CertificateDetails = evidence;
            progress.Phase = evidence.Accepted ? "TLS- oder Protokollaufbau nach Zertifikatsprüfung" : "Zertifikatsprüfung";
            if (remember) TlsSecurityStatusStore.Record(evidence);
            return evidence.Accepted && !connectionToken.IsCancellationRequested;
        };
        progress.Tls = false;
        progress.Phase = "TLS-Aufbau";
        try
        {
            OfflineNetwork.RequireOnline();
            if (socket is null) await connection.ConnectAsync(host, port, security, connectionToken);
            else await connection.ConnectAsync(socket, host, port, security, connectionToken);
        }
        finally { progress.ConnectionTimedOut = deadline.IsCancellationRequested && !token.IsCancellationRequested; }
        if (!connection.IsSecure || progress.CertificateDetails is not { Accepted: true } validated)
            throw new MailKit.Security.SslHandshakeException("Keine akzeptierte TLS-Verbindung vorhanden.");
        connectionToken.ThrowIfCancellationRequested();
        progress.Reached = progress.Tls = true;
        progress.Phase = "Verschlüsselte Verbindung hergestellt";
        progress.CertificateDetails = validated with { LastSuccessfulTlsConnection = DateTimeOffset.UtcNow };
        if (remember) TlsSecurityStatusStore.Record(progress.CertificateDetails);
    }

    private static SecureSocketOptions SocketSecurity(MailEncryption configuration) => configuration switch
    {
        MailEncryption.Tls => SecureSocketOptions.SslOnConnect,
        MailEncryption.StartTls => SecureSocketOptions.StartTls,
        _ => throw new InvalidOperationException("Eine verschlüsselte Verbindungsart ist erforderlich.")
    };

    private async Task AuthenticateAccountAsync(IMailService connection, AccountConfig account, bool smtp,
        AccountLogin? attempt, ConnectionProgress progress, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        progress.Phase = "Anmeldung";
        var key = AccountChanges.CredentialKey(account);
        var login = smtp ? account.SmtpLogin : account.ImapLogin;
        if (string.IsNullOrEmpty(login)) login = account.Email;
        if (account.Authentication == AccountAuthentication.OAuth)
        {
            var registration = OAuthRegistration.For(account);
            OAuthMailToken grant;
            try { grant = attempt?.Token ?? await PlatformServices.OAuth.GetTokenAsync(key, registration, token); }
            catch (Exception error) when (error is not (OperationCanceledException or OAuthMailException))
            { throw new OAuthMailException("Die geschützte OAuth-Freigabe konnte nicht geladen oder aktualisiert werden."); }
            OfflineNetwork.RequireOnline();
            progress.AuthenticationStarted = true;
            try { await connection.AuthenticateAsync(new SaslMechanismOAuth2(login, grant.AccessToken), token); }
            catch (MailKit.Security.AuthenticationException)
            {
                progress.Authenticated = false;
                throw new OAuthMailException("Der Mailserver hat die OAuth-Anmeldung abgelehnt. Prüfe die Kontofreigaben und melde das Konto erneut an.", true);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { throw new OAuthMailException("Die OAuth-Anmeldung konnte über diese Mailserververbindung nicht abgeschlossen werden."); }
        }
        else
        {
            var password = attempt?.Password ?? _credentials.Read(key);
            progress.AuthenticationStarted = true;
            try { await connection.AuthenticateAsync(login, password, token); }
            catch (MailKit.Security.AuthenticationException) { progress.Authenticated = false; throw; }
            finally { password = string.Empty; }
        }
        progress.Authenticated = true;
        progress.Phase = "Anmeldung bestätigt";
    }
}

