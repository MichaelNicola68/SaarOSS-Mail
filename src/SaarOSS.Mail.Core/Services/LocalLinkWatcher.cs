// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

/// <summary>Prüft Adressen ausschließlich lokal. Es werden weder Ziele aufgerufen noch Weiterleitungen verfolgt.</summary>
public static partial class LocalLinkWatcher
{
    private static readonly HashSet<string> Shorteners = new(StringComparer.OrdinalIgnoreCase)
    {
        "bit.ly", "t.co", "tinyurl.com", "goo.gl", "cutt.ly", "is.gd", "ow.ly", "rb.gy", "shorturl.at", "tiny.cc", "buff.ly"
    };
    private static readonly HashSet<string> RedirectNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "url", "u", "target", "dest", "destination", "redirect", "redirect_uri", "redirect_url", "redir", "next", "continue", "return", "returnurl", "return_url", "goto", "out", "to"
    };
    private static readonly HashSet<string> TrackingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "gclid", "dclid", "fbclid", "msclkid", "mc_cid", "mc_eid", "igshid", "yclid"
    };
    private static readonly string[] BrandDomains = ["paypal.com", "microsoft.com", "google.com", "apple.com", "amazon.com", "web.de", "gmx.net", "github.com", "saaross.de"];

    public static bool UsesKnownNameWithOtherDomain(string name, string host)
    {
        var words = name.Split([' ', '\t', '-', '.', '(', ')', '|'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var domain in BrandDomains)
        {
            var label = domain.Split('.')[0];
            if (label.Length < 4 || !words.Contains(label, StringComparer.OrdinalIgnoreCase)) continue;
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        return false;
    }

    public static IReadOnlyList<UrlInspectionResult> Inspect(MessageSecurityAnalysis? analysis)
    {
        if (analysis is null) return [];
        if (analysis.LinkChecks is not null) return analysis.LinkChecks;
        var source = analysis.OriginalHtmlLinks.ToList();
        source.AddRange(analysis.VisibleUrls.Select(address => new PreservedMessageLink(address, address)));
        return Inspect(source);
    }

    public static IReadOnlyList<UrlInspectionResult> Inspect(IEnumerable<PreservedMessageLink> links, CancellationToken cancellationToken = default)
    {
        var output = new List<UrlInspectionResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLabels = new HashSet<(string Address, string Label)>();
        foreach (var link in links.Take(100))
        {
            if (cancellationToken.IsCancellationRequested) break;
            var address = (link.Target ?? string.Empty).Trim();
            var label = link.VisibleText ?? string.Empty;
            if (address.Length is 0 or > 4096 || !seenLabels.Add((address, label)) || output.Count >= 200) continue;
            var result = InspectOne(label, address, false);
            output.Add(result);
            if (!seen.Add(address)) continue;
            var decodedAddress = DecodeLocal(address);
            if (!string.Equals(decodedAddress, address, StringComparison.Ordinal) && LooksLikeUrl(decodedAddress) && output.Count < 200 && seen.Add(decodedAddress))
                output.Add(InspectOne("Dekodierte Adresse (nicht verifiziert)", decodedAddress, true));
            foreach (var embedded in FindEmbeddedTargets(address))
            {
                if (output.Count >= 200) break;
                if (!seen.Add(embedded)) continue;
                output.Add(InspectOne("Eingebettetes Ziel (lokal dekodiert)", embedded, true));
            }
        }
        return output;
    }

    private static UrlInspectionResult InspectOne(string visibleText, string address, bool embedded)
    {
        var findings = new List<string>();
        var risk = LinkRisk.None;
        void Add(LinkRisk kind, string text) { risk |= kind; findings.Add(text); }
        var hasImplicitScheme = address.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
        var parsed = Uri.TryCreate(hasImplicitScheme ? "http://" + address : address, UriKind.Absolute, out var uri);
        var allowedScheme = parsed && (uri!.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
        var domain = parsed ? SafeDomain(uri!) : "Nicht eindeutig erkannt";

        if (address.Any(character => char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format))
            Add(LinkRisk.Concealed, "Die Adresse enthält Steuer- oder unsichtbare Formatzeichen.");
        if (address.Contains('\\')) Add(LinkRisk.Concealed, "Die Adresse enthält einen Rückstrich; das kann Servernamen oder Pfade verschleiern.");
        if (address.Contains('%') && PercentEncodedScheme().IsMatch(address))
            Add(LinkRisk.Concealed, "Ein URL-Teil wirkt prozentkodiert und kann die Adresse verschleiern.");
        if (!parsed) findings.Add("Die Adresse ließ sich lokal nicht eindeutig als vollständige Internetadresse lesen.");
        else
        {
            if (!allowedScheme && uri!.Scheme is "javascript" or "vbscript" or "data" or "file")
                Add(LinkRisk.UnsafeScheme, $"Der Link verwendet das nicht zugelassene Protokoll „{uri.Scheme}“. Browseröffnung und Kopieren sind gesperrt.");
            else if (!allowedScheme) findings.Add($"Das URL-Schema „{uri!.Scheme}“ ist nicht zugelassen. Browseröffnung und Kopieren sind gesperrt.");
            if (uri!.UserInfo.Length > 0) Add(LinkRisk.Concealed, "Vor dem Servernamen stehen Zugangsdaten; dies kann die tatsächliche Zieldomain verschleiern.");
            if (IPAddress.TryParse(uri.Host, out _) || LooksLikeNonStandardIpv4(uri.Host))
                Add(LinkRisk.Concealed, "Das Ziel verwendet eine IP-Adresse statt eines üblichen Domainnamens.");
            if (uri.HostNameType == UriHostNameType.Dns && uri.IdnHost.Split('.').Any(part => part.StartsWith("xn--", StringComparison.OrdinalIgnoreCase)))
                findings.Add("Der Servername enthält Punycode. Die sichtbare Unicode-Schreibweise kann ähnlich aussehende Zeichen enthalten.");
            if (HasMixedScripts(uri.Host)) Add(LinkRisk.Identity, "Der Servername mischt unterschiedliche Schriftsysteme; ähnlich aussehende Zeichen können verwechselt werden.");
            if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) Add(LinkRisk.Transport, "Die Verbindung verwendet unverschlüsseltes HTTP.");
            if (!uri.IsDefaultPort && !((uri.Scheme == "http" && uri.Port == 80) || (uri.Scheme == "https" && uri.Port == 443)))
                Add(LinkRisk.Transport, $"Die Adresse verwendet den ungewöhnlichen Port {uri.Port}.");
            if (Shorteners.Contains(uri.IdnHost)) Add(LinkRisk.Redirect, "Die Domain ist ein Kurzlinkdienst. Das endgültige Ziel wurde nicht abgerufen oder überprüft.");
            if (uri.HostNameType == UriHostNameType.Dns && LooksSimilarToKnownBrand(uri.IdnHost))
                Add(LinkRisk.Identity, "Der Domainname ähnelt einer bekannten Marke. Das ist nur ein lokaler Schreibweisenhinweis, kein Marken- oder Betrugsnachweis.");
            if (!string.IsNullOrWhiteSpace(visibleText) && Uri.TryCreate(visibleText.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + visibleText : visibleText, UriKind.Absolute, out var labelUri) &&
                !labelUri.IdnHost.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase))
                Add(LinkRisk.Identity, $"Der sichtbare Linktext nennt „{labelUri.IdnHost}“, das tatsächliche Ziel ist „{uri.IdnHost}“.");
            if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                Add(LinkRisk.Concealed, "Eine Internetadresse verweist auf einen lokalen Rechnernamen.");

            var tracking = QueryPairs(uri.Query).Where(pair => pair.Key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || TrackingNames.Contains(pair.Key)).Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (tracking.Length > 0) findings.Add("Die Adresse enthält mögliche Tracking-Parameter: " + string.Join(", ", tracking) + ".");
        }

        var redirects = parsed ? ExtractRedirects(uri!.Query) : [];
        if (redirects.Count > 0)
            Add(LinkRisk.Redirect, "Die Adresse enthält mögliche Weiterleitungsziele. Diese wurden nur lokal dekodiert und nicht überprüft oder aufgerufen.");
        if (embedded) findings.Insert(0, "Eingebettetes Weiterleitungsziel: lokal dekodiert, aber nicht verifiziert. Es wurde kein Weiterleitungsserver kontaktiert.");
        if (findings.Count == 0) findings.Add("Keine der begrenzten lokalen Warnregeln traf zu. Das ist keine Sicherheitsgarantie.");

        var redirectText = redirects.Count == 0 ? "Keine erkennbaren Weiterleitungsparameter." : string.Join("\n", redirects.Select(item => $"{item.Name}: {item.Target} (nicht überprüft)"));
        var noDangerousCharacters = !address.Any(character => char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format) && !address.Contains('\\');
        return new UrlInspectionResult(visibleText, address, domain, redirectText, findings.ToArray(), !hasImplicitScheme && allowedScheme && uri!.UserInfo.Length == 0 && noDangerousCharacters, embedded) { Risk = risk };
    }

    private static List<(string Name, string Target)> ExtractRedirects(string query)
    {
        var results = new List<(string, string)>();
        foreach (var pair in QueryPairs(query))
        {
            var decoded = DecodeLocal(pair.Value);
            if (!RedirectNames.Contains(pair.Key) && !LooksLikeUrl(decoded)) continue;
            if (!LooksLikeUrl(decoded)) continue;
            results.Add((pair.Key, decoded));
            if (results.Count >= 10) break;
        }
        return results;
    }

    private static IEnumerable<string> FindEmbeddedTargets(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) yield break;
        foreach (var item in ExtractRedirects(uri.Query)) yield return item.Target;
    }

    private static IEnumerable<(string Key, string Value)> QueryPairs(string query)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Take(100))
        {
            var split = part.Split('=', 2);
            yield return (DecodeLocal(split[0]).Trim(), split.Length == 2 ? DecodeLocal(split[1]).Trim() : string.Empty);
        }
    }

    private static string DecodeLocal(string value)
    {
        var current = value;
        for (var i = 0; i < 2; i++)
        {
            try
            {
                var next = Uri.UnescapeDataString(current.Replace('+', ' '));
                if (next == current) break;
                current = next;
            }
            catch { break; }
        }
        return current.Length > 2048 ? current[..2048] : current;
    }

    private static bool LooksLikeUrl(string value) => value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    private static string SafeDomain(Uri uri) => string.IsNullOrWhiteSpace(uri.Host) ? "Nicht eindeutig erkannt" : uri.IdnHost;

    private static bool LooksLikeNonStandardIpv4(string host)
    {
        if (host.Contains('.') || host.Contains(':')) return false;
        return host.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || (host.Length > 1 && host[0] == '0' && host.All(char.IsDigit)) || host.All(char.IsDigit);
    }

    public static bool HasMixedScripts(string host)
    {
        var unicode = host;
        try { unicode = new IdnMapping().GetUnicode(host); } catch { }
        var latin = unicode.Any(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' || c is >= '\u00C0' and <= '\u024F');
        var cyrillic = unicode.Any(c => c is >= '\u0400' and <= '\u052F');
        var greek = unicode.Any(c => c is >= '\u0370' and <= '\u03FF');
        return (latin && cyrillic) || (latin && greek) || (cyrillic && greek);
    }

    public static bool LooksSimilarToKnownBrand(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        if (BrandDomains.Any(domain => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal))) return false;
        try { host = new IdnMapping().GetUnicode(host); } catch (ArgumentException) { }
        foreach (var label in host.Split('.').SkipLast(1))
        foreach (var domain in BrandDomains)
        {
            var brand = domain.Split('.')[0];
            var folded = FoldConfusableLetters(label);
            if (folded == brand || (folded.Length >= 4 && LevenshteinAtMostOne(folded, brand))) return true;
        }
        return false;
    }

    internal static string FoldConfusableLetters(string value) => new(value.Select(character => character switch
    {
        'а' or 'α' => 'a', 'е' or 'ε' => 'e', 'о' or 'ο' => 'o', 'р' or 'ρ' => 'p',
        'с' or 'ϲ' => 'c', 'х' or 'χ' => 'x', 'у' or 'υ' => 'y', 'і' or 'ι' => 'i',
        _ => character
    }).ToArray());

    public static bool LevenshteinAtMostOne(string left, string right)
    {
        if (Math.Abs(left.Length - right.Length) > 1) return false;
        var row = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) row[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            var prior = row[0]; row[0] = i; var minimum = row[0];
            for (var j = 1; j <= right.Length; j++)
            {
                var old = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), prior + (char.ToLowerInvariant(left[i - 1]) == char.ToLowerInvariant(right[j - 1]) ? 0 : 1));
                prior = old; minimum = Math.Min(minimum, row[j]);
            }
            if (minimum > 1) return false;
        }
        return row[right.Length] <= 1;
    }

    [GeneratedRegex("(?i)%[0-9a-f]{2}.*(?:%3a|%2f)", RegexOptions.CultureInvariant)]
    private static partial Regex PercentEncodedScheme();
}
