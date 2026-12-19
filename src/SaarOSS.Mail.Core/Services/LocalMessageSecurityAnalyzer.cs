// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.RegularExpressions;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

/// <summary>Nur lokale Musterhinweise. Keine externe Linkprüfung und kein Nachweis der Absenderidentität.</summary>
public static partial class LocalMessageSecurityAnalyzer
{
    public static MessageSecurityAnalysis Analyze(MessageSafetyReport? report, string safeText, string[]? attachmentNames,
        bool htmlConvertedToText, PreservedMessageLink[]? preservedLinks = null, bool textComplete = true,
        string subject = "", MailAttachmentInfo[]? attachments = null, CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMilliseconds(600));
        var limits = new List<string>();
        if (!textComplete) limits.Add("Nachrichteninhalt fehlt oder wurde nur teilweise verarbeitet.");
        safeText = Limit(safeText, 64 * 1024, "Nur der Anfang des Nachrichtentexts wurde untersucht.", limits);
        subject = Limit(subject, 1024, "Der Betreff wurde gekürzt untersucht.", limits);
        if (report is null) limits.Add("Nachrichtenkopf war nicht verfügbar.");
        else
        {
            if (report.Limited) limits.Add("Mehrfach oder zu häufig angegebene Nachrichtenköpfe wurden nur teilweise ausgewertet.");
            report = report with
            {
                FromHeader = Limit(report.FromHeader, 4096, "Der Absenderkopf war zu lang.", limits),
                ReplyToHeader = Limit(report.ReplyToHeader, 4096, "Der Antwortadresskopf war zu lang.", limits),
                AuthenticationResults = Limit(report.AuthenticationResults, 8192, "Die Authentifizierungsangaben waren zu lang.", limits)
            };
        }
        attachmentNames ??= [];
        attachments ??= [];
        if (attachmentNames.Length > 40 || attachments.Length > 40)
            limits.Add("Nur die ersten 40 Anhangsangaben wurden untersucht.");
        var original = new List<PreservedMessageLink>();
        var source = new List<PreservedMessageLink>();
        var plainUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var linkChecks = Array.Empty<UrlInspectionResult>();
        PhishingAssessment phishing;
        string spf = "Keine Angabe", dkim = "Keine Angabe", dmarc = "Keine Angabe";
        try
        {
            AppendLinks(preservedLinks ?? [], original, limits);
            source.AddRange(original);
            var knownTargets = original.Select(link => link.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var match in UrlPattern().EnumerateMatches(safeText))
            {
                if (budget.IsCancellationRequested) break;
                if (match.Length > 4096)
                {
                    AddLimit(limits, "Übergroße Internetadressen wurden ausgelassen.");
                    continue;
                }
                var value = TrimUrl(safeText.Substring(match.Index, match.Length));
                if (knownTargets.Contains(value) || plainUrls.Contains(value)) continue;
                if (source.Count >= 100)
                {
                    AddLimit(limits, "Nur die ersten 100 Linkangaben wurden untersucht.");
                    break;
                }
                plainUrls.Add(value);
                source.Add(new PreservedMessageLink(value, value));
            }
            linkChecks = LocalLinkWatcher.Inspect(source, budget.Token).ToArray();
            if (linkChecks.Length >= 200) limits.Add("Zusätzliche dekodierte Linkziele wurden begrenzt.");
            var auth = report?.AuthenticationResults ?? "";
            spf = ReadAuthenticationClaim(auth, "spf");
            dkim = ReadAuthenticationClaim(auth, "dkim");
            dmarc = ReadAuthenticationClaim(auth, "dmarc");
            phishing = LocalPhishingRules.Evaluate(report, safeText, subject, attachmentNames, attachments, linkChecks, limits, budget.Token);
        }
        catch (RegexMatchTimeoutException)
        {
            limits.Add("Eine lokale Musterregel hat das Zeitlimit erreicht.");
            phishing = new PhishingAssessment(PhishingStatus.Incomplete, [], limits.ToArray());
        }
        var from = ParseFirstAddress(report?.FromHeader);
        var reply = ParseFirstAddress(report?.ReplyToHeader);
        var urls = source.Select(link => link.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var suspicious = linkChecks.SelectMany(link => link.Findings)
            .Where(note => !note.StartsWith("Keine der begrenzten lokalen Warnregeln", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        var findings = new List<string>();
        if (report?.ReplyToDiffers == true)
            findings.Add("Die Antwortadresse weicht von der Absenderadresse ab.");
        findings.AddRange(suspicious);
        if (htmlConvertedToText)
            findings.Add("HTML wurde in Nurtext umgewandelt; Skripte und externe Inhalte wurden nicht geladen.");
        return new MessageSecurityAnalysis(
            from,
            reply,
            report?.ReplyToDiffers == true,
            spf, dkim, dmarc,
            urls,
            suspicious,
            original.ToArray(),
            findings.ToArray(),
            Math.Max(attachmentNames.Length, attachments.Length),
            htmlConvertedToText,
            string.IsNullOrWhiteSpace(report?.AuthenticationResults)
                ? "Keine Authentication-Results-Angabe vorhanden."
                : "Authentication-Results stammt aus dem Nachrichtenkopf und wurde nicht unabhängig verifiziert.")
        { LinkChecks = linkChecks, Phishing = phishing };
    }

    private static void AppendLinks(PreservedMessageLink[] links, List<PreservedMessageLink> result, List<string> limits)
    {
        if (links.Length > 100) limits.Add("Nur die ersten 100 Linkangaben wurden untersucht.");
        foreach (var link in links.Take(100))
        {
            if (link.Target.Length > 4096)
            {
                AddLimit(limits, "Übergroße Internetadressen wurden ausgelassen.");
                continue;
            }
            result.Add(link with { VisibleText = Limit(link.VisibleText, 4096, "Ein sichtbarer Linktext wurde gekürzt untersucht.", limits) });
        }
    }

    private static string Limit(string value, int count, string reason, List<string> limits)
    {
        if (value.Length <= count) return value;
        AddLimit(limits, reason);
        return value[..count];
    }

    private static void AddLimit(List<string> limits, string reason)
    {
        if (!limits.Contains(reason)) limits.Add(reason);
    }

    public static string ParseFirstAddress(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return "Nicht angegeben";
        try
        {
            if (InternetAddressList.TryParse(header, out var addresses))
                return addresses.Mailboxes.FirstOrDefault()?.Address ?? "Keine lesbare Adresse";
        }
        catch { }
        return "Keine lesbare Adresse";
    }

    private static string ReadAuthenticationClaim(string header, string mechanism)
    {
        if (string.IsNullOrWhiteSpace(header)) return "Keine Angabe";
        var values = AuthenticationPattern().Matches(header)
            .Where(match => match.Groups[1].Value.Equals(mechanism, StringComparison.OrdinalIgnoreCase))
            .Select(match => match.Groups[2].Value.ToLowerInvariant())
            .Distinct().Take(4).ToArray();
        return values.Length switch
        {
            0 => "Keine Angabe",
            1 => $"Headerangabe: {values[0]} (ungeprüft)",
            _ => $"Widersprüchliche Headerangaben: {string.Join(", ", values)} (ungeprüft)"
        };
    }

    private static string TrimUrl(string value) => value.TrimEnd('.', ',', ';', ':', ')', ']', '}', '!', '?');

    [GeneratedRegex(@"(?i)\b(?:https?://|www\.)[^\s<>""']+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex UrlPattern();

    public static string[] VisibleAddresses(string text)
    {
        try
        {
            return UrlPattern().Matches(text[..Math.Min(text.Length, 256 * 1024)]).Take(100)
                .Select(match => match.Value.TrimEnd('.', ',', ';', ')', ']', '!')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (RegexMatchTimeoutException) { return []; }
    }

    [GeneratedRegex(@"(?i)(?:^|[;\s])(spf|dkim|dmarc)\s*=\s*([a-z0-9_-]{1,24})\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 75)]
    private static partial Regex AuthenticationPattern();
}
