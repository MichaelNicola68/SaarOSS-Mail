// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public enum ContactField
{
    GivenName, Surname, DisplayName, Title, Company, Department, JobTitle, Email, PrivatePhone, BusinessPhone, Mobile,
    Postal, Website, Birthday, Notes, Photo, Categories, Groups, Favorite
}

public static class ContactChanges
{
    public static AddressBookDocument Merge(AddressBookDocument book, MailContact first, MailContact second,
        IReadOnlySet<ContactField> useSecond, bool combineEmail)
    {
        if (first.Id == second.Id || first.AccountId != second.AccountId ||
            !book.Contacts.Any(item => item.Id == first.Id) || !book.Contacts.Any(item => item.Id == second.Id))
            throw new InvalidOperationException("Führe nur zwei verschiedene Kontakte im selben Adressbuch zusammen.");
        T Keep<T>(ContactField field, T left, T right) => useSecond.Contains(field) ? right : left;
        var merged = AddressBookRules.Prepare(first with
        {
            GivenName = Keep(ContactField.GivenName, first.GivenName, second.GivenName),
            Surname = Keep(ContactField.Surname, first.Surname, second.Surname),
            DisplayName = Keep(ContactField.DisplayName, first.DisplayName, second.DisplayName),
            Title = Keep(ContactField.Title, first.Title, second.Title),
            Company = Keep(ContactField.Company, first.Company, second.Company),
            Department = Keep(ContactField.Department, first.Department, second.Department),
            JobTitle = Keep(ContactField.JobTitle, first.JobTitle, second.JobTitle),
            Emails = combineEmail ? first.Emails.Concat(second.Emails).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : Keep(ContactField.Email, first.Emails, second.Emails),
            PreferredEmail = Keep(ContactField.Email, first.PreferredEmail, second.PreferredEmail),
            PrivatePhone = Keep(ContactField.PrivatePhone, first.PrivatePhone, second.PrivatePhone),
            BusinessPhone = Keep(ContactField.BusinessPhone, first.BusinessPhone, second.BusinessPhone),
            Mobile = Keep(ContactField.Mobile, first.Mobile, second.Mobile),
            PostalAddresses = Keep(ContactField.Postal, first.PostalAddresses, second.PostalAddresses),
            Website = Keep(ContactField.Website, first.Website, second.Website),
            Birthday = Keep(ContactField.Birthday, first.Birthday, second.Birthday),
            Notes = Keep(ContactField.Notes, first.Notes, second.Notes),
            Photo = Keep(ContactField.Photo, first.Photo, second.Photo),
            Categories = Keep(ContactField.Categories, first.Categories, second.Categories),
            GroupIds = Keep(ContactField.Groups, first.GroupIds, second.GroupIds),
            Favorite = Keep(ContactField.Favorite, first.Favorite, second.Favorite),
            Modified = DateTimeOffset.UtcNow
        });
        return book with { Contacts = book.Contacts.Where(item => item.Id != second.Id).Select(item => item.Id == first.Id ? merged : item).ToArray() };
    }

    public static AddressBookDocument RemoveGroup(AddressBookDocument book, Guid id) => book with
    {
        Groups = book.Groups.Where(group => group.Id != id).ToArray(),
        Contacts = book.Contacts.Select(contact => contact.GroupIds.Contains(id)
            ? contact with { GroupIds = contact.GroupIds.Where(group => group != id).ToArray(), Modified = DateTimeOffset.UtcNow } : contact).ToArray()
    };

    public static (string[] Addresses, int DuplicateCount) Recipients(IEnumerable<string> selected, string? senderAccount,
        IEnumerable<MailContact> selectedContacts)
    {
        var permitted = selectedContacts.Where(contact => AddressBookRules.VisibleInAccount(contact.AccountId, senderAccount))
            .SelectMany(contact => contact.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicate = 0;
        foreach (var address in selected)
        {
            var normalized = AddressBookRules.CanonicalEmail(address);
            if (normalized is null || !permitted.Contains(normalized))
                throw new InvalidDataException("Mindestens eine Adresse gehört nicht zur ausdrücklich auswählbaren Kontaktliste.");
            if (!addresses.Add(normalized)) duplicate++;
        }
        return (addresses.ToArray(), duplicate);
    }
}

