// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class TlsSecurityStatusStore
{
    private static readonly ConcurrentDictionary<string, TlsEndpointSecurityState> States = new(StringComparer.OrdinalIgnoreCase);

    public static TlsEndpointSecurityState Observe(string accountId, string protocol, string host, int port,
        X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var elements = chain?.ChainElements.Cast<X509ChainElement>().ToArray() ?? [];
        var flags = (chain?.ChainStatus.Select(item => item.Status) ?? [])
            .Concat(elements.SelectMany(element => element.ChainElementStatus.Select(item => item.Status))).Distinct().ToArray();
        var chainSubjects = elements.Select(element => SafeName(element.Certificate.Subject))
            .Concat(certificate is null ? [] : new[] { SafeName(certificate.Subject), SafeName(certificate.Issuer) })
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        var certificates = elements.Take(16).Select((element, index) =>
            $"{index + 1}. {SafeName(element.Certificate.Subject)}\n   Aussteller: {SafeName(element.Certificate.Issuer)}\n" +
            $"   SHA-256: {element.Certificate.GetCertHashString(HashAlgorithmName.SHA256)}\n   " +
            string.Join(" · ", FlagDetails(element.ChainElementStatus.Select(status => status.Status)).DefaultIfEmpty("Kein Fehler für diesen Ketteneintrag gemeldet")))
            .ToArray();
        var subject = "Kein Serverzertifikat verfügbar";
        var issuer = "Nicht verfügbar";
        var from = "Nicht verfügbar";
        var until = "Nicht verfügbar";
        var fingerprint = "";
        if (certificate is not null)
        {
            try
            {
                using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                subject = SafeName(copy.Subject);
                issuer = SafeName(copy.Issuer);
                fingerprint = copy.GetCertHashString(HashAlgorithmName.SHA256);
                from = copy.NotBefore.ToString("dd.MM.yyyy HH:mm:ss zzz");
                until = copy.NotAfter.ToString("dd.MM.yyyy HH:mm:ss zzz");
                var now = DateTime.UtcNow;
                if (now < copy.NotBefore.ToUniversalTime() || now > copy.NotAfter.ToUniversalTime())
                    flags = [.. flags, X509ChainStatusFlags.NotTimeValid];
            }
            catch (CryptographicException) { flags = [.. flags, X509ChainStatusFlags.InvalidExtension]; }
        }
        if (certificate is null) errors |= SslPolicyErrors.RemoteCertificateNotAvailable;
        if (flags.Any(flag => flag != X509ChainStatusFlags.NoError)) errors |= SslPolicyErrors.RemoteCertificateChainErrors;
        var accepted = errors == SslPolicyErrors.None && fingerprint.Length > 0;
        var eligible = fingerprint.Length > 0 && IsRevocationOnlyError(errors, flags);
        return new(accountId, protocol, host, port, DateTimeOffset.UtcNow, certificate is not null, accepted, false, null,
            subject, issuer, from, until, fingerprint, RevocationText(flags, accepted), accepted ? "Zertifikat akzeptiert" : ValidationText(errors, flags),
            chainSubjects, DescribeInspectionAssessment(chainSubjects))
        {
            PolicyErrors = errors, StatusFlags = flags, SuspensionExceptionEligible = eligible,
            ChainEndSha256 = elements.Length > 1 ? elements[^1].Certificate.GetCertHashString(HashAlgorithmName.SHA256) : null,
            ChainErrors = PolicyDetails(errors, flags), ChainDetails = certificates, ObservedChainLength = elements.Length
        };
    }

    public static bool IsRevocationOnlyError(SslPolicyErrors errors, IEnumerable<X509ChainStatusFlags> statuses)
    {
        const X509ChainStatusFlags allowed = X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
        var combined = statuses.Aggregate(X509ChainStatusFlags.NoError, (current, status) => current | status);
        return errors == SslPolicyErrors.RemoteCertificateChainErrors && (combined & allowed) != 0 && (combined & ~allowed) == 0;
    }

    public static void Record(TlsEndpointSecurityState state) => States[Key(state.AccountId, state.Protocol)] = state;

    public static void Begin(string accountId, string protocol) => States.TryRemove(Key(accountId, protocol), out _);

    public static TlsEndpointSecurityState? Get(string accountId, string protocol) =>
        States.TryGetValue(Key(accountId, protocol), out var state) ? state : null;

    public static void Forget(string accountId)
    {
        Begin(accountId, "IMAP");
        Begin(accountId, "SMTP");
    }

    private static string Key(string accountId, string protocol) => accountId + "/" + protocol;

    public static string DescribeInspectionAssessment(IEnumerable<string> chainSubjects)
    {
        var marker = chainSubjects.FirstOrDefault(subject => subject.Contains("AVG Web/Mail Shield", StringComparison.OrdinalIgnoreCase));
        return marker is null
            ? "Kein bekannter AVG-Web-/Mail-Shield-Namenshinweis in der sichtbaren Zertifikatskette. Das schließt eine lokale TLS-Inspektion nicht aus."
            : $"Hinweis auf mögliche lokale TLS-Inspektion: In der Zertifikatskette steht „{marker}“. Der Name allein beweist weder Herkunft noch Vertrauenswürdigkeit. Das Vorhandensein dieses Namens führt zu keiner automatischen Freigabe.";
    }

    private static string SafeName(string name) => new(name.Select(character => char.IsControl(character) ||
        char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format ? ' ' : character).Take(500).ToArray());

    public static string ValidationText(SslPolicyErrors errors, X509ChainStatusFlags[] status) =>
        "Blockiert: " + string.Join(" · ", PolicyDetails(errors, status).DefaultIfEmpty("Zertifikatsprüfung fehlgeschlagen"));

    private static string[] PolicyDetails(SslPolicyErrors errors, X509ChainStatusFlags[] status)
    {
        var reasons = new List<string>();
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) reasons.Add("Serverzertifikat fehlt");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) reasons.Add("Servername passt nicht zum Zertifikat");
        reasons.AddRange(FlagDetails(status));
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) && reasons.Count == 0)
            reasons.Add("Das Betriebssystem hat die Kette abgelehnt und keinen einzelnen Kettenfehler gemeldet");
        return reasons.ToArray();
    }

    private static string RevocationText(X509ChainStatusFlags[] values, bool accepted)
    {
        var combined = values.Aggregate(X509ChainStatusFlags.NoError, (current, item) => current | item);
        if (combined.HasFlag(X509ChainStatusFlags.Revoked)) return "Widerrufen. Verbindung gesperrt.";
        var issues = combined & (X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown);
        return issues != 0 ? string.Join(" · ", FlagDetails([issues])) :
            accepted ? "Bei der Zertifikatsprüfung wurde kein Sperrfehler gemeldet." : "Der Sperrstatus ist aus diesem Ergebnis nicht ableitbar.";
    }

    private static IEnumerable<string> FlagDetails(IEnumerable<X509ChainStatusFlags> statuses)
    {
        var combined = statuses.Aggregate(X509ChainStatusFlags.NoError, (current, flag) => current | flag);
        foreach (var flag in Enum.GetValues<X509ChainStatusFlags>())
        {
            if (flag == 0 || !combined.HasFlag(flag)) continue;
            yield return flag switch
            {
                X509ChainStatusFlags.OfflineRevocation => "Sperrinformationen nicht erreichbar oder offline (OfflineRevocation)",
                X509ChainStatusFlags.RevocationStatusUnknown => "Widerrufsstatus unbekannt (RevocationStatusUnknown)",
                X509ChainStatusFlags.Revoked => "Zertifikat widerrufen (Revoked)",
                X509ChainStatusFlags.NotTimeValid => "Zertifikat abgelaufen oder noch nicht gültig (NotTimeValid)",
                X509ChainStatusFlags.NotTimeNested => "Gültigkeitszeiten der Kette passen nicht zusammen (NotTimeNested)",
                X509ChainStatusFlags.UntrustedRoot => "Stammzertifikat nicht vertrauenswürdig (UntrustedRoot)",
                X509ChainStatusFlags.PartialChain => "Zertifikatskette unvollständig (PartialChain)",
                X509ChainStatusFlags.NotSignatureValid => "Zertifikatssignatur ungültig (NotSignatureValid)",
                X509ChainStatusFlags.NotValidForUsage => "Zertifikat für diesen Zweck ungeeignet (NotValidForUsage)",
                X509ChainStatusFlags.InvalidBasicConstraints => "Ausstellerbeschränkungen ungültig (InvalidBasicConstraints)",
                X509ChainStatusFlags.ExplicitDistrust => "Zertifikat ausdrücklich als nicht vertrauenswürdig eingerichtet (ExplicitDistrust)",
                X509ChainStatusFlags.HasWeakSignature => "Unsichere Zertifikatssignatur (HasWeakSignature)",
                X509ChainStatusFlags.InvalidExtension => "Ungültige Zertifikatserweiterung oder nicht lesbares Zertifikat (InvalidExtension)",
                _ => $"Weitere Kettenfehler ({flag})"
            };
            combined &= ~flag;
        }
        if (combined != 0) yield return $"Kettenfehler mit unbekannter Kennung ({(uint)combined:X8})";
    }
}

