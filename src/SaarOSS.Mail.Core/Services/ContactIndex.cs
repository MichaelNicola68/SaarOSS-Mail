// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public readonly record struct AddressSuggestion(string Address, string Label, bool StoredContact);
public sealed record ContactDuplicate(MailContact Contact, string Reason);

public sealed class ContactIndex(IEnumerable<MailContact> contacts)
{
    private sealed record Entry(MailContact Contact, string SearchText);
    private readonly Entry[] _entries = contacts.Take(AddressBookRules.MaximumContacts)
        .Select(contact => new Entry(contact, string.Join("\n", new[] { contact.Name, contact.GivenName, contact.Surname, contact.Company,
            contact.Department, contact.JobTitle }.Concat(contact.Emails).Concat(contact.Categories)))).ToArray();

    public MailContact[] Search(string pattern, string? account, bool allScopes = false, Guid? group = null,
        string? category = null, bool favorite = false)
    {
        var query = pattern.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(12).ToArray();
        return _entries.Where(entry => (allScopes || AddressBookRules.VisibleInAccount(entry.Contact.AccountId, account)) &&
                (!favorite || entry.Contact.Favorite) && (group is null || entry.Contact.GroupIds.Contains(group.Value)) &&
                (category is null || entry.Contact.Categories.Contains(category, StringComparer.CurrentCultureIgnoreCase)) &&
                query.All(part => entry.SearchText.Contains(part, StringComparison.CurrentCultureIgnoreCase)))
            .Select(entry => entry.Contact).OrderBy(contact => contact.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public MailContact[] AccountContacts(string? account) => _entries.Where(entry => AddressBookRules.VisibleInAccount(entry.Contact.AccountId, account))
        .Select(entry => entry.Contact).ToArray();

    public ContactDuplicate[] FindDuplicates(MailContact candidate) =>
        _entries.Where(entry => entry.Contact.Id != candidate.Id).Select(entry =>
        {
            var contact = entry.Contact;
            var email = contact.Emails.Intersect(candidate.Emails, StringComparer.OrdinalIgnoreCase).Any();
            var name = candidate.Name != "Unbenannter Kontakt" && candidate.Name.Equals(contact.Name, StringComparison.CurrentCultureIgnoreCase);
            var phone = new[] { candidate.PrivatePhone, candidate.BusinessPhone, candidate.Mobile }.Any(value => value.Length > 0 &&
                new[] { contact.PrivatePhone, contact.BusinessPhone, contact.Mobile }.Any(other => SamePhone(value, other)));
            var reason = email ? "Gleiche E-Mail-Adresse" : phone ? "Übereinstimmende Telefonnummer" : name ? "Gleicher Anzeigename" : "";
            if (reason.Length > 0 && candidate.AccountId != contact.AccountId) reason += " in einem anderen Adressbuch";
            return new ContactDuplicate(contact, reason);
        }).Where(candidate => candidate.Reason.Length > 0).Take(40).ToArray();

    private static bool SamePhone(string left, string right)
    {
        var digits = new string(left.Where(char.IsAsciiDigit).ToArray());
        return digits.Length >= 7 && digits.SequenceEqual(right.Where(char.IsAsciiDigit));
    }

    public AddressSuggestion[] Suggest(string text, int caret, string? account, IEnumerable<string> history)
    {
        var input = RecipientCompletion.Prefix(text, caret);
        if (input.Length < 2) return [];
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AddressSuggestion>(6);
        foreach (var entry in _entries)
        {
            if (!AddressBookRules.VisibleInAccount(entry.Contact.AccountId, account) ||
                !entry.SearchText.Contains(input, StringComparison.CurrentCultureIgnoreCase)) continue;
            foreach (var address in entry.Contact.Emails.OrderByDescending(value => value == entry.Contact.MainEmail))
            {
                if (address.Equals(input, StringComparison.OrdinalIgnoreCase) || !shown.Add(address)) continue;
                result.Add(new(address, $"{entry.Contact.Name} · {address} · Adressbuch", true));
                if (result.Count == 6) return result.ToArray();
            }
        }
        foreach (var address in RecipientCompletion.Suggest(text, caret, history))
        {
            if (!shown.Add(address)) continue;
            result.Add(new(address, $"{address} · Versandverlauf", false));
            if (result.Count == 6) break;
        }
        return result.ToArray();
    }
}

