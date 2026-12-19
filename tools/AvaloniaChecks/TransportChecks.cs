// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static AccountChecks;

internal static class TransportChecks
{
    internal static async Task<int> ProbeWebDeAsync()
    {
        OfflineNetwork.SetOffline(false);
        var credentials = new ProbeCredentials();
        var transport = new ReadOnlyMailTransport(credentials);
        var provider = MailProviderCatalog.Providers.Single(item => item.Name == "WEB.DE");
        var missingCertificates = 0;
        foreach (var (smtp, alternative) in new[] { (false, false), (true, false), (false, true) })
        {
            var account = new AccountConfig { Email = "tls-pruefung@example.invalid" };
            provider.Apply(account);
            if (alternative) { account.ImapPort = 143; account.ImapSecurity = MailEncryption.StartTls; }
            var result = await transport.CheckAsync(account, smtp, null, default);
            var protocol = smtp ? "SMTP" : "IMAP";
            Console.WriteLine(result.Summary(protocol));
            if (result.CertificateDetails is { } state)
            {
                Console.WriteLine($"{state.Host}:{state.Port} · {state.Encryption} · Aussteller: {state.Issuer}");
                Console.WriteLine($"Zeit: {state.ValidFrom} bis {state.ValidUntil} · Namenstatus: {state.PolicyErrors}");
                static string Presence(bool? flag) => flag switch { true => "vorhanden", false => "fehlt", _ => "ungeprüft" };
                Console.WriteLine($"CRL im Endzertifikat: {Presence(state.LeafCrlDistributionPoints)}; OCSP im Endzertifikat: {Presence(state.LeafOcspResponder)}");
                Console.WriteLine($"Für Sitzungsausnahme geeignet: {SessionTlsApprovals.CanConfirm(state)} · sichtbare Ketteneinträge: {state.ObservedChainLength}");
                Console.WriteLine(string.Join("\n", state.ChainDetails));
            }
            else
            {
                missingCertificates++;
                Console.WriteLine($"Kein Zertifikat erhalten · {protocol} · Phase: {result.Phase}");
            }
            Console.WriteLine();
            Check("Diagnose überträgt keine Anmeldung und liest keine Zugangsdaten", result.Authenticated is null && credentials.Reads == 0);
        }
        return missingCertificates == 0 ? 0 : 1;
    }

    internal static async Task<int> CheckRequiredStartTlsAsync()
    {
        OfflineNetwork.SetOffline(false);
        var credentials = new ProbeCredentials();
        var transport = new ReadOnlyMailTransport(credentials, (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var account = Account();
        account.ImapHost = "imap-pruefung.example.invalid";
        account.ImapPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        account.ImapSecurity = MailEncryption.StartTls;
        var server = ObservePlainImapAsync(listener, deadline.Token);
        var result = await transport.CheckAsync(account, false, null, deadline.Token, useStoredLogin: true);
        var authSeen = await server;
        Console.WriteLine(result.Summary("IMAP mit erforderlichem STARTTLS"));
        Check("IMAP ohne STARTTLS-Angebot bleibt vor Zugangsspeicherzugriff und Anmeldung gesperrt",
            result is { Reached: true, Tls: false, Certificate: null, Authenticated: null } && !authSeen && credentials.Reads == 0);
        return 0;
    }

    private static async Task<bool> ObservePlainImapAsync(TcpListener listener, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await stream.WriteAsync("* OK [CAPABILITY IMAP4rev1 AUTH=PLAIN] Synthetischer IMAP-Pruefserver\r\n"u8.ToArray(), token);
        while (await reader.ReadLineAsync(token) is { } line)
        {
            var fields = line.Split(' ', 3);
            if (fields.Length < 2) throw new InvalidDataException("Der synthetische IMAP-Server erhielt einen nicht erwarteten Befehl.");
            if (fields[1].Equals("LOGIN", StringComparison.OrdinalIgnoreCase) ||
                fields[1].Equals("AUTHENTICATE", StringComparison.OrdinalIgnoreCase)) return true;
            if (!fields[1].Equals("CAPABILITY", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Der synthetische IMAP-Server erhielt einen nicht erwarteten Befehl.");
            var response = "* CAPABILITY IMAP4rev1 AUTH=PLAIN\r\n" + fields[0] + " OK CAPABILITY\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(response), token);
        }
        return false;
    }

    internal static async Task<int> CheckCancellationAsync()
    {
        var credentials = new ProbeCredentials();
        var adapter = new ReadOnlyMailTransport(credentials, (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]));
        var account = Account();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        listener.Start();
        account.ImapPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync(cancel.Token);
        var report = adapter.CheckAsync(account, false, "synthetisch", cancel.Token);
        using var peer = await accept;
        await cancel.CancelAsync();
        var cancelled = false;
        try { await report; }
        catch (OperationCanceledException) { cancelled = true; }
        AccountChecks.Check("Manueller Abbruch meldet einen Abbruch und liest keine Zugangsdaten", cancelled && credentials.Reads == 0);
        return 0;
    }

    internal static async Task<int> RunAsync()
    {
        var credentials = new ProbeCredentials();
        var failures = 0;
        var dnsCalls = 0;
        var account = Account();
        var tag = Guid.NewGuid().ToString("N")[..8];
        account.ImapHost = $"imap-{tag}.example.invalid";
        account.SmtpHost = $"smtp-{tag}.example.invalid";
        Task<IPAddress[]> Resolve(string _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            dnsCalls++;
            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        }
        var transport = new ReadOnlyMailTransport(credentials, Resolve);
        OfflineNetwork.SetOffline(true);
        try
        {
            var offline = await transport.CheckAsync(account, false, "synthetisch", default);
            Report("Offline-Modus stoppt vor DNS, TCP und Zugangsdaten", offline is { Dns: null, Reached: null, Authenticated: null } &&
                dnsCalls == 0 && credentials.Reads == 0);
        }
        finally { OfflineNetwork.SetOffline(false); }

        var unsafePort = account.Copy();
        unsafePort.ImapPort = 143;
        unsafePort.ImapSecurity = MailEncryption.Tls;
        var wrongMode = await transport.CheckAsync(unsafePort, false, "synthetisch", default);
        Report("IMAP 143 verweigert ein anderes TLS-Verfahren vor DNS und Anmeldung",
            wrongMode is { Dns: null, Reached: null, Authenticated: null } &&
            wrongMode.Detail.Contains("verpflichtendem STARTTLS", StringComparison.Ordinal) && dnsCalls == 0 && credentials.Reads == 0);

        using var rsa = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=anderer-server.example.invalid", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = generated.Export(X509ContentType.Pfx);
        using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        foreach (var smtp in new[] { false, true })
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            account.ImapPort = account.SmtpPort = port;
            account.ImapSecurity = account.SmtpSecurity = MailEncryption.Tls;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var server = ObserveHandshakeAsync(listener, certificate, deadline.Token);
            var prompts = 0;
            var result = await transport.CheckAsync(account, smtp, "Synthetisches-nicht-uebertragen", deadline.Token, prompt: (_, _) =>
            {
                Interlocked.Increment(ref prompts);
                return Task.FromResult(true);
            });
            Console.WriteLine(result.Summary(smtp ? "SMTP" : "IMAP"));
            int? received = null;
            try { received = await server; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Console.WriteLine("Lokale TLS-Gegenstelle hat das Zeitlimit erreicht. Der Einzeltest kann keine Zertifikatsablehnung bestätigen.");
            }
            var nameMismatch = result.CertificateDetails?.PolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) == true;
            var seen = result.CertificateDetails;
            var fingerprint = seen?.Sha256Fingerprint == certificate.GetCertHashString(HashAlgorithmName.SHA256);
            Console.WriteLine($"Prüfdetails · Inhaber: {seen?.Subject} · Aussteller: {seen?.Issuer} · Testzertifikat entspricht sichtbarer Kette: {fingerprint} · Anwendungsbytes: {received} · Zugangsdatenzugriffe: {credentials.Reads}");
            Report((smtp ? "SMTP" : "IMAP") + " blockiert die ungültige Kette und den falschen Namen vor Dialog und Anmeldung",
                result is { Reached: true, Tls: false, Certificate: false, Authenticated: null } &&
                nameMismatch && seen?.Sha256Fingerprint is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
                (fingerprint || seen.Subject != certificate.Subject || seen.Issuer != certificate.Issuer) &&
                received == 0 && credentials.Reads == 0 && prompts == 0);
        }

        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            account.ImapPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            var limited = new ReadOnlyMailTransport(credentials, Resolve, TimeSpan.FromSeconds(1));
            var reportTask = limited.CheckAsync(account, false, "synthetisch", default);
            using var peer = await accept;
            var report = await reportTask;
            Report("TLS-Zeitlimit bleibt vom Anmeldestatus getrennt", report is { Reached: true, Certificate: null, Authenticated: null } &&
                report.Detail.Contains("Zeitlimit", StringComparison.Ordinal));
        }
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        using (var cancel = new CancellationTokenSource())
        {
            listener.Start();
            account.ImapPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync();
            var reportTask = transport.CheckAsync(account, false, "synthetisch", cancel.Token);
            using var peer = await accept;
            await cancel.CancelAsync();
            var cancelled = false;
            try { await reportTask; }
            catch (OperationCanceledException) { cancelled = true; }
            Report("Absichtlicher Abbruch beendet eine laufende TLS-Prüfung", cancelled);
        }

        var revocation = TlsSecurityStatusStore.Observe("synthetisch", "IMAP", account.ImapHost, 993, certificate,
            null, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors);
        Report("Namensfehler sind für eine Sitzungsausnahme ausgeschlossen", !revocation.Accepted && !revocation.SuspensionExceptionEligible);
        Report("Unbekannter Sperrstatus und Widerruf werden verschieden bewertet",
            TlsSecurityStatusStore.IsRevocationOnlyError(SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.RevocationStatusUnknown]) &&
            !TlsSecurityStatusStore.IsRevocationOnlyError(SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.Revoked]));
        var selector = new MailboxSelection();
        MessageIdentity[] rows = [new(new("a", "INBOX", 5), 1), new(new("b", "INBOX", 5), 1), new(new("a", "Archiv", 5), 1)];
        selector.Toggle(rows[1], rows);
        selector.Toggle(rows[2], rows);
        selector.Reconcile(null, [rows[0], rows[2]], filtered: true);
        Report("Auswahl mit gleicher UID trennt Konten, Ordner und ausgeblendete Quellen", selector.Count == 1 && selector.Contains(rows[2]));
        selector.Reconcile(null, [new(new("a", "Archiv", 6), 1)], filtered: false);
        Report("Geänderte UIDVALIDITY hebt die alte Auswahl auf", selector.Count == 0);
        return failures;

        void Report(string title, bool passed)
        {
            if (!passed) failures++;
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")} · {title}");
        }
    }

    private static async Task<int> ObserveHandshakeAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = new SslStream(peer.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            return await stream.ReadAsync(new byte[64], token);
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { return 0; }
    }

    private sealed class ProbeCredentials : ICredentialStore
    {
        public int Reads { get; private set; }
        public string Read(string accountId) { Reads++; throw new AccountCredentialMissingException(); }
        public void Delete(string accountId) => throw new InvalidOperationException();
        public void Save(string accountId, string username, string password) => throw new InvalidOperationException();
    }
}
