// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class AddressBookRules
{
    public const int MaximumContacts = 20_000, MaximumGroups = 200, MaximumPhotosBytes = 10 * 1024 * 1024;

    public static bool VisibleInAccount(string? scope, string? account) => scope is null || account is not null && scope == account;

    public static string? CanonicalEmail(string? value)
    {
        if (value is null || value.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format))
            return null;
        try { return AccountManagement.Address(value); }
        catch (InvalidDataException) { return null; }
    }

    public static MailContact Prepare(MailContact value)
    {
        if (value.Emails is null || value.PreferredEmail is null) throw new InvalidDataException("Ungültige Kontaktadressen.");
        var emails = value.Emails.Select(email => CanonicalEmail(email) ?? throw new InvalidDataException("Eine E-Mail-Adresse ist ungültig."))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var preferred = value.PreferredEmail.Length == 0 ? "" : CanonicalEmail(value.PreferredEmail) ??
            throw new InvalidDataException("Die bevorzugte E-Mail-Adresse ist ungültig.");
        if (preferred.Length > 0 && !emails.Contains(preferred, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Wähle die bevorzugte Adresse aus der Adressliste des Kontakts.");
        var updated = value with { Emails = emails, PreferredEmail = preferred };
        ValidateContact(updated);
        return updated;
    }

    public static void Validate(AddressBookDocument document)
    {
        if (document is null || document.Contacts is null or { Length: > MaximumContacts } ||
            document.Groups is null or { Length: > MaximumGroups } || document.Preferences is not { } preferences ||
            !double.IsFinite(preferences.Width) || !double.IsFinite(preferences.Height) ||
            preferences.Width is < 560 or > 4000 || preferences.Height is < 380 or > 3000 ||
            !double.IsFinite(preferences.NavigationWidth) || !double.IsFinite(preferences.DetailRatio) ||
            preferences.NavigationWidth is < 0 or > 500 || preferences.DetailRatio is < 0 or > 5 ||
            preferences.LastScope is { Length: > 0 } lastScope && lastScope != AddressBookPreferences.AllBooks && !ValidId(lastScope))
            throw new InvalidDataException("Das Adressbuch enthält ungültige Daten oder überschreitet seine Größenlimits.");
        var groups = new Dictionary<Guid, ContactGroup>();
        var names = new HashSet<(string?, string)>();
        foreach (var group in document.Groups)
        {
            if (group is null || group.Id == Guid.Empty || !ValidId(group.AccountId) || !Text(group.Name, 80) ||
                string.IsNullOrWhiteSpace(group.Name) || group.Color is null || !AccountManagement.Colors.ContainsKey(group.Color) ||
                !groups.TryAdd(group.Id, group) || !names.Add((group.AccountId, group.Name.Trim().ToUpperInvariant())))
                throw new InvalidDataException("Eine Kontaktgruppe enthält eine ungültige oder doppelte Zuordnung.");
        }
        var ids = new HashSet<Guid>();
        long photos = 0;
        foreach (var contact in document.Contacts)
        {
            ValidateContact(contact);
            photos += contact.Photo?.Length ?? 0;
            if (!ids.Add(contact.Id) || photos > MaximumPhotosBytes ||
                contact.GroupIds.Any(id => !groups.TryGetValue(id, out var group) || group.AccountId != contact.AccountId))
                throw new InvalidDataException("Kontakte, Gruppen oder Fotos überschreiten ihre zulässigen Zuordnungen oder Größen.");
        }
    }

    public static void ValidateContact(MailContact contact)
    {
        if (contact is null || contact.Id == Guid.Empty || !ValidId(contact.AccountId) ||
            !Text(contact.GivenName, 120) || !Text(contact.Surname, 120) || !Text(contact.DisplayName, 180) ||
            !Text(contact.Title, 80) || !Text(contact.Company, 180) || !Text(contact.Department, 120) ||
            !Text(contact.JobTitle, 120) || !Text(contact.PrivatePhone, 80) || !Text(contact.BusinessPhone, 80) ||
            !Text(contact.Mobile, 80) || !Text(contact.Website, 512) || !Text(contact.Notes, 4096, multiline: true) ||
            contact.Emails is null or { Length: > 16 } || contact.Emails.Any(email => CanonicalEmail(email) is null) ||
            contact.Emails.Distinct(StringComparer.OrdinalIgnoreCase).Count() != contact.Emails.Length ||
            contact.PreferredEmail is null || contact.PreferredEmail.Length != 0 &&
                !contact.Emails.Contains(contact.PreferredEmail, StringComparer.OrdinalIgnoreCase) ||
            contact.GroupIds is null or { Length: > MaximumGroups } || contact.GroupIds.Distinct().Count() != contact.GroupIds.Length ||
            contact.Categories is null or { Length: > 20 } || contact.Categories.Any(category => !Text(category, 60)) ||
            contact.PostalAddresses is null or { Length: > 16 } || contact.PostalAddresses.Any(address => address is null ||
                !Enum.IsDefined(address.Kind) || !Text(address.Street, 180) || !Text(address.PostalCode, 30) ||
                !Text(address.City, 120) || !Text(address.Country, 120)) ||
            contact.Photo is { } photo && !ContactPhotoRules.IsNormalized(photo))
            throw new InvalidDataException("Mindestens ein Kontaktfeld ist ungültig oder zu groß.");
    }

    internal static bool ValidId(string? value) => value is null || value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Text(string? value, int limit, bool multiline = false) => value is not null && value.Length <= limit &&
        !value.Any(character => char.IsControl(character) && (!multiline || character is not ('\r' or '\n' or '\t')));
}

