// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static partial class ContactTransferFiles
{
    public static ContactImportResult ImportVCard(byte[] input, string? scope)
    {
        var lines = new List<string>();
        var pending = new StringBuilder();
        foreach (var line in DecodeText(input).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (line.Length > 6 * 1024 * 1024) throw new InvalidDataException("Eine vCard-Zeile ist zu groß.");
            if (pending.Length > 0 && line.Length > 0 && line[0] is ' ' or '\t') pending.Append(line.AsSpan(1));
            else
            {
                if (pending.Length > 0) lines.Add(pending.ToString());
                pending.Clear().Append(line);
            }
            if (pending.Length > 6 * 1024 * 1024) throw new InvalidDataException("Ein vCard-Feld ist zu groß.");
        }
        if (pending.Length > 0) lines.Add(pending.ToString());
        var rows = new List<ContactImportRow>();
        List<string>? card = null;
        var rejected = 0;
        var ignoredPhotos = 0;
        foreach (var line in lines.Where(line => line.Length > 0))
        {
            if (line.Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase) && card is null) card = [];
            else if (line.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase) && card is not null)
            {
                if (rows.Count + rejected >= AddressBookRules.MaximumContacts) throw new InvalidDataException("Die vCard enthält zu viele Kontakte.");
                try { rows.Add(ReadCard(card, scope, ref ignoredPhotos)); }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException) { rejected++; }
                card = null;
            }
            else if (card is not null && card.Count < 250 && !line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
                card.Add(line);
            else throw new InvalidDataException("Die vCard-Struktur ist ungültig oder überschreitet das Feldlimit.");
        }
        if (card is not null || rows.Count + rejected == 0) throw new InvalidDataException("Die Datei enthält keine vollständige vCard.");
        return new(rows.ToArray(), rejected, ignoredPhotos);
    }

    private static ContactImportRow ReadCard(List<string> lines, string? scope, ref int ignoredPhotos)
    {
        var contact = new MailContact { AccountId = scope };
        List<string> emails = [];
        List<PostalContactAddress> addresses = [];
        byte[]? photo = null;
        string? version = null;
        foreach (var line in lines)
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) throw new InvalidDataException("Ein vCard-Feld ist ungültig.");
            var descriptor = line[..separator].Split(';');
            var key = descriptor[0].Split('.').Last().ToUpperInvariant();
            var value = line[(separator + 1)..];
            bool Has(string type) => descriptor.Skip(1).SelectMany(part => part.Split('=', ',', StringSplitOptions.TrimEntries))
                .Contains(type, StringComparer.OrdinalIgnoreCase);
            if (key == "PHOTO")
            {
                if (photo is not null) continue;
                try
                {
                    if (value.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase) ||
                        value.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase))
                        photo = Convert.FromBase64String(value[(value.IndexOf(',') + 1)..]);
                    else if (Has("BASE64") || Has("B")) photo = Convert.FromBase64String(value);
                    if (photo is null) ignoredPhotos++;
                    else ContactPhotoRules.Inspect(photo);
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException) { photo = null; ignoredPhotos++; }
                continue;
            }

            var plain = Unescape(value);
            string Part(string[] values, int index) => index < values.Length ? values[index] : "";
            switch (key)
            {
                case "VERSION": version = plain; break;
                case "FN": contact = contact with { DisplayName = plain }; break;
                case "N":
                    var name = SplitValues(value, ';');
                    contact = contact with { Surname = Part(name, 0), GivenName = Part(name, 1), Title = Part(name, 3) };
                    break;
                case "ORG":
                    var company = SplitValues(value, ';');
                    contact = contact with { Company = Part(company, 0), Department = Part(company, 1) };
                    break;
                case "TITLE": contact = contact with { JobTitle = plain }; break;
                case "EMAIL":
                    emails.Add(plain);
                    if (Has("PREF") && contact.PreferredEmail.Length == 0) contact = contact with { PreferredEmail = plain };
                    break;
                case "TEL":
                    if (plain.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) plain = plain[4..];
                    if (Has("CELL")) contact = contact with { Mobile = plain };
                    else if (Has("WORK")) contact = contact with { BusinessPhone = plain };
                    else contact = contact with { PrivatePhone = plain };
                    break;
                case "ADR":
                    var parts = SplitValues(value, ';');
                    addresses.Add(new(Has("WORK") ? ContactAddressKind.Business : ContactAddressKind.Private,
                        Part(parts, 2), Part(parts, 5), Part(parts, 3), Part(parts, 6)));
                    break;
                case "URL": contact = contact with { Website = plain }; break;
                case "BDAY": contact = contact with { Birthday = Birthday(plain) }; break;
                case "NOTE": contact = contact with { Notes = plain }; break;
                case "CATEGORIES": contact = contact with { Categories = SplitValues(value, ',') }; break;
                case "X-SAAROSS-FAVORITE": contact = contact with { Favorite = plain == "1" }; break;
            }
        }
        if (version is not ("3.0" or "4.0")) throw new InvalidDataException("Unterstützt werden vCard 3.0 und 4.0.");
        return new(AddressBookRules.Prepare(contact with { Emails = emails.ToArray(), PostalAddresses = addresses.ToArray() }), photo);
    }

    public static string ExportVCard(IEnumerable<MailContact> contacts)
    {
        var output = new StringBuilder();
        foreach (var contact in contacts)
        {
            Line("BEGIN:VCARD");
            Line("VERSION:4.0");
            Line("FN:" + Escape(contact.Name));
            Line($"N:{Escape(contact.Surname)};{Escape(contact.GivenName)};;{Escape(contact.Title)};");
            Line($"ORG:{Escape(contact.Company)};{Escape(contact.Department)}");
            Field("TITLE", contact.JobTitle);
            foreach (var address in contact.Emails) Field(address == contact.MainEmail ? "EMAIL;PREF=1" : "EMAIL", address);
            Field("TEL;TYPE=home;VALUE=text", contact.PrivatePhone);
            Field("TEL;TYPE=work;VALUE=text", contact.BusinessPhone);
            Field("TEL;TYPE=cell;VALUE=text", contact.Mobile);
            foreach (var address in contact.PostalAddresses)
                Line($"ADR;TYPE={(address.Kind == ContactAddressKind.Business ? "work" : "home")}:;;{Escape(address.Street)};{Escape(address.City)};;{Escape(address.PostalCode)};{Escape(address.Country)}");
            Field("URL", contact.Website);
            Field("NOTE", contact.Notes);
            if (contact.Birthday is { } birthday) Line($"BDAY:{birthday:yyyyMMdd}");
            if (contact.Categories.Length > 0) Line("CATEGORIES:" + string.Join(',', contact.Categories.Select(Escape)));
            if (contact.Favorite) Line("X-SAAROSS-FAVORITE:1");
            if (contact.Photo is { } photo) Line("PHOTO:data:image/png;base64," + Convert.ToBase64String(photo));
            Line("END:VCARD");
        }
        return output.ToString();

        void Field(string name, string value) { if (value.Length > 0) Line(name + ":" + Escape(value)); }
        void Line(string value)
        {
            var bytes = 0;
            Span<char> characters = stackalloc char[2];
            foreach (var rune in value.EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > 75) { output.Append("\r\n "); bytes = 1; }
                var count = rune.EncodeToUtf16(characters);
                output.Append(characters[..count]);
                bytes += rune.Utf8SequenceLength;
            }
            output.Append("\r\n");
            if (output.Length > MaximumInput) throw new InvalidDataException("Der Export überschreitet das Dateilimit.");
        }
    }

    private static string Escape(string value) => value.Replace(@"\", @"\\").Replace(";", @"\;").Replace(",", @"\,")
        .Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", @"\n");

    private static string Unescape(string value) => SplitValues(value, '\0')[0];

    private static string[] SplitValues(string value, char delimiter)
    {
        var values = new List<string>();
        var part = new StringBuilder();
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\\' && index + 1 < value.Length)
            {
                character = value[++index];
                part.Append(character is 'n' or 'N' ? '\n' : character);
            }
            else if (character == delimiter) { values.Add(part.ToString()); part.Clear(); }
            else part.Append(character);
        }
        values.Add(part.ToString());
        return values.ToArray();
    }
}

