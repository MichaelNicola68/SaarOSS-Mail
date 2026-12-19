// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class TlsEndpointChecks
{
    internal static async Task<int> RunAsync()
    {
        var passed = 0;
        var count = 0;
        var first = new SessionCertificateEndpoint("synthetisch", "imap.example.invalid", 993, false, MailEncryption.Tls, new string('A', 64));
        var grants = new SessionCertificateGrants();
        const SslPolicyErrors errors = SslPolicyErrors.RemoteCertificateChainErrors;
        X509ChainStatusFlags[] flags = [X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation];
        Check("Beide Sperrflags als kombinierter Windows-Wert bleiben getrennt von Widerruf", SessionRevocationApproval.IsRevocationOnlyError(errors, flags) &&
            TlsSecurityStatusStore.ValidationText(errors, flags).Contains("OfflineRevocation") && TlsSecurityStatusStore.ValidationText(errors, flags).Contains("RevocationStatusUnknown"));
        var promptCount = 0;
        bool Approve() { promptCount++; return true; }
        Check("Ablehnung hinterlässt keine Sitzungsausnahme", !grants.Evaluate(first, errors, flags, () => false, default) &&
            !grants.Evaluate(first, errors, flags, () => false, default));
        Check("Ausdrückliche Ausnahme gilt wiederholt im exakt selben Endpunkt", grants.Evaluate(first, errors, flags, Approve, default) &&
            grants.Evaluate(first, errors, flags, Approve, default) && promptCount == 1);
        Check("Sitzungsausnahme gilt nicht für anderes Konto, Host, Port, Protokoll, TLS-Modus oder Zertifikat",
            new[] { first with { Account = "anderes-konto" }, first with { Host = "smtp.example.invalid" }, first with { Port = 587 },
                first with { Smtp = true }, first with { Encryption = MailEncryption.StartTls }, first with { Sha256 = new string('B', 64) } }
            .All(value => !grants.Evaluate(value, errors, flags, () => false, default)));
        Check("Neuer Prozesszustand hat keine vorherige Freigabe", !new SessionCertificateGrants().Evaluate(first, errors, flags, () => false, default));
        Check("Widerruf, Signaturfehler, unvollständige Kette und Namensfehler bleiben trotz bestehender Ausnahme blockiert",
            !grants.Evaluate(first, errors, [.. flags, X509ChainStatusFlags.Revoked], Approve, default) &&
            !grants.Evaluate(first, errors, [.. flags, X509ChainStatusFlags.NotSignatureValid], Approve, default) &&
            !grants.Evaluate(first, errors, [.. flags, X509ChainStatusFlags.PartialChain], Approve, default) &&
            !grants.Evaluate(first, errors | SslPolicyErrors.RemoteCertificateNameMismatch, flags, Approve, default) && promptCount == 1);
        using var cancellation = new CancellationTokenSource();
        var second = first with { Port = 3993 };
        Check("Abbruch während der Freigabe hinterlässt keine Ausnahme", !grants.Evaluate(second, errors, flags, () => { cancellation.Cancel(); return true; }, cancellation.Token) &&
            !grants.Evaluate(second, errors, flags, () => false, default));

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-4), DateTimeOffset.UtcNow.AddDays(-1));
        var report = TlsSecurityStatusStore.Observe("synthetisch", "IMAP", "localhost", 993, expired, null, SslPolicyErrors.None);
        Check("Gültigkeitsprüfung weist selbst bei fehlenden Kettenhinweisen ein abgelaufenes Zertifikat ab", !report.Accepted &&
            !report.SuspensionExceptionEligible && report.ChainErrors.Any(text => text.Contains("NotTimeValid")));

        using var valid = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var serverCert = X509CertificateLoader.LoadPkcs12(valid.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var credentials = new ProbeCredentials();
        var service = new MailService(credentials);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = ObserveSmtpAsync(listener, serverCert, deadline.Token);
            var outcome = await service.CheckAccountEndpointAsync(new AccountConfig { SmtpHost = "localhost", SmtpPort = port }, true, null, deadline.Token);
            var commands = await server;
            Check("Echter SMTP-STARTTLS-Aufbau blockiert ein nicht vertrauenswürdiges Zertifikat",
                outcome is { Dns: true, Reached: true, Tls: false, Certificate: false, Authenticated: null, CertificateDetails: not null } &&
                commands.Any(command => command.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)));
            Check("Bei gesperrtem SMTP-Zertifikat werden weder Windows-Zugangsdaten gelesen noch AUTH-Daten übertragen", credentials.Reads == 0 &&
                commands.All(command => !command.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase)) && outcome.Detail.Contains("Anmeldung wurde nicht versucht"));
            var cached = service.LastSmtpCheck(outcome.CertificateDetails!.AccountId);
            Check("Auch die SMTP-Kurzdiagnose hält die blockierte Anmeldung als ungeprüft fest", cached is { TlsConnected: false, Authenticated: null });
        }
        finally { listener.Stop(); }
        Console.WriteLine($"{passed}/{count} zusätzliche TLS-Prüfungen bestanden.");
        return count - passed;

        void Check(string name, bool result)
        {
            count++;
            if (result) passed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {name}");
        }
    }

    private static async Task<List<string>> ObserveSmtpAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        await using var raw = client.GetStream();
        using var reader = new StreamReader(raw, leaveOpen: true);
        using var writer = new StreamWriter(raw, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        var commands = new List<string>();
        await writer.WriteLineAsync("220 localhost SMTP bereit");
        if (await reader.ReadLineAsync(token) is not { } greeting) return commands;
        commands.Add(greeting);
        await writer.WriteLineAsync("250-localhost");
        await writer.WriteLineAsync("250 STARTTLS");
        if (await reader.ReadLineAsync(token) is not { } startTls) return commands;
        commands.Add(startTls);
        await writer.WriteLineAsync("220 TLS bereit");
        await using var tls = new SslStream(raw, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            using var encrypted = new StreamReader(tls);
            if (await encrypted.ReadLineAsync(token) is { } afterHandshake) commands.Add(afterHandshake);
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
        return commands;
    }

    private sealed class ProbeCredentials : ICredentialStore
    {
        internal int Reads;
        public string Read(string key) { Reads++; throw new InvalidOperationException("Synthetischer Zugang wurde nicht erwartet."); }
        public void Delete(string key) => throw new InvalidOperationException();
        public void Save(string key, string username, string password) => throw new InvalidOperationException();
    }
}

