// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class ProviderTlsProbe
{
    internal static async Task<int> CompareAsync()
    {
        OfflineNetwork.SetOffline(false);
        var credentials = new NoCredentials();
        var wpf = new MailService(credentials);
        var avalonia = new ReadOnlyMailTransport(credentials);
        foreach (var provider in MailProviderCatalog.Providers.Where(item => item.Name is "GMX" or "WEB.DE"))
        {
            foreach (var (smtp, alternative) in new[] { (false, false), (false, true), (true, false) })
            {
                var account = new AccountConfig { Email = "tls-pruefung@example.invalid" };
                provider.Apply(account);
                if (alternative) { account.ImapPort = 143; account.ImapSecurity = MailEncryption.StartTls; }
                var host = smtp ? account.SmtpHost : account.ImapHost;
                var port = smtp ? account.SmtpPort : account.ImapPort;
                var protocol = smtp ? "SMTP" : "IMAP";
                for (var round = 1; round <= 2; round++)
                {
                    var first = await wpf.ProbeAccountTlsAsync(account, smtp, CancellationToken.None);
                    var second = await avalonia.CheckAsync(account, smtp, null, CancellationToken.None);
                    if (first.Authenticated is not null || second.Authenticated is not null)
                        throw new InvalidOperationException("Eine TLS-Diagnose hat unerwartet einen Anmeldestatus gemeldet.");
                    Console.WriteLine($"\n{provider.Name} · {host}:{port} · Messpaar {round}");
                    Display("WPF", first);
                    Display("Avalonia", second);
                    if (first.CertificateDetails is { } wpfCertificate && second.CertificateDetails is { } avaloniaCertificate)
                        Console.WriteLine($"Vergleich · Fingerabdruck gleich: {wpfCertificate.Sha256Fingerprint == avaloniaCertificate.Sha256Fingerprint} · Kettenstatus gleich: {wpfCertificate.StatusFlags.ToHashSet().SetEquals(avaloniaCertificate.StatusFlags)}");
                }

                void Display(string label, ConnectionCheck report)
                {
                    Console.WriteLine($"{label} · {report.Summary(protocol)} · {report.Phase}");
                    if (report.CertificateDetails is not { } cert) return;
                    Console.WriteLine($"  Endzertifikat {cert.Sha256Fingerprint} · {cert.Issuer}");
                    Console.WriteLine("  " + cert.ValidationResult);
                    foreach (var detail in cert.ChainDetails) Console.WriteLine(detail);
                }
            }
        }
        if (credentials.Reads != 0) throw new InvalidOperationException("Die TLS-Diagnose hat den Zugangsspeicher aufgerufen.");
        Console.WriteLine("\nBESTANDEN · Keine Zugangsdaten gelesen, keine Anmeldung versucht.");
        return 0;
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public int Reads { get; private set; }
        public string Read(string accountId)
        {
            Reads++;
            throw new InvalidOperationException("Die TLS-Diagnose darf keine Zugangsdaten lesen.");
        }
        public void Delete(string accountId) => throw new InvalidOperationException();
        public void Save(string accountId, string username, string password) => throw new InvalidOperationException();
    }

    internal static async Task<int> RunAsync()
    {
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            foreach (var storeName in new[] { StoreName.Root, StoreName.CertificateAuthority, StoreName.Disallowed })
            {
                try
                {
                    using var store = new X509Store(storeName, location);
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    var candidates = store.Certificates.Where(certificate => certificate.Subject.Contains("AVG", StringComparison.OrdinalIgnoreCase)).ToArray();
                    Console.WriteLine($"{location}/{storeName}: {candidates.Length} Zertifikate mit AVG im Namen");
                    foreach (var candidate in candidates)
                        Console.WriteLine($"  {candidate.Subject} · SHA-256 {candidate.GetCertHashString(HashAlgorithmName.SHA256)} · bis {candidate.NotAfter:O}");
                }
                catch (CryptographicException) { Console.WriteLine($"{location}/{storeName}: Speicher nicht lesbar oder nicht vorhanden."); }
            }
        }
        var service = new MailService();
        var endpoints = from profile in MailProviderCatalog.Providers
                        where profile.Name is "GMX" or "WEB.DE"
                        from smtp in new[] { false, true }
                        select (profile, smtp);
        var expanded = endpoints.SelectMany(item => item.smtp ? new[] { (item.profile, Smtp: true, Alternative: false) } :
            new[] { (item.profile, Smtp: false, Alternative: false), (item.profile, Smtp: false, Alternative: true) });
        var results = await Task.WhenAll(expanded.Select(async item =>
        {
            var account = new AccountConfig { Email = "tls-pruefung@example.invalid" };
            item.profile.Apply(account);
            if (item.Alternative) { account.ImapPort = 143; account.ImapSecurity = MailEncryption.StartTls; }
            var outcome = await service.ProbeAccountTlsAsync(account, item.Smtp, CancellationToken.None);
            return (item.profile.Name, item.Smtp, Outcome: outcome, Host: item.Smtp ? account.SmtpHost : account.ImapHost,
                Port: item.Smtp ? account.SmtpPort : account.ImapPort);
        }));
        foreach (var result in results)
        {
            Console.WriteLine($"\n{result.Name} · {result.Host}:{result.Port} · {result.Outcome.Summary(result.Smtp ? "SMTP" : "IMAP")}\nPhase: {result.Outcome.Phase} · Dauer: {result.Outcome.Elapsed.TotalSeconds:0.0} s");
            if (result.Outcome.CertificateDetails is not { } certificate) continue;
            Console.WriteLine($"Aussteller: {certificate.Issuer}");
            Console.WriteLine($"Gültigkeit: {certificate.ValidFrom} bis {certificate.ValidUntil}");
            Console.WriteLine($"Sperrstatus: {certificate.RevocationResult}\n{certificate.InspectionAssessment}");
            foreach (var detail in certificate.ChainDetails) Console.WriteLine(detail);
        }
        return results.Any(result => result.Outcome.Authenticated is not null) ? 1 : 0;
    }
}

