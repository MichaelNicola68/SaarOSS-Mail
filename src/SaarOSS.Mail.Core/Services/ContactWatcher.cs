// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public enum ContactStatus { Unknown, Matches, Ambiguous, Different, Lookalike, Incomplete }
public sealed record ContactFinding(ContactStatus Status, string Detail, string Compared, string Advice)
{
    public string Label => Status switch
    {
        ContactStatus.Matches => "Gespeicherte Adresse stimmt überein",
        ContactStatus.Ambiguous => "Mehrdeutige Kontaktzuordnung",
        ContactStatus.Different => "Abweichende E-Mail-Adresse",
        ContactStatus.Lookalike => "Möglicherweise täuschend ähnliche Adresse",
        ContactStatus.Incomplete => "Prüfung unvollständig",
        _ => "Kontakt nicht im Adressbuch vorhanden"
    };
    public bool AttentionRequired => Status is ContactStatus.Ambiguous or ContactStatus.Different or ContactStatus.Lookalike;
}

public static class ContactWatcher
{
    public const string Limits = "Die Prüfung vergleicht lokale Angaben. Sie prüft weder die tatsächliche Identität einer Person noch die Zustellbarkeit einer Adresse.";

    public static ContactFinding[] Check(ContactIndex index, string? scope, string? name, string address, string? replyTo = null, bool complete = true)
    {
        if (!complete && address.Length == 0)
            return [new(ContactStatus.Incomplete, "Der Nachrichtenkopf steht für den Kontaktvergleich nicht vollständig zur Verfügung.", "", "Prüfe die tatsächliche Absenderadresse.")];
        var visible = index.AccountContacts(scope);
        var candidate = AddressBookRules.CanonicalEmail(address);
        var findings = new List<ContactFinding>();
        if (candidate is null)
        {
            if (address.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control))
                findings.Add(new(ContactStatus.Lookalike, "Die Adresse enthält unsichtbare Steuer- oder Formatierungszeichen.", "", "Übernimm diese Adresse nicht ungeprüft."));
            findings.Add(new(ContactStatus.Incomplete, "Die vollständige Adresse konnte nicht eindeutig ausgewertet werden.", "", "Prüfe die tatsächliche Adresse."));
            return findings.ToArray();
        }
        var exact = visible.Where(entry => entry.Emails.Contains(candidate, StringComparer.OrdinalIgnoreCase)).Take(8).ToArray();
        var named = string.IsNullOrWhiteSpace(name) ? [] : visible.Where(entry => entry.Name.Equals(name.Trim(), StringComparison.CurrentCultureIgnoreCase)).Take(8).ToArray();
        if (exact.Length > 1 || named.Length > 1 && (exact.Length == 0 || !named.Contains(exact[0])))
            findings.Add(new(ContactStatus.Ambiguous, "Mehrere sichtbare Kontakte verwenden dieselbe Adresse oder denselben angegebenen Namen.",
                Compare(candidate, exact.Concat(named)), "Vergleiche Kontaktnamen, Firma und vollständige Adresse einzeln."));
        else if (exact.Length == 1)
            findings.Add(new(ContactStatus.Matches, "Die Adresse entspricht einer hinterlegten Adresse. Auch ausdrücklich gespeicherte Alternativadressen zählen.",
                Compare(candidate, exact), "Prüfe bei ungewöhnlichen Bitten zusätzlich den Absender und verwende einen bekannten Kontaktweg."));
        else if (named.Length > 0)
            findings.Add(new(ContactStatus.Different, "Der angegebene Name ist bekannt. Die tatsächliche Adresse steht bei diesem Namen nicht im sichtbaren Adressbuch.",
                Compare(candidate, named), "Namensgleichheit kann harmlos sein. Prüfe die Adresse über einen bereits bekannten Kontaktweg."));
        else findings.Add(new(ContactStatus.Unknown, "Für diese Adresse ist im gewählten Bereich kein Kontakt gespeichert.", candidate,
                "Prüfe die Adresse bei sensiblen oder unerwarteten Nachrichten."));

        var similarity = exact.Length == 0
            ? visible.SelectMany(contact => contact.Emails).Where(other => SimilarAddress(candidate, other)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray()
            : [];
        if (similarity.Length > 0 || LocalLinkWatcher.HasMixedScripts(candidate[..candidate.LastIndexOf('@')]) ||
            LocalLinkWatcher.HasMixedScripts(candidate[(candidate.LastIndexOf('@') + 1)..]) ||
            name?.Any(character => character is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') == true ||
            address.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control))
            findings.Add(new(ContactStatus.Lookalike, "Schreibweise, Domain oder verwendete Zeichen ähneln bekannten Angaben. Zeichen können vertauscht sein oder fehlen.",
                string.Join(" · ", new[] { candidate }.Concat(similarity)), "Vergleiche den Teil vor und nach dem @ und wähle die richtige Adresse ausdrücklich."));

        if (!string.IsNullOrWhiteSpace(replyTo))
        {
            var reply = AddressBookRules.CanonicalEmail(replyTo);
            if (reply is null)
                findings.Add(new(ContactStatus.Incomplete, "Die Antwortadresse konnte nicht eindeutig gelesen werden.", candidate, "Prüfe den Antwortkopf."));
            else if (!reply.Equals(candidate, StringComparison.OrdinalIgnoreCase) &&
                     !exact.Any(contact => contact.Emails.Contains(reply, StringComparer.OrdinalIgnoreCase)))
                findings.Add(new(ContactStatus.Different, "Antworten gehen an eine andere Adresse. Diese ist bei der passenden gespeicherten Person nicht als Alternative hinterlegt.",
                    candidate + " · Antwort: " + reply, "Prüfe vor der Antwort die vollständige Zieladresse."));
        }
        if (!complete) findings.Add(new(ContactStatus.Incomplete, "Adressbuch oder Nachrichtenkopf stand nur teilweise zur Verfügung.", candidate, "Öffne Nachricht und Adressbuch erneut, wenn du mehr Informationen brauchst."));
        return findings.ToArray();
    }

    private static string Compare(string address, IEnumerable<MailContact> contacts) =>
        string.Join(" · ", new[] { address }.Concat(contacts.SelectMany(contact => contact.Emails).Distinct(StringComparer.OrdinalIgnoreCase).Take(8)));

    private static bool SimilarAddress(string left, string right)
    {
        if (left.Equals(right, StringComparison.OrdinalIgnoreCase)) return false;
        var leftAt = left.LastIndexOf('@');
        var rightAt = right.LastIndexOf('@');
        var firstName = left[..leftAt].ToLowerInvariant();
        var secondName = right[..rightAt].ToLowerInvariant();
        var firstDomain = Domain(left[(leftAt + 1)..]);
        var secondDomain = Domain(right[(rightAt + 1)..]);
        if (firstDomain == secondDomain)
            return firstName.Length >= 5 && Near(firstName, secondName);
        if (!firstName.Equals(secondName, StringComparison.OrdinalIgnoreCase)) return false;
        return firstDomain.Length >= 6 && (Near(firstDomain, secondDomain) || LocalLinkWatcher.FoldConfusableLetters(firstDomain) == LocalLinkWatcher.FoldConfusableLetters(secondDomain));
    }

    private static string Domain(string value)
    {
        try { value = new IdnMapping().GetUnicode(value); }
        catch (ArgumentException) { }
        return value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    private static bool Near(string left, string right)
    {
        if (LocalLinkWatcher.LevenshteinAtMostOne(left, right)) return true;
        if (left.Length != right.Length) return false;
        var index = 0;
        while (index < left.Length && left[index] == right[index]) index++;
        return index + 1 < left.Length && left[index] == right[index + 1] && left[index + 1] == right[index] &&
            left.AsSpan(index + 2).SequenceEqual(right.AsSpan(index + 2));
    }
}

