// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static AccountChecks;

internal static class SessionTlsChecks
{
    internal static int Run()
    {
        var account = new AccountConfig
        {
            ImapHost = "imap.example.invalid", SmtpHost = "imap.example.invalid", SmtpPort = 993, SmtpSecurity = MailEncryption.Tls
        };
        var session = new SessionTlsApprovals();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=imap.example.invalid", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var valid = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-1));
        using var trustedOnlyHere = new X509Chain();
        trustedOnlyHere.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        trustedOnlyHere.ChainPolicy.CustomTrustStore.Add(valid);
        trustedOnlyHere.ChainPolicy.DisableCertificateDownloads = true;
        // Der getrennte Prüfanker bleibt ausschließlich im Speicher. Sperrfehler werden unten als Betriebssystembefunde simuliert.
        trustedOnlyHere.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        trustedOnlyHere.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        Check("Synthetische gültige Kette im getrennten Kettenprüfer", trustedOnlyHere.Build(valid));
        var accepted = TlsSecurityStatusStore.Observe(account.Id, "IMAP", account.ImapHost, 993, valid, trustedOnlyHere, SslPolicyErrors.None);
        Check("Gültiges Zertifikat braucht keine Sitzungsausnahme", session.Apply(account, false, accepted, default) is { Accepted: true, TemporaryException: false } &&
            !SessionTlsApprovals.CanConfirm(accepted));

        var unknown = accepted with
        {
            Accepted = false,
            Encryption = MailEncryption.Tls,
            PolicyErrors = SslPolicyErrors.RemoteCertificateChainErrors,
            StatusFlags = [X509ChainStatusFlags.RevocationStatusUnknown],
            SuspensionExceptionEligible = true,
            RevocationResult = "Widerrufsstatus unbekannt (RevocationStatusUnknown)"
        };
        Check("Unbekannter Sperrstatus bleibt ohne Zustimmung gesperrt",
            SessionTlsApprovals.CanConfirm(unknown) && !session.Apply(account, false, unknown, default).Accepted);
        Check("Explizite Zustimmung gilt für denselben Endpunkt", session.Confirm(account, false, unknown, default) &&
            session.Apply(account, false, unknown, default) is { Accepted: true, TemporaryException: true });
        var reconnects = Enumerable.Range(1, 10).Select(index => session.Apply(account.Copy(), false,
            unknown with { LastCertificateCheck = unknown.LastCertificateCheck.AddSeconds(index) }, default)).ToArray();
        Check("Zehn neue Zertifikatsprüfungen desselben Endpunkts verwenden die einmalige Zustimmung",
            reconnects.All(result => result is { Accepted: true, TemporaryException: true }) &&
            reconnects.Select(result => result.Sha256Fingerprint).Distinct().Single() == unknown.Sha256Fingerprint);
        var offline = unknown with { StatusFlags = [X509ChainStatusFlags.OfflineRevocation], RevocationResult = "Sperrdienst nicht erreichbar" };
        Check("OfflineRevocation erlaubt eine ausdrückliche endpunktgebundene Zustimmung", SessionTlsApprovals.CanConfirm(offline) &&
            session.Apply(account, false, offline, default) is { Accepted: true, TemporaryException: true });

        foreach (var flag in new[] { X509ChainStatusFlags.Revoked, X509ChainStatusFlags.NotTimeValid, X509ChainStatusFlags.UntrustedRoot,
                     X509ChainStatusFlags.PartialChain, X509ChainStatusFlags.NotSignatureValid, X509ChainStatusFlags.ExplicitDistrust })
        {
            var hardFailure = unknown with { StatusFlags = [X509ChainStatusFlags.RevocationStatusUnknown | flag] };
            Check($"Zusätzlicher Kettenfehler {flag} bleibt trotz erteilter Ausnahme gesperrt",
                !session.Confirm(account, false, hardFailure, default) && !session.Apply(account, false, hardFailure, default).Accepted);
        }
        var actualExpired = TlsSecurityStatusStore.Observe(account.Id, "IMAP", account.ImapHost, 993, expired, null, SslPolicyErrors.None);
        Check("Tatsächlich abgelaufenes Zertifikat ohne Kettenfehlerangabe bleibt gesperrt",
            !actualExpired.Accepted && actualExpired.StatusFlags.Contains(X509ChainStatusFlags.NotTimeValid));
        var wrongName = unknown with { PolicyErrors = unknown.PolicyErrors | SslPolicyErrors.RemoteCertificateNameMismatch };
        Check("Falscher Servername bleibt trotz Zustimmung gesperrt", !session.Apply(account, false, wrongName, default).Accepted);
        var replacement = unknown with { Sha256Fingerprint = new string('A', 64) };
        Check("Geänderter SHA-256-Fingerabdruck benötigt eigene Zustimmung", !session.Apply(account, false, replacement, default).Accepted);
        Check("Eine neue Sitzung übernimmt keine frühere Zustimmung", !new SessionTlsApprovals().Apply(account, false, unknown, default).Accepted);

        var changed = account.Copy();
        changed.ImapHost = "neu.example.invalid";
        Check("Anderer Server bleibt gesperrt", !session.Apply(changed, false, unknown with { Host = changed.ImapHost }, default).Accepted);
        changed = account.Copy();
        changed.ImapPort = 143;
        Check("Anderer Port bleibt gesperrt", !session.Apply(changed, false, unknown with { Port = 143 }, default).Accepted);
        changed = account.Copy();
        changed.ImapSecurity = MailEncryption.StartTls;
        Check("Anderes TLS-Verfahren bleibt gesperrt", !session.Confirm(changed, false, unknown, default) &&
            !session.Apply(changed, false, unknown with { Encryption = changed.ImapSecurity }, default).Accepted);
        Check("Anderes Protokoll bleibt gesperrt", !session.Apply(account, true, unknown with { Protocol = "SMTP" }, default).Accepted);
        changed = account.Copy();
        changed.Id = Guid.NewGuid().ToString("N");
        Check("Anderes Konto bleibt gesperrt", !session.Apply(changed, false, unknown with { AccountId = changed.Id }, default).Accepted);
        Check("Abbruch verhindert Zustimmung und Anwendung", !session.Confirm(account, false, unknown, new(canceled: true)) &&
            !session.Apply(account, false, unknown, new(canceled: true)).Accepted);

        var inspection = TlsSecurityStatusStore.DescribeInspectionAssessment(["CN=AVG Web/Mail Shield Root"]);
        var interceptedFailure = unknown with
        {
            InspectionAssessment = inspection, StatusFlags = [X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.OfflineRevocation]
        };
        Check("Simulierte AVG-Inspektion bleibt Hinweis und repariert keine Kette",
            interceptedFailure.InspectionSuspected && !session.Apply(account, false, interceptedFailure, default).Accepted);
        CheckHandshakeAsync(account, unknown, replacement, interceptedFailure).GetAwaiter().GetResult();
        return 0;
    }

    private static async Task CheckHandshakeAsync(AccountConfig account, TlsEndpointSecurityState unknown,
        TlsEndpointSecurityState replacement, TlsEndpointSecurityState incomplete)
    {
        var session = new SessionTlsApprovals();
        var prompts = 0;
        async Task<bool> Approve(TlsEndpointSecurityState state, CancellationToken token)
        {
            Interlocked.Increment(ref prompts);
            await Task.Delay(20, token);
            return true;
        }
        Check("Hintergrundverbindung erzeugt keine Zustimmung",
            !(await session.DecideAsync(account, false, unknown, null, default)).Accepted);
        var two = await Task.WhenAll(
            session.DecideAsync(account, false, unknown, Approve, default),
            session.DecideAsync(account, false, unknown, Approve, default));
        Check("Zustimmung setzt laufende TLS-Entscheidung fort und wird bei paralleler identischer Prüfung nur einmal eingeholt",
            two.All(state => state.Accepted && state.TemporaryException) && prompts == 1);
        for (var attempt = 0; attempt < 10; attempt++)
            Check($"Wiederholte TLS-Entscheidung {attempt + 1} verwendet genau die bestehende Zustimmung",
                (await session.DecideAsync(account, false, unknown, Approve, default)).TemporaryException && prompts == 1);
        Check("Abweichende Kettenfehler werden ohne Dialog blockiert",
            !(await session.DecideAsync(account, false, incomplete, Approve, default)).Accepted && prompts == 1);
        Check("Geänderter Fingerabdruck bleibt nach Ablehnung gesperrt",
            !(await session.DecideAsync(account, false, replacement, (_, _) => Task.FromResult(false), default)).Accepted &&
            !session.Apply(account, false, replacement, default).Accepted);
        using var cancelled = new CancellationTokenSource();
        var interrupted = await session.DecideAsync(account, false, replacement, (_, _) =>
        {
            cancelled.Cancel();
            return Task.FromResult(true);
        }, cancelled.Token);
        Check("Nach Abbruch der Zertifikatsprüfung wird die Zustimmung verworfen",
            !interrupted.Accepted && !session.Apply(account, false, replacement, default).Accepted);
        Check("Eine neue Sitzung muss erneut aktiv zustimmen",
            !(await new SessionTlsApprovals().DecideAsync(account, false, unknown, null, default)).Accepted);
    }
}
