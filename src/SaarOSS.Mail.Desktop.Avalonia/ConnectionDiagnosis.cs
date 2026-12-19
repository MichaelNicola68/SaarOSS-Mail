// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal static class ConnectionDiagnosis
{
    internal static string Describe(ConnectionCheck? result, bool smtp)
    {
        if (result is null) return "Noch ungeprüft.";
        var protocol = smtp ? "SMTP" : "IMAP";
        var text = result.Summary(protocol) + $"\nPhase: {result.Phase} · Dauer: {result.Elapsed.TotalSeconds:F1} s";
        if (result.CertificateDetails is not { } state)
            return text + "\nServername, Kette und Sperrstatus: ungeprüft.\n\nPrüfe Serveradresse, Port und erforderliches TLS-Verfahren.";
        var name = !state.CertificatePresent ? "ungeprüft" :
            state.PolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "passt nicht" : "kein Namensfehler gemeldet";
        var time = state.CertificatePresent && state.ValidFrom != "Nicht verfügbar" ?
            HasStatus(state, X509ChainStatusFlags.NotTimeValid) ? "Zeitfehler gemeldet" : "bei der Prüfung im Gültigkeitszeitraum" :
            "ungeprüft";
        var chain = ChainStatus(state);
        var chainEntries = state.ChainDetails.Length == 0 ? "Keine Ketteneinträge verfügbar." : string.Join("\n\n", state.ChainDetails);
        if (state.ObservedChainLength > state.ChainDetails.Length)
            chainEntries += $"\nWeitere Ketteneinträge ausgeblendet: {state.ObservedChainLength - state.ChainDetails.Length}.";
        var hint = ArchiveWindow.InspectionHint(state);
        return $"{text}\n\nServer: {state.Host}:{state.Port}\nServername: {name}\nInhaber: {state.Subject}\nAussteller: {state.Issuer}\n" +
            $"Gültigkeit: {time} · {state.ValidFrom} bis {state.ValidUntil}\nSHA-256: {state.Sha256Fingerprint}\n" +
            $"Kettenprüfung: {chain}\nKettenfehler: {string.Join(" · ", state.ChainErrors.DefaultIfEmpty("keine gemeldet"))}\n" +
            $"Sperrstatus: {state.RevocationResult}\n{RevocationSources(state)}\n" +
            (hint.Length > 0 ? hint + "\n" : "") + "\n" +
            $"Zertifikatskette des Betriebssystems\n{chainEntries}\n\n{NextSteps(state, smtp)}";
    }

    // Nur feste Bezeichnungen, boolesche Angaben und Enum-Werte verwenden.
    // Freitext, Adressen, Fingerabdrücke und Zeitstempel bleiben im lokalen Detailfenster.
    internal static string Anonymized(ConnectionCheck? imap, ConnectionCheck? smtp,
        TlsEndpointSecurityState? previousImap = null, TlsEndpointSecurityState? previousSmtp = null) =>
        $"SaarOSS Mail Avalonia {Program.Version} · Anonymisierte Verbindungsdiagnose\n" +
        "Kontodaten, Servernamen und Zertifikatsidentitäten sind ausgeblendet.\n\n" +
        AnonymizedEndpoint(imap, "IMAP", previousImap) + "\n\n" + AnonymizedEndpoint(smtp, "SMTP", previousSmtp);

    private static string AnonymizedEndpoint(ConnectionCheck? result, string protocol, TlsEndpointSecurityState? saved)
    {
        if (result is null && saved is null) return protocol + " · Ungeprüft";
        static string Status(bool? value) => value switch { true => "bestätigt", false => "fehlgeschlagen", _ => "ungeprüft" };
        var state = result is null ? saved : result.CertificateDetails;
        if (state is not null && state.Protocol != protocol) return protocol + " · Ungeprüft";
        var certificate = state?.TemporaryException == true ? "Sitzungsausnahme (Sperrstatus ungeklärt)" :
            Status(result is null ? state?.Accepted : result.Certificate);
        var summary = result is null
            ? $"{protocol} · Letzter Zertifikatsbefund der Sitzung · Zertifikat: {certificate}\nTLS und Anmeldung wurden für diesen Bericht nicht erneut geprüft."
            : $"{protocol} · DNS: {Status(result.Dns)} · Server: {Status(result.Reached)} · TLS: {Status(result.Tls)} · " +
              $"Zertifikat: {certificate} · Anmeldung: {Status(result.Authenticated)}";
        if (result?.ProtocolUnsupported == true) summary += "\nErforderliches STARTTLS fehlt.";
        else if (state is null && result is { Reached: true, Tls: false }) summary += "\nTLS-Aufbau vor der Zertifikatsprüfung beendet.";
        if (state is null) return summary;
        var flags = state.StatusFlags.Where(flag => flag != X509ChainStatusFlags.NoError).Distinct().ToArray();
        return $"{summary}\nSitzungsausnahme: {(state.TemporaryException ? "verwendet" : "keine")}\n" +
            $"Richtlinienstatus: {state.PolicyErrors}\nKettenstatus: {(flags.Length == 0 ? "kein Fehler gemeldet" : string.Join(" · ", flags))}\n" +
            $"Anzeichen für lokale TLS-Inspektion: {(ArchiveWindow.InspectionHint(state).Length > 0 ? "Namenshinweis, Herkunft unbestätigt" : "kein bekannter Hinweis")}\n" +
            RevocationSources(state);
    }

    private static string ChainStatus(TlsEndpointSecurityState state)
    {
        if (!state.CertificatePresent || state.ObservedChainLength == 0) return "nicht vollständig beurteilbar";
        if (HasStatus(state, X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.ExplicitDistrust))
            return "unvollständig oder vom Betriebssystem als nicht vertrauenswürdig bewertet";
        if (TlsSecurityStatusStore.IsRevocationOnlyError(state.PolicyErrors, state.StatusFlags))
            return "kein weiterer Kettenfehler gemeldet · Sperrstatus ungeklärt";
        return state.PolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)
            ? "vom Betriebssystem abgelehnt" : "kein Kettenfehler gemeldet";
    }

    private static bool HasStatus(TlsEndpointSecurityState state, X509ChainStatusFlags mask) =>
        state.StatusFlags.Any(flag => (flag & mask) != 0);

    internal static string RevocationSources(TlsEndpointSecurityState state)
    {
        static string Source(bool? present) => present switch { true => "vorhanden", false => "fehlt im sichtbaren Zertifikat", _ => "ungeprüft" };
        return $"Sperrhinweise im Endzertifikat · CRL: {Source(state.LeafCrlDistributionPoints)} · OCSP: {Source(state.LeafOcspResponder)}.";
    }

    private static string NextSteps(TlsEndpointSecurityState state, bool smtp)
    {
        var text = state.Accepted && !state.TemporaryException
            ? "Das Betriebssystem hat das sichtbare Zertifikat akzeptiert."
            : "Prüfe Datum und Uhrzeit, Internetverbindung sowie die offiziellen Serverdaten. Bei ungeklärtem Sperrstatus kann eine spätere Prüfung helfen.";
        var finding = ArchiveWindow.RevocationFinding(state);
        if (finding.Length > 0) text += "\n" + finding;
        if (ArchiveWindow.InspectionHint(state).Length > 0)
        {
            text += "\nLass den E-Mail-Schutz eingeschaltet. Vergleiche Port und TLS-Verfahren mit den Angaben deines Mailanbieters. Bei Bedarf kannst du dem Support den anonymisierten Bericht geben.";
            if (HasStatus(state, X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.ExplicitDistrust))
                text += "\nDie unvollständige oder abgelehnte Kette sperrt die Verbindung. Für diesen Befund gibt es keine Sitzungsausnahme.";
        }
        if (state.TemporaryException)
            text += "\nDie bestehende Zustimmung gilt bis zum Programmende für diesen Konto-Endpunkt und diesen Endzertifikat-Fingerabdruck. Bei jeder Verbindung wird erneut geprüft.";
        if (!state.Accepted && !smtp && state.Host == "imap.web.de" && state.Port == 993)
            text += "\nWEB.DE dokumentiert Port 143 als Alternative mit STARTTLS. In den erweiterten Einstellungen kannst du „IMAP 143 mit STARTTLS prüfen …“ ausdrücklich wählen.";
        return text;
    }
}
