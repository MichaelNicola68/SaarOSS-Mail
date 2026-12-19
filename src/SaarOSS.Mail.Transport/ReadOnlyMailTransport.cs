// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using static SaarOSS.Mail.Services.ImapReadSupport;

namespace SaarOSS.Mail.Services;

public sealed record ReadOnlyPage(MailboxIdentity Mailbox, MailSummary[] Rows, uint? OlderThan, int? Unread)
{
    public LiveMailboxSupport? Actions { get; init; }
}

public interface IReadOnlyMailTransport
{
    Task<ConnectionCheck> CheckAsync(AccountConfig account, bool smtp, string? password, CancellationToken token,
        bool useStoredLogin = false, CertificateConsentPrompt? prompt = null);
    Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> NavigationAsync(AccountConfig account, CancellationToken token,
        CertificateConsentPrompt? prompt = null);
    Task<ReadOnlyPage> PageAsync(AccountConfig account, string path, MailboxIdentity? expected, uint? olderThan, CancellationToken token,
        CertificateConsentPrompt? prompt = null);
    Task<OfflineMailBody> ReadAsync(AccountConfig account, MessageIdentity identity, CancellationToken token, CertificateConsentPrompt? prompt = null);
}

public sealed partial class ReadOnlyMailTransport : IReadOnlyMailTransport
{
    private const int TimeoutMilliseconds = 15_000;
    private const int PageSize = 50;
    private readonly SemaphoreSlim _connections = new(2, 2);
    private readonly ICredentialStore _credentials;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly TimeSpan _deadline;
    private readonly SessionTlsApprovals _certificateApprovals;

    public ReadOnlyMailTransport(ICredentialStore credentials, SessionTlsApprovals? certificateApprovals = null)
        : this(credentials, Dns.GetHostAddressesAsync, certificateApprovals: certificateApprovals) { }

    internal ReadOnlyMailTransport(ICredentialStore credentials, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        TimeSpan? testDeadline = null, SessionTlsApprovals? certificateApprovals = null)
    {
        _credentials = credentials;
        _resolve = resolve;
        _deadline = testDeadline ?? TimeSpan.FromSeconds(35);
        _certificateApprovals = certificateApprovals ?? new();
    }

    public async Task<ConnectionCheck> CheckAsync(AccountConfig account, bool smtp, string? password, CancellationToken token,
        bool useStoredLogin = false, CertificateConsentPrompt? prompt = null)
    {
        var progress = new Steps();
        using var limit = Limited(token);
        try
        {
            await UseSlotAsync(async () =>
            {
                using IMailService connection = smtp ? new SmtpClient() : new ImapClient();
                await OpenAsync(connection, account, smtp, password, progress, limit.Token, useStoredLogin, prompt).ConfigureAwait(false);
                return true;
            }, limit.Token).ConfigureAwait(false);
            return progress.Report(progress.Authenticated == true ? "Anmeldung bestätigt. Es wurde keine Nachricht übertragen." :
                "TLS-Verbindung hergestellt. Die Anmeldung wurde nicht durchgeführt.");
        }
        catch (Exception) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); throw; }
        catch (Exception error) when (ExpectedFailure(error))
        {
            var missingStartTls = error is NotSupportedException && progress.Phase == "TLS-Aufbau" && progress.Certificate is null &&
                (smtp ? account.SmtpSecurity : account.ImapSecurity) == MailEncryption.StartTls;
            return progress.Report(progress.Failure(error, limit.IsCancellationRequested)) with { ProtocolUnsupported = missingStartTls };
        }
    }

    public Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> NavigationAsync(AccountConfig account, CancellationToken token,
        CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var folders = await ListMailboxesAsync(client, ct).ConfigureAwait(false);
            if (folders.Length > 1_000) throw new MailboxRequestException("Der Server meldet zu viele Ordner für diese Ausgabe.");
            var paths = folders.Where(folder => folder.Selectable).OrderBy(folder => folder.Role != MailboxRole.Inbox)
                .Select(folder => folder.Path).Take(32);
            return (folders, await GetUnreadCountsAsync(client, paths, ct).ConfigureAwait(false));
        }, token, prompt);

    public Task<ReadOnlyPage> PageAsync(AccountConfig account, string path, MailboxIdentity? expected, uint? olderThan, CancellationToken token,
        CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var folder = await client.GetFolderAsync(path, ct).ConfigureAwait(false);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
            var identity = new MailboxIdentity(account.Id, folder.FullName, folder.UidValidity);
            if (identity.Validity == 0 || expected is { } known && identity != known)
                throw new MailboxChangedException();
            if (olderThan is not null && expected is null) throw new MailboxChangedException();
            var end = folder.Count - 1;
            UniqueId? anchor = olderThan is { } before ? new UniqueId(identity.Validity, before) : null;
            if (anchor is { } uid) end = await FindBoundaryAsync(folder, uid, ct).ConfigureAwait(false) - 1;
            var actions = DescribeActions(client, folder);
            if (end < 0) return new(identity, [], null, null) { Actions = actions };
            var start = Math.Max(0, end - PageSize + 1);
            var response = await folder.FetchAsync(start, end, OverviewFields, ct).ConfigureAwait(false);
            if (anchor is { } boundary && await FindBoundaryAsync(folder, boundary, ct).ConfigureAwait(false) != end + 1)
                throw new MailboxChangedException();
            EnsureMessageValidity(folder, identity.Validity);
            var summaries = response.Where(row => row.Index >= start && row.Index <= end && row.UniqueId.IsValid &&
                    (olderThan is null || row.UniqueId.Id < olderThan.Value)).DistinctBy(row => row.UniqueId.Id).ToArray();
            if (summaries.Length != end - start + 1)
                throw new MailboxRequestException("Die Nachrichtenliste hat sich während des Abrufs geändert. Lade den Ordner neu.");
            var messages = summaries.Select(row => ToMailSummary(account, identity.Path, identity.Validity, row))
                .OrderByDescending(row => row.Date).ThenByDescending(row => row.Uid).ToArray();
            return new ReadOnlyPage(identity, messages, start > 0 ? summaries.Min(row => row.UniqueId.Id) : null, null) { Actions = actions };
        }, token, prompt);

    private static async Task<int> FindBoundaryAsync(IMailFolder folder, UniqueId uid, CancellationToken token)
    {
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId, token).ConfigureAwait(false);
        return summaries.SingleOrDefault(summary => summary.UniqueId.IsValid && summary.UniqueId.Id == uid.Id)?.Index ?? throw new MailboxChangedException();
    }

    public Task<OfflineMailBody> ReadAsync(AccountConfig account, MessageIdentity identity, CancellationToken token, CertificateConsentPrompt? prompt = null) =>
        UseImapAsync(account, async (client, ct) =>
        {
            var (folder, uid, summary) = await OpenReadContextAsync(client, account, identity, ct).ConfigureAwait(false);
            if (summary.Body?.ContentType is { } mime && (OpenPgpMime.IsEncrypted(mime) || OpenPgpMime.IsSigned(mime)))
                return new OfflineMailBody(new("Diese Nachricht verwendet OpenPGP. Wähle in der Schutzakte „OpenPGP prüfen oder entschlüsseln“.", false)
                { OpenPgp = new(OpenPgpMime.IsEncrypted(mime), false, OpenPgpSignatureStatus.None) }, null);
            var body = await ReadOrdinaryTextAsync(folder, uid, summary, ct).ConfigureAwait(false);
            MessageSafetyReport? headers;
            try { headers = await ReadSafetyHeadersAsync(folder, uid, ct).ConfigureAwait(false); }
            catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or ImapCommandException or OperationCanceledException)
            { headers = null; }
            EnsureMessageValidity(folder, identity.Mailbox.Validity);
            return new OfflineMailBody(body with { CanRequestFormattedBody = summary.HtmlBody is { Octets: > 0 and <= MaxBodyBytes } }, headers);
        }, token, prompt);

    private static async Task<(IMailFolder Folder, UniqueId Uid, IMessageSummary Summary)> OpenReadContextAsync(
        ImapClient client, AccountConfig account, MessageIdentity identity, CancellationToken token)
    {
        if (identity.Mailbox.AccountId != account.Id || identity.Mailbox.Validity == 0 || identity.Uid == 0)
            throw new MailboxChangedException();
        var folder = await client.GetFolderAsync(identity.Mailbox.Path, token).ConfigureAwait(false);
        await folder.OpenAsync(FolderAccess.ReadOnly, token).ConfigureAwait(false);
        if (!StringComparer.Ordinal.Equals(folder.FullName, identity.Mailbox.Path)) throw new MailboxChangedException();
        EnsureMessageValidity(folder, identity.Mailbox.Validity);
        var uid = new UniqueId(identity.Mailbox.Validity, identity.Uid);
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, token).ConfigureAwait(false);
        var summary = summaries.SingleOrDefault(row => row.UniqueId.IsValid && row.UniqueId.Id == uid.Id) ??
            throw new MailboxRequestException("Diese Nachricht ist im bestätigten Ordner nicht mehr vorhanden.");
        EnsureMessageValidity(folder, identity.Mailbox.Validity);
        return (folder, uid, summary);
    }

    private async Task<T> UseImapAsync<T>(AccountConfig account, Func<ImapClient, CancellationToken, Task<T>> action, CancellationToken token,
        CertificateConsentPrompt? prompt = null)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused) throw new MailboxRequestException("Dieses Konto ist pausiert.");
        using var limit = Limited(token);
        var progress = new Steps();
        try
        {
            return await UseSlotAsync(async () =>
            {
                using var client = new ImapClient();
                await OpenAsync(client, account, false, null, progress, limit.Token, useStoredLogin: true, prompt).ConfigureAwait(false);
                OfflineNetwork.RequireOnline();
                return await action(client, limit.Token).ConfigureAwait(false);
            }, limit.Token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); throw; }
        catch (MailboxChangedException) { throw; }
        catch (MailboxRequestException) { throw; }
        catch (Exception error) when (ExpectedFailure(error))
        {
            throw new MailboxRequestException(progress.Failure(error, limit.IsCancellationRequested));
        }
    }

    private async Task<T> UseSlotAsync<T>(Func<Task<T>> run, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        await _connections.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            OfflineNetwork.RequireOnline();
            return await run().ConfigureAwait(false);
        }
        finally { _connections.Release(); }
    }

    private async Task OpenAsync(IMailService service, AccountConfig account, bool smtp, string? password,
        Steps progress, CancellationToken token, bool useStoredLogin = false, CertificateConsentPrompt? prompt = null)
    {
        OfflineNetwork.RequireOnline();
        var protocol = smtp ? "SMTP" : "IMAP";
        var host = AccountManagement.Host(smtp ? account.SmtpHost : account.ImapHost);
        var port = smtp ? account.SmtpPort : account.ImapPort;
        var encryption = smtp ? account.SmtpSecurity : account.ImapSecurity;
        if (!smtp && port == 143 && encryption != MailEncryption.StartTls)
            throw new MailboxRequestException("IMAP auf Port 143 ist ausschließlich mit verpflichtendem STARTTLS verfügbar.");
        var security = encryption switch
        {
            MailEncryption.Tls => SecureSocketOptions.SslOnConnect,
            MailEncryption.StartTls => SecureSocketOptions.StartTls,
            _ => throw new MailboxRequestException("Eine verschlüsselte Verbindungsart ist erforderlich.")
        };
        service.Timeout = TimeoutMilliseconds;
        service.CheckCertificateRevocation = true;
        service.ServerCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            progress.Phase = "Zertifikatsprüfung";
            var state = TlsSecurityStatusStore.Observe(account.Id, protocol, host, port, certificate, chain, errors);
            var (crl, ocsp) = InspectRevocationSources(certificate);
            state = state with { Encryption = encryption, LeafCrlDistributionPoints = crl, LeafOcspResponder = ocsp };
            progress.Certificate = prompt is null ? _certificateApprovals.Apply(account, smtp, state, token) :
                _certificateApprovals.DecideAsync(account, smtp, state, prompt, token).GetAwaiter().GetResult();
            TlsSecurityStatusStore.Record(progress.Certificate);
            return progress.Certificate.Accepted && !token.IsCancellationRequested && !OfflineNetwork.IsOffline;
        };
        progress.Phase = "DNS-Auflösung";
        progress.Dns = false;
        var addresses = await _resolve(host, token).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        progress.Dns = true;
        progress.Phase = "TCP-Verbindung";
        progress.Reached = false;
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            OfflineNetwork.RequireOnline();
            await socket.ConnectAsync(addresses, port, token).ConfigureAwait(false);
            progress.Reached = true;
            progress.Phase = "TLS-Aufbau";
            progress.Tls = false;
            OfflineNetwork.RequireOnline();
            if (prompt is null)
                await service.ConnectAsync(socket, host, port, security, token).ConfigureAwait(false);
            else
                // MailKit verlangt eine synchrone Entscheidung. Die Oberfläche bleibt während der Rückfrage frei.
                await Task.Run(() => service.ConnectAsync(socket, host, port, security, token), token).ConfigureAwait(false);
        }
        catch { socket.Dispose(); throw; }
        if (!service.IsSecure || progress.Certificate is not { Accepted: true } certificateState)
            throw new SslHandshakeException("Zertifikatsprüfung ohne bestätigtes TLS.");
        progress.Tls = true;
        progress.Certificate = certificateState with { LastSuccessfulTlsConnection = DateTimeOffset.UtcNow };
        TlsSecurityStatusStore.Record(progress.Certificate);
        if (password is null && !useStoredLogin) return;
        token.ThrowIfCancellationRequested();
        OfflineNetwork.RequireOnline();
        progress.Phase = "Anmeldung";
        if (account.Authentication == AccountAuthentication.OAuth)
            throw new MailboxRequestException("Diese Avalonia-Ausgabe bietet für dieses Konto noch keine OAuth-Anmeldung.");
        var login = smtp ? account.SmtpLogin : account.ImapLogin;
        var secret = password ?? _credentials.Read(AccountChanges.CredentialKey(account));
        token.ThrowIfCancellationRequested();
        OfflineNetwork.RequireOnline();
        try { await service.AuthenticateAsync(string.IsNullOrEmpty(login) ? account.Email : login, secret, token).ConfigureAwait(false); }
        catch (MailKit.Security.AuthenticationException) { progress.Authenticated = false; throw; }
        progress.Authenticated = true;
    }

    private static (bool? Crl, bool? Ocsp) InspectRevocationSources(X509Certificate? certificate)
    {
        if (certificate is null) return (null, null);
        try
        {
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            var crl = leaf.Extensions["2.5.29.31"] is not null;
            var aia = leaf.Extensions["1.3.6.1.5.5.7.1.1"];
            if (aia is null) return (crl, false);
            var access = new X509AuthorityInformationAccessExtension(aia.RawData, aia.Critical);
            return (crl, access.EnumerateOcspUris().Any());
        }
        catch (CryptographicException) { return (null, null); }
    }

    private CancellationTokenSource Limited(CancellationToken token)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_deadline);
        return limit;
    }

    private static bool ExpectedFailure(Exception error) => error is IOException or InvalidDataException or SocketException or
        TimeoutException or OperationCanceledException or MailKit.ProtocolException or MailKit.CommandException or
        System.Security.Authentication.AuthenticationException or MailKit.Security.AuthenticationException or SslHandshakeException or
        InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException;

    private sealed class Steps
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        public string Phase { get; set; } = "Vorbereitung";
        public bool? Dns, Reached, Tls, Authenticated;
        public TlsEndpointSecurityState? Certificate;
        public ConnectionCheck Report(string details) => new(Dns, Reached, Tls, Certificate?.Accepted, Authenticated, details, DateTimeOffset.UtcNow)
        { CertificateDetails = Certificate, Phase = Phase, Elapsed = _timer.Elapsed };

        public string Failure(Exception error, bool timeout)
        {
            if (OfflineNetwork.IsOffline) return "Der manuelle Offline-Modus sperrt die Verbindung.";
            if (Certificate is { Accepted: false }) return Certificate.ValidationResult + ". Anmeldung ungeprüft.";
            if (timeout || error is TimeoutException) return $"Zeitlimit in der Phase „{Phase}“. Eine Ablehnung der Zugangsdaten wurde nicht bestätigt.";
            if (Dns == false) return "Der Servername ließ sich nicht auflösen. Prüfe den Servernamen und die Netzwerkverbindung.";
            if (Reached == false) return "Der Serveranschluss antwortet nicht. Prüfe Port und Verbindung.";
            if (Tls == false) return "Der verschlüsselte Verbindungsaufbau scheiterte. Anmeldung ungeprüft.";
            if (Authenticated == false) return "Der Server hat die Anmeldung abgelehnt. Prüfe App-Kennwort und Freigabe für E-Mail-Programme.";
            if (error is AccountCredentialMissingException or MailboxRequestException or ProtectedCredentialStoreException) return error.Message;
            return Authenticated == true ? "Der Server konnte den lesenden Abruf nicht abschließen." :
                "Die Anmeldung konnte nicht abgeschlossen werden. Eine Ablehnung der Zugangsdaten wurde nicht bestätigt.";
        }
    }
}
