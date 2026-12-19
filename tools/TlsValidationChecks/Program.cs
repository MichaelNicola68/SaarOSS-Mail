// Lokale Prüffälle für die eng begrenzte Sperrstatus-Ausnahme.
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Models;
using System.Text.Json;

if (args is ["--tls-endpunkte"]) return await TlsEndpointChecks.RunAsync();
if (args is ["--anbieter-tls"]) return await ProviderTlsProbe.RunAsync();
if (args is ["--anbieter-tls-vergleich"]) return await ProviderTlsProbe.CompareAsync();
if (args.FirstOrDefault() == WindowsContactChecks.ChildArgument) return WindowsContactChecks.Child(args);
if (args.FirstOrDefault() == CredentialRecoveryChecks.ChildArgument) return await CredentialRecoveryChecks.ChildAsync(args);
if (args is [CredentialRecoveryChecks.CleanupArgument, var cleanupRoot]) return await CredentialRecoveryChecks.CleanupAsync(cleanupRoot);

var cases = new (string Name, SslPolicyErrors Errors, X509ChainStatusFlags[] Statuses, bool Expected)[]
{
    ("Gültige Prüfung erzeugt keinen Ausnahmegrund", SslPolicyErrors.None, [], false),
    ("Sperrserver nicht erreichbar", SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.OfflineRevocation], true),
    ("Sperrstatus unbekannt", SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.RevocationStatusUnknown], true),
    ("Sperrung plus abgelaufen", SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.RevocationStatusUnknown, X509ChainStatusFlags.NotTimeValid], false),
    ("Widerrufen", SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.Revoked], false),
    ("Nicht vertrauenswürdig", SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.UntrustedRoot], false),
    ("Servername passt nicht", SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, [X509ChainStatusFlags.OfflineRevocation], false),
    ("Zertifikat fehlt", SslPolicyErrors.RemoteCertificateNotAvailable, [X509ChainStatusFlags.OfflineRevocation], false),
    ("Keine Kettenangaben", SslPolicyErrors.RemoteCertificateChainErrors, [], false),
};

var failed = 0;
foreach (var item in cases)
{
    var actual = SessionRevocationApproval.IsRevocationOnlyError(item.Errors, item.Statuses);
    Console.WriteLine($"{(actual == item.Expected ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (actual != item.Expected) failed++;
}

var htmlCases = new (string Name, string Html, string MustContain, string MustNotContain)[]
{
    ("HTML wird lesbarer Text", "<p>Hallo &amp; willkommen</p>", "Hallo & willkommen", "<p>"),
    ("Skriptinhalt wird entfernt", "<p>Text</p><script>window.alert('x')</script>", "Text", "window.alert"),
    ("Unvollständiger Skriptblock wird entfernt", "Text<script>fetch('https://tracking.invalid')", "Text", "tracking.invalid"),
    ("Links bleiben inaktiv und URL-frei", "<a href='https://tracking.invalid'>Hinweis</a>", "Hinweis", "tracking.invalid"),
    ("Externe Bilder werden nicht dargestellt", "<img src='https://tracking.invalid/pixel'>Text", "Text", "tracking.invalid"),
};
foreach (var item in htmlCases)
{
    var actual = SafeHtmlTextConverter.Convert(item.Html);
    var passed = actual.Contains(item.MustContain, StringComparison.Ordinal) && !actual.Contains(item.MustNotContain, StringComparison.Ordinal);
    Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!passed) failed++;
}

var analysis = LocalMessageSecurityAnalyzer.Analyze(
    new MessageSafetyReport("Name <sender@example.org>", "reply@example.net", true, "mx.example; spf=pass; dkim=neutral; dmarc=fail"),
    "Bitte prüfen https://192.0.2.1/login und http://xn--exmple-cua.org/ sowie https://bit.ly/abc",
    ["beleg.pdf"], true);
var analyzerChecks = new (string Name, bool Passed)[]
{
    ("Absender- und Antwortadresse werden getrennt erfasst", analysis.ActualFromAddress == "sender@example.org" && analysis.ReplyToDiffers),
    ("Authentifizierungsangaben bleiben ausdrücklich ungeprüft", analysis.SpfClaim.Contains("ungeprüft") && analysis.DkimClaim.Contains("ungeprüft") && analysis.DmarcClaim.Contains("ungeprüft")),
    ("Lokale URL-Muster erkennen IP, HTTP, Punycode und Kurzlinks", analysis.SuspiciousUrlNotes.Length >= 4),
    ("Anhänge und HTML-Umwandlung werden korrekt erfasst", analysis.AttachmentCount == 1 && analysis.HtmlConvertedToText),
    ("INBOX wird nur in der Anzeige lokalisiert", new FolderNavigationItem("INBOX").Name == "Posteingang" && new FolderNavigationItem("INBOX").Path == "INBOX"),
    ("Papierkorb wird nur in der Anzeige lokalisiert", new FolderNavigationItem("Trash").Name == "Papierkorb" && new FolderNavigationItem("Trash").Path == "Trash")
};
foreach (var item in analyzerChecks)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var preservedHtml = SafeHtmlTextConverter.ConvertWithLinks(
    "<p>Text</p><a href=\"https://example.org/account?a=1&amp;b=2\">Kontostand ansehen</a><a href='javascript:alert(1)'>Anzeigen</a>");
var preservedAnalysis = LocalMessageSecurityAnalyzer.Analyze(null, preservedHtml.Text, [], true, preservedHtml.Links);
var linkWatcherChecks = new (string Name, bool Passed)[]
{
    ("HTML-Linktext bleibt als Nurtext lesbar", preservedHtml.Text.Contains("Kontostand ansehen", StringComparison.Ordinal)),
    ("Originales HTML-Ziel einschließlich HTML-Entities bleibt erhalten", preservedHtml.Links.Any(link => link.Target == "https://example.org/account?a=1&b=2")),
    ("Linkziele werden nicht in den Nurtext eingefügt und nicht geöffnet", !preservedHtml.Text.Contains("example.org", StringComparison.Ordinal)),
    ("Lokale Analyse kennzeichnet ein gefährliches Linkprotokoll", preservedAnalysis.SuspiciousUrlNotes.Any(note => note.Contains("nicht zugelassene Protokoll", StringComparison.Ordinal))),
    ("HTML-Linkziel ist für die Anzeige als passive Detailinformation verfügbar", preservedAnalysis.OriginalHtmlLinks.Length == 2 && preservedAnalysis.OriginalHtmlLinks.All(link => !string.IsNullOrWhiteSpace(link.Target)))
};
foreach (var item in linkWatcherChecks)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var avgAssessment = TlsSecurityStatusStore.DescribeInspectionAssessment(["CN=AVG Web/Mail Shield Root"]);
var unrelatedAssessment = TlsSecurityStatusStore.DescribeInspectionAssessment(["CN=Mail Provider Root CA"]);
var inspectionChecks = new (string Name, bool Passed)[]
{
    ("AVG-Kettenname löst nur einen Warnhinweis aus", avgAssessment.Contains("mögliche lokale TLS-Inspektion", StringComparison.Ordinal) && avgAssessment.Contains("beweist weder Herkunft", StringComparison.Ordinal)),
    ("AVG-Kettenname erteilt keine Zertifikatsfreigabe", !avgAssessment.Contains("zugelassen", StringComparison.OrdinalIgnoreCase) && !avgAssessment.Contains("Vertrauen gewährt", StringComparison.OrdinalIgnoreCase)),
    ("Unbekannter Aussteller wird nicht als Beweis gegen Inspektion behandelt", unrelatedAssessment.Contains("schließt eine lokale TLS-Inspektion nicht aus", StringComparison.Ordinal))
};
foreach (var item in inspectionChecks)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var linkResults = LocalLinkWatcher.Inspect(new PreservedMessageLink[]
{
    new("PayPal – anmelden", "https://paypa1.example/login"),
    new("Sichere Seite", "http://192.0.2.1:8080/?utm_source=mail"),
    new("Weiter", "https://redirect.example/?next=https%3A%2F%2Fpaypal.com%2Flogin"),
    new("Kurzer Link", "https://bit.ly/abc"),
    new("Unsicher", "javascript:alert(1)"),
    new("Punycode", "https://xn--pple-43d.com/"),
    new("Unicode-Mischung", "https://xn--ypal-43d9g.com/"),
    new("Kodiert", "%68%74%74%70%73%3A%2F%2Fexample.org%2Flogin")
});
var linkSecurityChecks = new (string Name, bool Passed)[]
{
    ("Sichtbarer Text und vollständiges ursprüngliches Ziel bleiben erhalten", linkResults.Any(link => link.VisibleText.StartsWith("PayPal", StringComparison.Ordinal) && link.OriginalAddress == "https://paypa1.example/login")),
    ("HTTP, IP-Adresse, ungewöhnlicher Port und Trackingparameter werden erkannt", linkResults.Any(link => link.OriginalAddress.Contains("192.0.2.1", StringComparison.Ordinal) && link.Findings.Any(note => note.Contains("HTTP", StringComparison.Ordinal)) && link.Findings.Any(note => note.Contains("IP-Adresse", StringComparison.Ordinal)) && link.Findings.Any(note => note.Contains("Port 8080", StringComparison.Ordinal)) && link.Findings.Any(note => note.Contains("Tracking-Parameter", StringComparison.Ordinal)))),
    ("Eingebettetes Weiterleitungsziel wird lokal dekodiert und als ungeprüft markiert", linkResults.Any(link => link.IsEmbeddedDestination && link.OriginalAddress == "https://paypal.com/login" && link.Findings.Any(note => note.Contains("nicht verifiziert", StringComparison.Ordinal)))),
    ("Kurzlink wird ohne Abruf als unbekanntes Endziel markiert", linkResults.Any(link => link.OriginalAddress == "https://bit.ly/abc" && link.Findings.Any(note => note.Contains("nicht abgerufen", StringComparison.Ordinal)))),
    ("Gefährliches URL-Schema kann nicht kopiert oder geöffnet werden", linkResults.Any(link => link.OriginalAddress.StartsWith("javascript:", StringComparison.Ordinal) && !link.CanOpen && link.Findings.Any(note => note.Contains("nicht zugelassen", StringComparison.Ordinal)))),
    ("Punycode-Domain wird markiert", linkResults.Any(link => link.OriginalAddress.Contains("xn--pple", StringComparison.Ordinal) && link.Findings.Any(note => note.Contains("Punycode", StringComparison.Ordinal)))),
    ("Gemischte Schriftsysteme werden nach lokaler IDN-Dekodierung markiert", linkResults.Any(link => link.Findings.Any(note => note.Contains("Schriftsysteme", StringComparison.Ordinal)))),
    ("Vollständig prozentkodierte Internetadresse wird lokal dekodiert und als ungeprüft markiert", linkResults.Any(link => link.IsEmbeddedDestination && link.OriginalAddress == "https://example.org/login" && link.Findings.Any(note => note.Contains("nicht verifiziert", StringComparison.Ordinal)))),
    ("Markenähnliche Domain wird als Schreibweisenhinweis markiert", linkResults.Any(link => link.OriginalAddress == "https://paypa1.example/login" && link.Findings.Any(note => note.Contains("ähnelt einer bekannten Marke", StringComparison.Ordinal)))),
    ("Sichtbarer Domaintext und tatsächliche Zieldomain werden verglichen", LocalLinkWatcher.Inspect([new PreservedMessageLink("https://paypal.com", "https://evil.example/")]).Single().Findings.Any(note => note.Contains("sichtbare Linktext", StringComparison.Ordinal))),
    ("Unauffällige Prüfung enthält keine Sicherheitsgarantie", LocalLinkWatcher.Inspect([new PreservedMessageLink("Beispiel", "https://example.org/")]).Single().Findings.Single().Contains("keine Sicherheitsgarantie", StringComparison.Ordinal)),
    ("Schutzaktenstatus ist im Layoutformat dauerhaft speicherbar", JsonSerializer.Deserialize<UiLayoutSettings>(JsonSerializer.Serialize(new UiLayoutSettings { ProtectionFileExpanded = true }))?.ProtectionFileExpanded == true),
    ("Nurtextkonvertierung reduziert überflüssige Leerzeilen", SafeHtmlTextConverter.Convert("<p>A</p><div></div><div></div><p>B</p>").Split('\n').Length <= 3)
};
foreach (var item in linkSecurityChecks)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var attachmentNameCases = new (string Name, bool Passed)[]
{
    ("Pfadbestandteile werden aus dem Speichernamen entfernt", AttachmentSafetyAnalyzer.SanitizeFileName("..\\ordner/bericht.pdf") == "bericht.pdf"),
    ("Leerer und Punktname erhalten sicheren Ersatznamen", AttachmentSafetyAnalyzer.SanitizeFileName("..").EndsWith(".dat", StringComparison.Ordinal)),
    ("Windows-Gerätenamen werden unbrauchbar gemacht", AttachmentSafetyAnalyzer.SanitizeFileName("CON.txt") == "_CON.txt"),
    ("Schreibrichtungszeichen werden aus dem sicheren Namen entfernt", !AttachmentSafetyAnalyzer.SanitizeFileName("Rechnung\u202Efdp.exe").Contains('\u202E')),
    ("Dateigrößenlimit akzeptiert genau 20 MiB", AttachmentSafetyAnalyzer.IsSizeWithinLimit(20L * 1024 * 1024)),
    ("Dateigrößenlimit blockiert Größen über 20 MiB", !AttachmentSafetyAnalyzer.IsSizeWithinLimit(20L * 1024 * 1024 + 1)),
    ("Dateigrößenlimit blockiert negative Größen", !AttachmentSafetyAnalyzer.IsSizeWithinLimit(-1))
};
foreach (var item in attachmentNameCases)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var peSample = new byte[128];
peSample[0] = (byte)'M'; peSample[1] = (byte)'Z';
BitConverter.GetBytes(64).CopyTo(peSample, 0x3c);
"PE\0\0"u8.CopyTo(peSample.AsSpan(64));
var zipEncryptedSample = new byte[30];
"PK\x03\x04"u8.CopyTo(zipEncryptedSample);
zipEncryptedSample[6] = 1; // Synthetic general-purpose ZIP flag: encrypted entry.
var attachmentCases = new (string Name, bool Passed)[]
{
    ("PDF-Signatur wird lokal erkannt", AttachmentSafetyAnalyzer.DetectFormat("%PDF-1.7"u8) == "PDF-Dokument"),
    ("PNG-Signatur wird lokal erkannt", AttachmentSafetyAnalyzer.DetectFormat(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) == "PNG-Bild"),
    ("Ausführbare PE-Signatur wird erkannt", AttachmentSafetyAnalyzer.DetectFormat(peSample) == "Windows-Programm (PE)"),
    ("ZIP-Signatur wird erkannt ohne Archiv zu entpacken", AttachmentSafetyAnalyzer.DetectFormat("PK\x03\x04"u8) == "ZIP-Archiv"),
    ("Unbekannte Dateiinhalte bleiben ausdrücklich ungeprüft", AttachmentSafetyAnalyzer.DetectFormat(new byte[] { 0x01, 0x02, 0x03 }) == "Dateiformat nicht eindeutig erkannt"),
    ("Endung .pdf.exe löst Warnung vor verschleierter ausführbarer Datei aus", AttachmentSafetyAnalyzer.Inspect("bericht.pdf.exe", "application/octet-stream", peSample).Findings.Any(note => note.Contains("doppelte Dateiendung", StringComparison.Ordinal))),
    ("Abweichung zwischen PDF-Endung und PNG-Signatur wird erkannt", AttachmentSafetyAnalyzer.Inspect("bericht.pdf", "application/pdf", new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }).Findings.Any(note => note.Contains("passen nicht zusammen", StringComparison.Ordinal))),
    ("Verdächtige Unicode-Zeichen im Ursprungsnamen werden markiert", AttachmentSafetyAnalyzer.Inspect("Rechnung\u202Efdp.exe", "application/octet-stream", peSample).Findings.Any(note => note.Contains("Schreibrichtungszeichen", StringComparison.Ordinal))),
    ("Makrodateiendung wird nur als möglicher Makrohinweis markiert", AttachmentSafetyAnalyzer.Inspect("bericht.docm", "application/vnd.ms-word.document.macroEnabled.12", new byte[] { 1 }).Findings.Any(note => note.Contains("möglicher Makrofunktion", StringComparison.Ordinal))),
    ("ZIP-Kennwortflag wird separat als mögliche Verschlüsselung erkannt", AttachmentSafetyAnalyzer.Inspect("archiv.zip", "application/zip", zipEncryptedSample).Findings.Any(note => note.Contains("als verschlüsselt", StringComparison.Ordinal)))
};
foreach (var item in attachmentCases)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

var transactionRoot = Path.Combine(Path.GetTempPath(), "SaarOSS-AnhangTest-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(transactionRoot);
try
{
    var targetPath = Path.Combine(transactionRoot, "abgebrochen.txt");
    using var cancel = new CancellationTokenSource();
    try
    {
        await AttachmentSaveTransaction.WriteAsync<int>(targetPath, async (stream, token) =>
        {
            await stream.WriteAsync(new byte[] { 1, 2, 3 }, token);
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return 0;
        }, cancel.Token);
    }
    catch (OperationCanceledException) { }
    var cancellationPassed = !File.Exists(targetPath) && !Directory.EnumerateFiles(transactionRoot, "*.part").Any();
    Console.WriteLine($"{(cancellationPassed ? "BESTANDEN" : "FEHLER")}: Abgebrochener Download hinterlässt weder fertige Datei noch temporäre Teil-Datei");
    if (!cancellationPassed) failed++;

    using var limitedOutput = new MemoryStream();
    var limited = new AttachmentLimitedWriteStream(limitedOutput, 4);
    limited.Write(new byte[] { 1, 2, 3, 4 });
    var rejected = false;
    try { limited.Write(new byte[] { 5 }); } catch (InvalidDataException) { rejected = limited.LimitExceeded; }
    var limitPassed = rejected && limitedOutput.Length == 4;
    Console.WriteLine($"{(limitPassed ? "BESTANDEN" : "FEHLER")}: Größenlimit stoppt Schreiben vor dem Überschreiten der Grenze");
    if (!limitPassed) failed++;
}
finally { Directory.Delete(transactionRoot, recursive: true); }

var ordinary = new MessageSafetyReport("Lena <lena@example.invalid>", "", false, "");
var replyMismatch = ordinary with { ReplyToHeader = "antwort@other.invalid", ReplyToDiffers = true };
var forged = ordinary with { FromHeader = "\"lena@example.invalid\" <service@other.invalid>" };
var authClaim = ordinary with { AuthenticationResults = "mail.invalid; spf=pass; dkim=pass; dmarc=pass" };
var trickyLink = new PreservedMessageLink("https://konto.example.invalid", "https://fremd.invalid/weiter");
var attachment = new MailAttachmentInfo("2", "bericht.pdf.exe", 180, "application/octet-stream", "base64");
MessageSecurityAnalysis Assess(string text, MessageSafetyReport? header, PreservedMessageLink[]? links = null,
    MailAttachmentInfo[]? files = null, bool contentLoaded = true, CancellationToken token = default) =>
    LocalMessageSecurityAnalyzer.Analyze(header, text, [], links is not null, links, contentLoaded,
        attachments: files, cancellationToken: token);

bool Has(PhishingAssessment result, string title) => result.Findings.Any(item => item.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
var regular = Assess("Das Treffen findet am Dienstag statt.", ordinary);
var credentialDe = Assess("Bitte jetzt dein Passwort eingeben. Dein Konto wird sonst gesperrt. Handle sofort.", authClaim, [trickyLink]);
var paymentEn = Assess("Final notice: please pay the invoice using the new bank details immediately.", ordinary);
var personEn = Assess("Please submit your date of birth and passport number.", ordinary);
var conflicting = Assess("Viele Grüße", ordinary with { AuthenticationResults = "lokal.invalid; spf=pass | von-dritten.invalid; spf=fail" });
var cancelled = new CancellationToken(canceled: true);
var phishingCases = new (string Name, bool Passed)[]
{
    ("Unauffällige Nachricht und fehlende Authentifizierungsdaten bleiben neutral", regular.Phishing.Status == PhishingStatus.NoLocalFindings && regular.SpfClaim == "Keine Angabe"),
    ("Status nicht geprüft ist ausdrücklich verfügbar", PhishingAssessment.NotChecked.Status == PhishingStatus.NotChecked),
    ("Gefälschte Adresse im Anzeigenamen löst Aufmerksamkeit aus", Assess("Hallo", forged).Phishing is { Status: PhishingStatus.Attention } forgedStatus && Has(forgedStatus, "Absendername")),
    ("Bekannter Anzeigename mit fremder Domain wird markiert", Has(Assess("Hallo", ordinary with { FromHeader = "SaarOSS Service <team@other.invalid>" }).Phishing, "Absendername")),
    ("Abweichende Antwortadresse allein führt zu Aufmerksamkeit", Assess("Hallo", replyMismatch).Phishing is { Status: PhishingStatus.Attention } replyStatus && Has(replyStatus, "Antwortadresse")),
    ("Unicode-Domainverwechslung wird als Domainhinweis erkannt", Has(Assess("Hallo", ordinary with { FromHeader = "Lena <lena@pаypal.invalid>" }).Phishing, "Absenderdomain")),
    ("Verschleiertes Linkziel wird lokal erkannt", Has(Assess("Information", ordinary, [new("Projekt", "https://vertraut.invalid@other.invalid/")]).Phishing, "Linkziel")),
    ("Erkennbare Weiterleitung bleibt lokal und ungeprüft", Has(Assess("Information", ordinary, [new("Projekt", "https://example.invalid/?next=https%3A%2F%2Fother.invalid")]).Phishing, "Weiterleitung")),
    ("Deutsche Kennwortaufforderung mit Täuschung und Zeitdruck eskaliert", credentialDe.Phishing.Status == PhishingStatus.Severe && Has(credentialDe.Phishing, "Anmeldedaten") && Has(credentialDe.Phishing, "Kontosperre")),
    ("Manipulierbares pass im Header neutralisiert keine Warnung", credentialDe.SpfClaim.Contains("ungeprüft") && credentialDe.DkimClaim.Contains("ungeprüft") && credentialDe.DmarcClaim.Contains("ungeprüft") && credentialDe.Phishing.Status == PhishingStatus.Severe),
    ("Englische Zahlungsaufforderung und Zeitdruck ergeben mehrere Merkmale", paymentEn.Phishing.Status == PhishingStatus.Multiple && Has(paymentEn.Phishing, "Zahlungsaufforderung")),
    ("Englische Anforderung persönlicher Angaben wird erkannt", Has(personEn.Phishing, "persönlichen Daten")),
    ("Gefährliche Anhangsmerkmale und Ausführungsaufforderung werden kombiniert", Assess("Please run the attachment.", ordinary, files: [attachment]).Phishing is { Status: PhishingStatus.Severe } attachmentStatus && Has(attachmentStatus, "Programm") && Has(attachmentStatus, "Anhangsname")),
    ("Zeitdruck allein erscheint als Information und bleibt als Merkmal sichtbar", Assess("Bitte sofort auf den Termin reagieren.", ordinary).Phishing is
        { Status: PhishingStatus.Informational, Symbol: "ⓘ" } timing && Has(timing, "Zeitdruck")),
    ("Unauffälliger einzelner Zahlungswunsch eskaliert nicht", Assess("Please pay the invoice at the end of the month.", ordinary).Phishing.Status == PhishingStatus.Attention),
    ("Warntext über Kennwörter, Dateien und Zitate erzeugt keinen Alarm", Assess("Do not share your password. Never open the attachment.\n> Please enter your password immediately.", ordinary).Phishing.Status == PhishingStatus.NoLocalFindings),
    ("Teilweiser Inhalt und fehlende Header bleiben als unvollständig sichtbar", Assess("", null, contentLoaded: false).Phishing is { Status: PhishingStatus.Incomplete, Limitations.Length: 2 }),
    ("Widersprüchliche Headerangaben sind ungeprüft und senken oder erhöhen den Risikostatus nicht", conflicting.SpfClaim.Contains("Widersprüchliche") && conflicting.SpfClaim.Contains("ungeprüft") && conflicting.Phishing.Status == PhishingStatus.NoLocalFindings),
    ("Große ungewöhnlich formatierte Eingabe ist begrenzt", Assess(new string('\t', 400000) + "https://later.invalid/", ordinary).Phishing is { Status: PhishingStatus.Incomplete } huge && huge.Limitations.Any(limit => limit.Contains("Anfang"))),
    ("Abbruch lässt keinen unauffälligen Status entstehen", Assess("Inhalt", ordinary, token: cancelled).Phishing.Status == PhishingStatus.Incomplete),
    ("Identisches HTML-Ziel mit irreführender zweiter Beschriftung bleibt prüfbar", Has(Assess("Inhalt", ordinary, [new("Normal", trickyLink.Target), trickyLink]).Phishing, "Linkziel")),
    ("Starke Warnsignale bleiben trotz fehlendem Nachrichtenkopf sichtbar", Assess("Please run the attachment.", null, files: [attachment]).Phishing is { Status: PhishingStatus.Severe, Limitations.Length: > 0 }),
    ("Dateiname ohne Inhaltsprüfung erhält keinen Scanstatus", Assess("Anbei der Bericht.", ordinary, files: [attachment]).Phishing.Findings.Any(finding => finding.Unchecked.Contains("Virenscan"))),
    ("Begrenzte HTML-Linkextraktion meldet Verlust", SafeHtmlTextConverter.ConvertWithLinks(string.Concat(Enumerable.Range(0, 101).Select(i => $"<a href='https://{i}.example.invalid/'>Link</a>"))).LinksLimited)
};
foreach (var item in phishingCases)
{
    Console.WriteLine($"{(item.Passed ? "BESTANDEN" : "FEHLER")}: {item.Name}");
    if (!item.Passed) failed++;
}

failed += await OutgoingChecks.RunAsync();
failed += EditorChecks.Run();
failed += PrivacyChecks.Run();
failed += ProfileWorkflowChecks.Run();
failed += await MailboxAdapterChecks.RunAsync();
failed += await AccountPlatformChecks.RunAsync();
failed += await CredentialRecoveryChecks.RunAsync();
failed += await SmartProfileChecks.RunAsync();
failed += await TrashImapChecks.RunAsync();
failed += await WindowsContactChecks.RunAsync();
failed += await TlsEndpointChecks.RunAsync();
failed += await OpenPgpWindowsChecks.RunAsync();
return failed == 0 ? 0 : 1;
