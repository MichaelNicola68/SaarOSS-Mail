// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace SaarOSS.Mail.Models;

public sealed record TlsEndpointSecurityState(
    string AccountId,
    string Protocol,
    string Host,
    int Port,
    DateTimeOffset LastCertificateCheck,
    bool CertificatePresent,
    bool Accepted,
    bool TemporaryException,
    DateTimeOffset? LastSuccessfulTlsConnection,
    string Subject,
    string Issuer,
    string ValidFrom,
    string ValidUntil,
    string Sha256Fingerprint,
    string RevocationResult,
    string ValidationResult,
    string[] CertificateChainSubjects,
    string InspectionAssessment)
{
    public SslPolicyErrors PolicyErrors { get; init; }
    public X509ChainStatusFlags[] StatusFlags { get; init; } = [];
    public string[] ChainErrors { get; init; } = [];
    public string[] ChainDetails { get; init; } = [];
    public bool SuspensionExceptionEligible { get; init; }
    public MailEncryption? Encryption { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ChainEndSha256 { get; init; }
    public int ObservedChainLength { get; init; }
    public bool? LeafCrlDistributionPoints { get; init; }
    public bool? LeafOcspResponder { get; init; }
    public bool InspectionSuspected => InspectionAssessment.StartsWith("Hinweis auf mögliche lokale TLS-Inspektion", StringComparison.OrdinalIgnoreCase);
}
