// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Avalonia;
using Avalonia.Controls;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class Program
{
    private const string TestPassword = "Nur-Synthetisch-Alpha21";
    private const string TestAddress = "avalonia-pruef@gmx.de";

    private static int ReportCheck(string name, Func<Task<int>> run)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        try
        {
            int code = run().GetAwaiter().GetResult();
            if (code == 0) Console.WriteLine(name + "_OK");
            return code;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FEHLER | {name} | {ex.GetType().Name} | 0x{ex.HResult:X8}");
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--dauerlauf", var seconds] && seconds is ("60" or "86400"))
            return MessageWindowChecks.Run(AppearanceMode.Light, durationSeconds: int.Parse(seconds));
        if (args is ["--unterstuetzung", var supportMode]) return SupportWindowChecks.Run(Enum.Parse<AppearanceMode>(supportMode));
        if (args is ["--nachrichteneditor"]) return ComposeChecks.RunAsync().GetAwaiter().GetResult();
        if (args is ["--empfaengerfelder", var recipientsMode]) return ComposeRecipientsChecks.Run(Enum.Parse<AppearanceMode>(recipientsMode));
        if (args is ["--spaltengriff", var gripMode]) return ComposeRecipientsChecks.Run(Enum.Parse<AppearanceMode>(gripMode), testGrip: true);
        if (args is ["--visueller-editor", var surfaceMode]) return RichComposeSurfaceChecks.Run(Enum.Parse<AppearanceMode>(surfaceMode));
        if (args is ["--bildentwurf", var imageMode]) return RichComposeSurfaceChecks.Run(Enum.Parse<AppearanceMode>(imageMode), restoredDraft: true);
        if (args is ["--adressbuch", var contactMode, var contactOutput])
            return ContactWindowChecks.Run(Enum.Parse<AppearanceMode>(contactMode), contactOutput);
        if (args is ["--nachrichtenspalten", var columnOutput])
            return ContactWindowChecks.Run(AppearanceMode.Light, columnOutput, messageColumns: true);
        if (args is ["--adressbuch-daten"]) return ReportCheck("ADRESSBUCH", ContactDataChecks.RunAsync);
        if (args is ["--datenschutz-daten", var privacyOutput]) return PrivacyDataChecks.RunAsync(privacyOutput).GetAwaiter().GetResult();
        if (args is ["--anhang-speichern"]) return AttachmentSaveChecks.RunAsync().GetAwaiter().GetResult();
        if (args is ["--alpha6-daten", var alpha6Output]) return Alpha6Checks.RunAsync(alpha6Output).GetAwaiter().GetResult();
        if (args is ["--alpha6-gnupg", var gpg, var gpgOutput]) return ReportCheck("GPG", () => Alpha6Checks.GnuPgAsync(gpg, gpgOutput));
        if (args is ["--menues", var shellMode, var shellOutput])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(shellMode), shellOutput: shellOutput);
        if (args is ["--alpha6-fenster", var alpha6Mode, var alpha6Pictures])
            return Alpha6WindowChecks.Run(Enum.Parse<AppearanceMode>(alpha6Mode), alpha6Pictures);
        if (args is ["--schutzfenster", var protectionDesign])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(protectionDesign), protectionCenter: true);
        if (args is ["--adressbuch-abbruch-kind", var contactDirectory]) return ContactDataChecks.CrashChild(contactDirectory);
        if (args is ["--editorfenster", var editorMode, var editorProfile] && Guid.TryParseExact(editorProfile, "N", out var editorId))
            return ComposeWindowChecks.Run(Enum.Parse<AppearanceMode>(editorMode), editorId);
        if (args is ["--einrichtungsregeln"]) return VerifySetupPolicy();
        if (args is ["--diagnose-datenschutz"]) return VerifyAnonymization();
        if (args is ["--fenster-mit-simulation", var mode, var output])
            return SetupWindowChecks.Run(Enum.Parse<AppearanceMode>(mode), output, CreateTransport, VerifyProfile,
                transport => ((SyntheticTransport)transport).NavigationCalls);
        if (args is ["--nachrichtenoptionen", var optionDesign])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(optionDesign), preferences: true);
        if (args is [var cacheAction, var cacheId] && cacheAction is "--lokale-kopien" or "--lokale-kopien-neustart" &&
            Guid.TryParseExact(cacheId, "N", out var cacheProfile))
            return MessageWindowChecks.Run(AppearanceMode.Light, cacheProfile: cacheProfile, reopenCache: cacheAction.EndsWith("-neustart", StringComparison.Ordinal));
        if (args is ["--nachrichtenaktionen", var design])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(design));
        if (args is ["--antwortfenster", var replyDesign])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(replyDesign), replyEditor: true);
        if (args is ["--nachrichtenaktionen-erweitert", var extendedDesign])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(extendedDesign), extended: true);
        if (args is ["--nachrichtenaktionen-restpruefung", var fullDesign])
            return MessageWindowChecks.Run(Enum.Parse<AppearanceMode>(fullDesign), extended: true, full: true);
        if (args is [var navigationAction, var navigationDesign, var navigationId] &&
            navigationAction is "--ordnerfenster" or "--ordnerfenster-neustart" &&
            Guid.TryParseExact(navigationId, "N", out var navigationProfile))
            return FolderNavigationWindowChecks.Run(Enum.Parse<AppearanceMode>(navigationDesign), navigationProfile,
                reopen: navigationAction == "--ordnerfenster-neustart");
        if (args is ["--absturz-restpruefung", var oldDirectory])
            return CrashFollowupChecks.Run(oldDirectory);
        if (args is ["--absturz-kindprozess", var phase, var testProfile] &&
            Guid.TryParseExact(testProfile, "N", out var crashProfile))
            return CrashFollowupChecks.RunChild(phase, crashProfile);
        if (args is not [var action, var id] || !Guid.TryParseExact(id, "N", out var profileId)) return 2;
        if (action == "--gespeichert") return VerifyProfile(profileId);
        if (action != "--pruefprofil") return 2;
        return AppBuilder.Configure(() => new DesktopApp(profileId, CreateTransport))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);

    }

    private static int VerifySetupPolicy()
    {
        var provider = MailProviderCatalog.Detect(TestAddress)!;
        var account = AccountSetupPolicy.Defaults(provider, TestAddress);
        var refused = new ConnectionCheck(true, false, null, null, null, "Synthetische Anschlussstörung.", DateTimeOffset.UtcNow);
        var missingStartTls = refused with { Reached = true, Tls = false, ProtocolUnsupported = true };
        var certError = refused with { Reached = true, Certificate = false };
        var changed = account.Copy();
        changed.ImapHost = "anderer.example.invalid";
        var changedSmtp = account.Copy();
        changedSmtp.SmtpPort = 465;
        changedSmtp.SmtpSecurity = MailEncryption.Tls;
        var local = new (string Name, bool Passed)[]
        {
            ("GMX-Vorschlag enthält beide offiziellen Server und die vollständige Postfachadresse", account.ImapHost == "imap.gmx.net" &&
                account.SmtpHost == "mail.gmx.net" && account.ImapLogin == TestAddress && account.SmtpLogin == TestAddress),
            ("GMX und WEB.DE öffnen direkte App-Kennwort-Hilfeseiten", AccountSetupPolicy.AppPasswordHelp(provider) ==
                "https://hilfe.gmx.net/account/logindaten/app-passwort.html" &&
                AccountSetupPolicy.AppPasswordHelp(MailProviderCatalog.Detect("pruefpostfach@web.de")) ==
                "https://hilfe.web.de/account/logindaten/app-passwort.html"),
            ("Unbekannte Anbieter bekommen keine erratenen Server", AccountSetupPolicy.Defaults(null, "pruefpostfach@example.invalid").ImapHost.Length == 0),
            ("Anschlussstörung darf als IMAP-Alternative nur verpflichtendes STARTTLS vorschlagen",
                AccountSetupPolicy.Alternative(provider, account, false, refused) is (143, MailEncryption.StartTls)),
            ("Fehlendes STARTTLS am SMTP-Standardanschluss erlaubt TLS ab Beginn auf Port 465",
                AccountSetupPolicy.Alternative(provider, account, true, missingStartTls) is (465, MailEncryption.Tls)),
            ("Bei Zertifikatssperre wird keine Ausweichverbindung vorgeschlagen", AccountSetupPolicy.Alternative(provider, account, false, certError) is null),
            ("Unklassifizierter TLS-Fehler ohne sichtbares Zertifikat erzeugt keinen Vorschlag",
                AccountSetupPolicy.Alternative(provider, account, false, refused with { Reached = true, Tls = false }) is null),
            ("DNS-Störung erzeugt keinen alternativen Port", AccountSetupPolicy.Alternative(provider, account, false, refused with { Dns = false }) is null),
            ("Anderer Server erzeugt keinen Portvorschlag aus dem Anbieterprofil", AccountSetupPolicy.Alternative(provider, changed, false, refused) is null),
            ("Eine neu geprüfte SMTP-Konfiguration ändert den bestätigten IMAP-Zugang nicht", AccountSetupPolicy.SameImapLogin(account, changedSmtp)),
            ("Ausgetauschter IMAP-Server entwertet den Anmeldenachweis", !AccountSetupPolicy.SameImapLogin(account, changed))
        };
        foreach (var test in local) Console.WriteLine($"{(test.Passed ? "BESTANDEN" : "FEHLER")} · {test.Name}");
        return local.Count(test => !test.Passed);
    }

    private static int VerifyAnonymization()
    {
        const string endpoint = "imap.private-test.example.invalid";
        const string secret = "Nur-Synthetisch-Alpha22";
        var fingerprint = new string('B', 64);
        var evidence = new TlsEndpointSecurityState("private-konto-id", "IMAP", endpoint, 993, DateTimeOffset.UtcNow,
            true, false, false, null, TestAddress, "CN=private-test-ca.example.invalid", "10.12.2026", "31.12.2026",
            fingerprint, secret, secret, [secret], "Hinweis auf mögliche lokale TLS-Inspektion")
        {
            PolicyErrors = SslPolicyErrors.RemoteCertificateChainErrors,
            StatusFlags = [X509ChainStatusFlags.RevocationStatusUnknown],
            ChainDetails = [secret],
            LeafCrlDistributionPoints = false,
            LeafOcspResponder = false
        };
        var eligible = evidence with { SuspensionExceptionEligible = true, Subject = "CN=smtp.example.invalid" };
        var mismatch = eligible with { PolicyErrors = eligible.PolicyErrors | SslPolicyErrors.RemoteCertificateNameMismatch };
        if (!ArchiveWindow.CertificateSummary(eligible).Contains("Widerruf", StringComparison.OrdinalIgnoreCase) ||
            !ArchiveWindow.CertificateSummary(mismatch).Contains("gesperrt") || SessionTlsApprovals.CanConfirm(mismatch) ||
            !ArchiveWindow.CertificateSummary(eligible with { CertificatePresent = false }).Contains("Kein Serverzertifikat") ||
            !ArchiveWindow.CertificateSummary(eligible with { Accepted = true, TemporaryException = true }).Contains("Ausnahme endet"))
            throw new InvalidOperationException("Zertifikatsdiagnose oder Sperrregel fehlerhaft.");
        foreach (var (marker, brand) in new[] { ("AVG Web/Mail Shield Root", "AVG"), ("Avast Web/Mail Shield Root", "Avast"),
            ("ESET SSL Filter CA", "ESET"), ("Kaspersky Anti-Virus CA", "Kaspersky"), ("Bitdefender Personal CA", "Bitdefender") })
        {
            var sample = eligible with { Issuer = marker };
            if (!ArchiveWindow.InspectionHint(sample).Contains(brand) ||
                ArchiveWindow.TlsAdvice(sample, null, false).Status != "Blockiert")
                throw new InvalidOperationException("Herstellerhinweis oder Sperre falsch.");
        }
        byte[] sampleBytes = [1, 2, 3];
        var chainHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sampleBytes));
        var avg = eligible with { ObservedChainLength = 2, ChainEndSha256 = chainHash,
            Issuer = "OU=generated by AVG Antivirus for SSL/TLS scanning" };
        var distrusted = avg with { StatusFlags = [X509ChainStatusFlags.ExplicitDistrust] };
        if (!ArchiveWindow.InspectionHint(avg).Contains("AVG") ||
            !ArchiveWindow.MatchesChainEnd(avg, sampleBytes) ||
            ArchiveWindow.MatchesChainEnd(avg, [1, 2, 4]) ||
            ArchiveWindow.MatchesChainEnd(avg with { ObservedChainLength = 1 }, sampleBytes) ||
            ArchiveWindow.MatchesChainEnd(avg with { ChainEndSha256 = null }, sampleBytes) ||
            ArchiveWindow.MatchesChainEnd(avg, []) || ArchiveWindow.MatchesChainEnd(avg, new byte[65537]) ||
            avg.Accepted || SessionTlsApprovals.CanConfirm(distrusted) ||
            ArchiveWindow.TlsAdvice(distrusted, null, false).Status != "Blockiert")
            throw new InvalidOperationException("Kettenvergleich oder Sperrregel fehlerhaft.");
        Console.WriteLine("BESTANDEN · DER-Vergleich, fehlendes Kettenende und ausdrückliches Misstrauen.");
        var partial = eligible with { StatusFlags = [X509ChainStatusFlags.PartialChain, X509ChainStatusFlags.RevocationStatusUnknown] };
        var accepted = eligible with { Accepted = true, TemporaryException = true };
        if (ArchiveWindow.TlsAdvice(null, null, false).Status != "Ungeprüft" ||
            ArchiveWindow.TlsAdvice(accepted, null, false).Status != "Nur diese Sitzung" ||
            !ArchiveWindow.TlsAdvice(eligible, null, true).Reason.Contains("Versand") ||
            !ArchiveWindow.TlsAdvice(mismatch, null, true).Reason.Contains("Servername") ||
            !ArchiveWindow.TlsAdvice(partial, null, false).Reason.Contains("unvollständig") ||
            SessionTlsApprovals.CanConfirm(partial) ||
            ArchiveWindow.TlsAdvice(null, new ConnectionCheck(false, null, null, null, null, "", DateTimeOffset.UtcNow), false).Status != "DNS fehlgeschlagen")
            throw new InvalidOperationException("Fehler in der Diagnosezuordnung.");
        Console.WriteLine("BESTANDEN · Herstellerhinweise, getrennte Anschlüsse, Namensfehler, unvollständige Kette und DNS.");
        var noApproval = avg with { SuspensionExceptionEligible = false, Issuer = "CN=AVG Email Shield" };
        var imapAdvice = ArchiveWindow.TlsAdvice(noApproval, null, false);
        var smtpAdvice = ArchiveWindow.TlsAdvice(noApproval with { Protocol = "SMTP" }, null, true);
        var beforeCertificate = new ConnectionCheck(true, true, false, null, null, secret, DateTimeOffset.UtcNow);
        if (imapAdvice.Status != "Blockiert" || !imapAdvice.Reason.Contains("Sperrliste (CRL)") ||
            !imapAdvice.Reason.Contains("Statusdienst (OCSP)") || !imapAdvice.Reason.Contains("Abruf") ||
            !smtpAdvice.Reason.Contains("Versand") || !imapAdvice.Next.Contains("E-Mail-Schutz eingeschaltet") ||
            !ArchiveWindow.InspectionHint(noApproval).Contains("AVG") || SessionTlsApprovals.CanConfirm(noApproval) ||
            ArchiveWindow.RevocationFinding(noApproval with { LeafOcspResponder = null }).Contains("fehlen") ||
            ArchiveWindow.RevocationFinding(distrusted).Length != 0 ||
            ArchiveWindow.TlsAdvice(null, beforeCertificate, true).Status != "TLS fehlgeschlagen" ||
            ArchiveWindow.TlsAdvice(null, beforeCertificate with { ProtocolUnsupported = true }, true).Status != "TLS fehlt" ||
            !ConnectionDiagnosis.Anonymized(null, beforeCertificate).Contains("TLS-Aufbau vor der Zertifikatsprüfung beendet") ||
            ConnectionDiagnosis.Anonymized(null, beforeCertificate).Contains(secret))
            throw new InvalidOperationException("Sperrstatus, lokale Mailprüfung oder TLS-Aufbau wurde falsch eingeordnet.");
        Console.WriteLine("BESTANDEN · AVG-Namenshinweis, fehlende Sperrquellen, getrennte Anschlüsse und TLS-Abbruch vor dem Zertifikat.");
        var report = new ConnectionCheck(true, true, false, false, null, secret, DateTimeOffset.UtcNow)
            { CertificateDetails = evidence with { ChainEndSha256 = chainHash }, Phase = secret };
        var redacted = ConnectionDiagnosis.Anonymized(report, null);
        var ok = eligible with { Accepted = true, SuspensionExceptionEligible = false, PolicyErrors = SslPolicyErrors.None,
            StatusFlags = [], InspectionAssessment = "" };
        var good = report with { Tls = true, Certificate = true, CertificateDetails = ok };
        var old = ConnectionDiagnosis.Anonymized(null, null, avg, accepted with { Protocol = "SMTP" });
        var dns = new ConnectionCheck(false, null, null, null, null, secret, DateTimeOffset.UtcNow);
        if (!old.Contains("RevocationStatusUnknown") || !old.Contains("Sitzungsausnahme") ||
            !old.Contains("CRL: fehlt") || !old.Contains("OCSP: fehlt") ||
            !ConnectionDiagnosis.Anonymized(null, null, null, avg).Contains("SMTP · Ungeprüft") ||
            ConnectionDiagnosis.Anonymized(dns, null, avg, null).Contains("RevocationStatusUnknown") ||
            new[] { endpoint, secret, fingerprint, chainHash, "generated by AVG", TestAddress, evidence.AccountId }
                .Any(value => old.Contains(value, StringComparison.Ordinal)) ||
            ArchiveWindow.TlsTone(null, null, "Ungeprüft") != "Info" ||
            ArchiveWindow.TlsTone(ok, good, "Zertifikat akzeptiert") != "Success" ||
            ArchiveWindow.TlsTone(accepted, null, "Nur diese Sitzung") != "Attention" ||
            ArchiveWindow.TlsTone(ok, good with { Tls = false }, "TLS offen") != "Attention" ||
            ArchiveWindow.TlsTone(eligible, null, "Blockiert") != "Danger" ||
            ArchiveWindow.TlsTone(null, dns, "DNS fehlgeschlagen") != "Danger" ||
            ArchiveWindow.TlsTone(mismatch, null, "Blockiert") != "Danger")
            throw new InvalidOperationException("Bericht, Sitzungsbefund, Datenschutz oder Statusfarben fehlerhaft.");
        Console.WriteLine("BESTANDEN · Vorschau ohne Identitäten, Sitzungsbefunde, Endpunkttrennung, Status und Farben.");
        var rejectsPrivateFields = new[] { endpoint, secret, fingerprint, chainHash, evidence.Issuer, TestAddress, evidence.AccountId }
            .All(value => !redacted.Contains(value, StringComparison.Ordinal));
        var retainsFinding = redacted.Contains("RevocationStatusUnknown", StringComparison.Ordinal) &&
            redacted.Contains("SMTP · Ungeprüft", StringComparison.Ordinal);
        Console.WriteLine(rejectsPrivateFields && retainsFinding
            ? "BESTANDEN · Anonymisierter Bericht erhält den Sperrbefund und lässt private Daten sowie nicht freigegebene Diagnosetexte aus."
            : "FEHLER · Der Diagnosebericht hat einen Sperrbefund verloren oder enthält private Daten.");
        return rejectsPrivateFields && retainsFinding ? 0 : 1;
    }

    private static int VerifyProfile(Guid id)
    {
        using var profile = DesktopProfile.Open(id);
        var store = new DesktopAccountStore(profile);
        var accounts = store.LoadAccounts();
        if (store.LoadPreferences().Offline || accounts is not [var account] || account.Email != TestAddress ||
            account.ImapHost != "imap.gmx.net" || account.SmtpHost != "mail.gmx.net" ||
            account.ImapSecurity != MailEncryption.Tls || account.SmtpSecurity != MailEncryption.StartTls ||
            account.Authentication != AccountAuthentication.AppPassword || account.DisplayName != "SMTP fehlgeschlagen" ||
            account.ImapLogin != TestAddress || account.SmtpLogin != TestAddress) return 3;
        var credentials = DesktopSecrets.Passwords(profile);
        var credentialKey = AccountChanges.CredentialKey(account);
        if (!StringComparer.Ordinal.Equals(credentials.Read(credentialKey), TestPassword)) return 4;
        if (File.ReadAllText(Path.Combine(profile.Data, "konten.json")).Contains(TestPassword, StringComparison.Ordinal) ||
            File.Exists(Path.Combine(profile.Data, "zugangswechsel.json"))) return 5;
        return 0;
    }

    internal static IReadOnlyMailTransport CreateTransport(DesktopProfile profile, SessionTlsApprovals approvals) =>
        new SyntheticTransport(DesktopSecrets.Passwords(profile), approvals);

    private sealed class SyntheticTransport(ICredentialStore credentials, SessionTlsApprovals approvals) : IReadOnlyMailTransport
    {
        private int _fingerprintChecks;
        public int NavigationCalls { get; private set; }

        public async Task<ConnectionCheck> CheckAsync(AccountConfig account, bool smtp, string? password, CancellationToken token,
            bool useStoredLogin = false, CertificateConsentPrompt? prompt = null)
        {
            if (OfflineNetwork.IsOffline || token.IsCancellationRequested)
                throw new InvalidOperationException("Synthetische Prüfung wurde trotz Offline-Sperre aufgerufen.");
            if (account.Email != TestAddress || account.ImapHost != "imap.gmx.net" || account.SmtpHost != "mail.gmx.net")
                throw new InvalidOperationException("Unerwartete synthetische Eingaben.");
            if (account.ImapLogin != TestAddress || account.SmtpLogin != TestAddress)
                throw new InvalidOperationException("Vollständige Postfachadresse als Anmeldename fehlt.");
            if (smtp && account.DisplayName == "SaarOSS-Pruefkonto")
                throw new InvalidOperationException("Für den Empfang wurde unerwartet SMTP gestartet.");
            if (smtp && account.DisplayName == "SMTP wartet")
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            else await Task.Delay(120, token);
            if (account.DisplayName == "DNS")
                return new(false, null, null, null, null, "Synthetische DNS-Störung.", DateTimeOffset.UtcNow);
            if (!smtp && account.DisplayName == "Verbindung" && (account.ImapPort != 143 || account.ImapSecurity != MailEncryption.StartTls))
                return new(true, false, null, null, null, "Synthetische Anschlussstörung.", DateTimeOffset.UtcNow);
            if (smtp && account.DisplayName == "SMTP fehlgeschlagen")
                return new(true, true, true, true, false, "Synthetische SMTP-Anmeldung abgelehnt.", DateTimeOffset.UtcNow);
            if (account.DisplayName == "Zertifikat")
                return new(true, true, false, false, null, "Synthetischer Namensfehler. Anmeldung wurde nicht durchgeführt.", DateTimeOffset.UtcNow)
                { Phase = "TLS" };
            TlsEndpointSecurityState? observed = null;
            if (!smtp && account.DisplayName is "Sperrstatus" or "SMTP wartet" or "SMTP fehlgeschlagen" or "Fingerabdruck")
            {
                var fingerprint = account.DisplayName == "Fingerabdruck" ? _fingerprintChecks++ == 0 ? 'D' : 'E' : 'B';
                observed = await approvals.DecideAsync(account, false, IncomingCertificate(account, fingerprint), prompt, token);
                if (!observed.Accepted)
                    return new(true, true, false, false, null, "Synthetischer Sperrprüfungsfehler. Anmeldung wurde nicht durchgeführt.", DateTimeOffset.UtcNow)
                    { Phase = "TLS", CertificateDetails = observed };
            }
            if (useStoredLogin) password = credentials.Read(AccountChanges.CredentialKey(account));
            var accepted = StringComparer.Ordinal.Equals(password, TestPassword);
            return new(true, true, true, true, accepted, accepted ? "Synthetische Anmeldung bestätigt." : "Synthetische Anmeldung abgelehnt.", DateTimeOffset.UtcNow)
                { Phase = "Anmeldung", CertificateDetails = observed };
        }

        private static TlsEndpointSecurityState IncomingCertificate(AccountConfig account, char fingerprint)
        {
            return new TlsEndpointSecurityState(account.Id, "IMAP", account.ImapHost, account.ImapPort, DateTimeOffset.UtcNow,
                true, false, false, null, TestAddress, "CN=private-test-ca.example.invalid", "10.12.2026", "31.12.2026",
                new string(fingerprint, 64), "Widerrufsstatus unbekannt (RevocationStatusUnknown)", "Synthetischer Sperrprüfungsfehler.",
                ["CN=private-test-ca.example.invalid"], "Kein Hinweis auf lokale TLS-Inspektion.")
            {
                Encryption = account.ImapSecurity,
                PolicyErrors = SslPolicyErrors.RemoteCertificateChainErrors,
                StatusFlags = [X509ChainStatusFlags.RevocationStatusUnknown],
                SuspensionExceptionEligible = true,
                ObservedChainLength = 1,
                ChainDetails = ["Synthetisches Endzertifikat"],
                LeafCrlDistributionPoints = false,
                LeafOcspResponder = false
            };
        }

        private void RequireConfirmedImap(AccountConfig account, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (OfflineNetwork.IsOffline || account.DisplayName != "SMTP fehlgeschlagen" ||
                !approvals.Apply(account, false, IncomingCertificate(account, 'B'), token).TemporaryException ||
                credentials.Read(AccountChanges.CredentialKey(account)) != TestPassword)
                throw new MailboxRequestException("Synthetische Sitzungsausnahme, Testkonto oder Testkennwort fehlen.");
        }

        public async Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> NavigationAsync(AccountConfig account, CancellationToken token,
            CertificateConsentPrompt? prompt = null)
        {
            await Task.Delay(35, token);
            RequireConfirmedImap(account, token);
            NavigationCalls++;
            return ([new("INBOX", MailboxRole.Inbox, true, false), new("Projekt", MailboxRole.Custom, true, false)],
                new Dictionary<string, int?> { ["INBOX"] = 1, ["Projekt"] = 1 });
        }

        public Task<ReadOnlyPage> PageAsync(AccountConfig account, string path, MailboxIdentity? expected, uint? olderThan, CancellationToken token,
            CertificateConsentPrompt? prompt = null)
        {
            RequireConfirmedImap(account, token);
            var row = new MailSummary
            {
                AccountId = account.Id, AccountName = account.DisplayName, AccountColor = account.Color,
                FolderPath = path, UidValidity = 7, Uid = 1, Subject = path == "INBOX" ? "Synthetische Abrufnachricht" : "Synthetische Ordnernachricht",
                Sender = "Testabsender", SenderAddress = "absender@example.invalid", Date = DateTimeOffset.UtcNow, Size = 1500
            };
            return Task.FromResult(new ReadOnlyPage(new(account.Id, path, 7), [row], null, 1));
        }

        public Task<OfflineMailBody> ReadAsync(AccountConfig account, MessageIdentity identity, CancellationToken token, CertificateConsentPrompt? prompt = null)
        {
            RequireConfirmedImap(account, token);
            return Task.FromResult(new OfflineMailBody(new("Synthetischer Nachrichteninhalt aus " + identity.Mailbox.Path, true), null));
        }
    }
}
