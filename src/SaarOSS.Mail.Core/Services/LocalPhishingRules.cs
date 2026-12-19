// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

internal static partial class LocalPhishingRules
{
    private const string AddressCheck = "Die tatsächliche Identität des Absenders wurde nicht bestätigt.";
    private const string LinkCheck = "Linkziele, Weiterleitungen und Webseiteninhalte wurden nicht abgerufen.";
    private const string FileCheck = "Dateiinhalt, Signatur und Virenscan wurden nicht geprüft.";
    private const string ContextCheck = "Die Berechtigung der Aufforderung wurde nicht überprüft.";

    public static PhishingAssessment Evaluate(MessageSafetyReport? report, string text, string subject, string[] names,
        MailAttachmentInfo[] metadata, IReadOnlyList<UrlInspectionResult> links, List<string> limits, CancellationToken token)
    {
        var findings = new List<PhishingFinding>();
        void Add(string title, string reason, string advice, string uncheckedCheck, SecurityFindingLevel level = SecurityFindingLevel.Suspicion) =>
            findings.Add(new(title, reason, advice, uncheckedCheck) { Level = level });

        var identity = false;
        if (report is not null && InternetAddressList.TryParse(report.FromHeader, out var addresses) &&
            addresses.Mailboxes.FirstOrDefault() is { } from)
        {
            var domain = DomainOf(from.Address);
            var name = from.Name ?? "";
            var foreignAddress = DisplayAddress().Matches(name).Any(match =>
                !match.Value.Equals(from.Address, StringComparison.OrdinalIgnoreCase));
            var hiddenCharacters = name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format);
            identity = foreignAddress || hiddenCharacters || LocalLinkWatcher.UsesKnownNameWithOtherDomain(name, domain);
            if (identity)
                Add("Auffälliger Absendername", "Der Anzeigename nennt eine andere Adresse, verwendet ungewöhnliche Zeichen oder passt nicht zu einer lokal bekannten Domain.",
                    "Vergleiche die vollständige Absenderadresse mit einer dir bekannten Adresse.", AddressCheck);
            if (LocalLinkWatcher.HasMixedScripts(domain) || LocalLinkWatcher.LooksSimilarToKnownBrand(domain))
            {
                identity = true;
                Add("Ähnlich aussehende Absenderdomain", "Die Domain mischt Schriftsysteme oder ähnelt einem lokal bekannten Namen.",
                    "Prüfe die gesamte Domain Zeichen für Zeichen.", AddressCheck);
            }
            if (addresses.Mailboxes.Skip(1).Any())
                limits.Add("Der Nachrichtenkopf enthält mehrere Absender. Nur der erste wurde bewertet.");
        }
        else if (report is not null)
            limits.Add("Keine eindeutige Absenderadresse aus dem Nachrichtenkopf lesbar.");

        if (report?.ReplyToDiffers == true)
            Add("Antwortadresse weicht ab", "Eine Antwort geht an eine andere Adresse. Verteiler und Dienste können das auch legitim verwenden.",
                "Prüfe die Antwortadresse, bevor du antwortest.", AddressCheck);

        var linkRisk = links.Aggregate(LinkRisk.None, (all, link) => all | link.Risk);
        if ((linkRisk & (LinkRisk.Concealed | LinkRisk.Identity)) != 0)
            Add("Linkziel möglicherweise verschleiert", "Mindestens ein Link zeigt eine abweichende Zielbezeichnung, eine ähnliche Domain oder andere Verschleierungsmerkmale.",
                "Vergleiche Text und vollständiges Ziel im Link-Wächter. Rufe bekannte Dienste über die gewohnte Adresse auf.", LinkCheck);
        if (linkRisk.HasFlag(LinkRisk.Redirect))
            Add("Kurzlink oder mögliche Weiterleitung", "Das sichtbare Ziel kann erst nach einem weiteren Schritt zum tatsächlichen Ziel führen.",
                "Nutze bei einer unerwarteten Aufforderung einen bekannten Zugangsweg.", LinkCheck, SecurityFindingLevel.Information);
        if (linkRisk.HasFlag(LinkRisk.UnsafeScheme))
            Add("Gesperrtes Linkprotokoll", "Ein Link verwendet ein Protokoll für Skripte, eingebettete Daten oder lokale Dateien.",
                "Verwende den Link nicht. SaarOSS Mail blockiert die Öffnung.", LinkCheck, SecurityFindingLevel.Severe);
        if (linkRisk.HasFlag(LinkRisk.Transport))
            Add("HTTP oder ungewöhnlicher Port", "Die Adresse verwendet unverschlüsseltes HTTP oder einen abweichenden Port.",
                "Gib dort keine vertraulichen Daten ein. Prüfe die Adresse vor jeder Verwendung.", LinkCheck);

        var executable = false;
        var concealedFile = false;
        var macro = false;
        var suppliedNames = metadata.Length == 0 ? names.Take(40).Select(name => (name, "")) :
            metadata.Take(40).Select(item => (item.OriginalFileName, item.MimeType));
        foreach (var (name, mime) in suppliedNames)
        {
            if (token.IsCancellationRequested) break;
            if (name.Length > 512 || mime.Length > 256)
            {
                if (!limits.Contains("Übergroße Anhangsmetadaten wurden ausgelassen."))
                    limits.Add("Übergroße Anhangsmetadaten wurden ausgelassen.");
                continue;
            }
            var result = AttachmentSafetyAnalyzer.InspectMetadata(name, mime);
            executable |= result.Executable;
            concealedFile |= result.Concealed;
            macro |= result.Macro;
        }
        if (executable)
            Add("Anhang als Programm oder Skript bezeichnet", "Dateiendung oder angegebener MIME-Typ weist auf ausführbaren Inhalt hin.",
                "Öffne den Anhang nicht. Kläre die Herkunft über einen bekannten Kontaktweg.", FileCheck, SecurityFindingLevel.Severe);
        if (concealedFile)
            Add("Auffälliger Anhangsname", "Pfadteile, ungewöhnliche Zeichen oder mehrere relevante Endungen können den Dateityp verschleiern.",
                "Sieh dir den Anhang im Anhang-Wächter an, bevor du über das Speichern entscheidest.", FileCheck);
        if (macro)
            Add("Office-Anhang mit möglicher Makrofunktion", "Name oder MIME-Angabe weist auf ein Format mit möglichen Makros hin.",
                "Aktiviere keine Makros aufgrund einer Aufforderung in der Nachricht.", FileCheck);

        // Antworten mit zitiertem Text sollen nicht allein wegen des Zitats eskalieren.
        var source = subject + "\n" + string.Join('\n', text.Split('\n').Where(line => !line.AsSpan().TrimStart().StartsWith(">", StringComparison.Ordinal)));
        source = WhiteSpace().Replace(source, " ");
        var credential = NearbyRequest(source, Credentials(), token);
        var personal = NearbyRequest(source, PersonalData(), token);
        var payment = NearbyRequest(source, Payment(), token);
        var locks = Match(source, AccountLock(), token);
        var urgency = Match(source, Urgency(), token);
        var runFile = RunFile().Matches(source).Any(match => !token.IsCancellationRequested && !IsCaution(source, match.Index));
        if (credential)
            Add("Aufforderung zu Anmeldedaten", "Der Text verbindet eine Handlungsaufforderung mit Anmeldedaten.",
                "Gib Kennwörter oder Einmalcodes ausschließlich über den dir bekannten Dienst ein.", ContextCheck);
        if (personal)
            Add("Aufforderung zu persönlichen Daten", "Der Text kann zur Weitergabe vertraulicher Angaben auffordern.",
                "Kläre die Anfrage auf einem unabhängigen Kontaktweg.", ContextCheck);
        if (payment)
            Add("Zahlungsaufforderung erkannt", "Die Nachricht spricht eine Zahlung oder neue Bankdaten an. Das kann auch eine legitime Rechnung sein.",
                "Gleiche Empfänger und Bankverbindung mit bereits bekannten Daten ab.", ContextCheck);
        if (locks)
            Add("Angekündigte oder behauptete Kontosperre", "Die Nachricht beschreibt einen eingeschränkten oder drohenden Kontozugang.",
                "Prüfe den Kontostatus direkt über die bekannte Adresse oder App.", ContextCheck);
        if (urgency)
            Add("Möglicher Zeitdruck", "Formulierungen verlangen eine schnelle Reaktion. Auch legitime Nachrichten können Fristen nennen.",
                "Prüfe die Anfrage in Ruhe und über einen unabhängigen Kontaktweg.", ContextCheck, SecurityFindingLevel.Information);
        if (runFile)
            Add("Aufforderung zum Starten von Dateien oder Makros", "Das Ausführen kann Programmcode starten.",
                "Starte die Datei nicht und aktiviere keine Makros.", FileCheck);

        var deceptiveLink = (linkRisk & (LinkRisk.Identity | LinkRisk.Concealed | LinkRisk.UnsafeScheme)) != 0;
        var deception = identity || deceptiveLink;
        var sensitive = credential || personal || payment;
        var severe = (sensitive && deception && (urgency || locks || report?.ReplyToDiffers == true)) ||
            (runFile && executable && (concealedFile || deception)) ||
            (credential && linkRisk.HasFlag(LinkRisk.UnsafeScheme));
        var multiple = (sensitive && (deception || urgency || locks || (links.Count > 0 && report?.ReplyToDiffers == true))) ||
            (runFile && (executable || macro)) || (executable && concealedFile) ||
            (identity && deceptiveLink);

        if (token.IsCancellationRequested) limits.Add("Die lokale Prüfung hat ihr Zeitlimit erreicht oder wurde abgebrochen.");
        var status = severe ? PhishingStatus.Severe : multiple ? PhishingStatus.Multiple :
            limits.Count > 0 ? PhishingStatus.Incomplete : findings.Any(finding => finding.Level != SecurityFindingLevel.Information) ? PhishingStatus.Attention :
            findings.Count > 0 ? PhishingStatus.Informational : PhishingStatus.NoLocalFindings;
        return new PhishingAssessment(status, findings.OrderByDescending(finding => finding.Level).ToArray(), limits.ToArray());
    }

    private static string DomainOf(string address) => address[(address.LastIndexOf('@') + 1)..];
    private static bool Match(string text, Regex pattern, CancellationToken token) => !token.IsCancellationRequested && pattern.IsMatch(text);

    private static bool NearbyRequest(string text, Regex topic, CancellationToken token)
    {
        foreach (var match in topic.EnumerateMatches(text))
        {
            if (token.IsCancellationRequested) return false;
            var start = Math.Max(0, match.Index - 96);
            var end = Math.Min(text.Length, match.Index + match.Length + 96);
            foreach (var request in Request().EnumerateMatches(text.AsSpan(start, end - start)))
            {
                var at = start + request.Index;
                if (!IsCaution(text, at) &&
                    text.AsSpan(Math.Min(at, match.Index), Math.Abs(at - match.Index)).IndexOfAny('!', '?') < 0)
                    return true;
            }
        }
        return false;
    }

    private static bool IsCaution(string text, int index)
    {
        var start = Math.Max(0, index - 58);
        var end = Math.Min(text.Length, index + 28);
        return Caution().IsMatch(text.AsSpan(start, end - start));
    }

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}.\-]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex DisplayAddress();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex WhiteSpace();
    [GeneratedRegex(@"\b(?:never|do not|don't|nicht|niemals|keinesfalls|auf keinen fall)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex Caution();
    [GeneratedRegex(@"\b(?:eingeben|bestätigen|aktualisieren|übermitteln|senden|angeben|mitteilen|preisgeben|überweisen|bezahlen|verifizieren|klicken|enter|confirm|verify|update|provide|send|submit|share|pay|transfer|click)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex Request();
    [GeneratedRegex(@"\b(?:passw(?:ort|örter)|kennw(?:ort|örter)|anmeldedaten|zugangsdaten|einmalcode|passwords?|credentials|login details|verification code|one.time code)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex Credentials();
    [GeneratedRegex(@"\b(?:persönliche daten|geburtsdatum|ausweis(?:nummer|kopie)|steuer.id|kreditkartendaten|personal (?:data|details|information)|date of birth|passport (?:number|copy)|social security number|card details)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex PersonalData();
    [GeneratedRegex(@"\b(?:zahlung|zahlungsaufforderung|rechnung|bankverbindung|neue iban|zahlungsempfänger|payment|invoice|bank details|wire transfer|bank account)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex Payment();
    [GeneratedRegex(@"\b(?:kontosperre|konto.{0,42}(?:gesperrt|sperren|sperrung|deaktiviert)|account.{0,42}(?:suspended|locked|disabled|restricted))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex AccountLock();
    [GeneratedRegex(@"\b(?:sofort|unverzüglich|letzte warnung|innerhalb von \d+ stunden|dringend|urgent|immediately|final notice|within \d+ hours|act now)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex Urgency();
    [GeneratedRegex(@"\b(?:(?:anhang|datei|makros?|inhalte?).{0,35}(?:öffnen|aktivieren|ausführen)|(?:öffne|starte|aktiviere|führe).{0,35}(?:anhang|datei|makros?)|(?:open|run|execute|enable).{0,35}(?:attachment|file|macros?|content))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex RunFile();
}
