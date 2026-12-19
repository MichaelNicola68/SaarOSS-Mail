// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Models;

public sealed record ConnectionCheck(bool? Dns, bool? Reached, bool? Tls, bool? Certificate, bool? Authenticated,
    string Detail, DateTimeOffset Tested, bool OAuth = false)
{
    public TlsEndpointSecurityState? CertificateDetails { get; init; }
    public string Phase { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
    public bool ProtocolUnsupported { get; init; }
    public bool TemporaryCertificateApproval => CertificateDetails?.TemporaryException == true;

    public string Summary(string protocol)
    {
        static string Status(bool? value) => value switch { true => "bestätigt", false => "fehlgeschlagen", _ => "ungeprüft" };
        return $"{protocol} · DNS: {Status(Dns)} · Server: {Status(Reached)} · TLS: {Status(Tls)} · " +
            $"Zertifikat: {(TemporaryCertificateApproval ? "Sitzungsausnahme · Sperrstatus ungeklärt" : Status(Certificate))} · Anmeldung: {Status(Authenticated)}" +
            (OAuth ? " (OAuth 2.0)" : "") + "\n" + Detail;
    }
}

