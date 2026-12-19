// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Models;

public enum ContactAddressKind { Private, Business }

public sealed record PostalContactAddress(ContactAddressKind Kind, string Street, string PostalCode, string City, string Country)
{
    public override string ToString() => string.Join(", ", new[] { Street, $"{PostalCode} {City}".Trim(), Country }.Where(value => value.Length > 0));
}

public sealed record MailContact
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? AccountId { get; init; }
    public string GivenName { get; init; } = "";
    public string Surname { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Title { get; init; } = "";
    public string Company { get; init; } = "";
    public string Department { get; init; } = "";
    public string JobTitle { get; init; } = "";
    public string[] Emails { get; init; } = [];
    public string PreferredEmail { get; init; } = "";
    public string PrivatePhone { get; init; } = "";
    public string BusinessPhone { get; init; } = "";
    public string Mobile { get; init; } = "";
    public PostalContactAddress[] PostalAddresses { get; init; } = [];
    public string Website { get; init; } = "";
    public DateOnly? Birthday { get; init; }
    public string Notes { get; init; } = "";
    public byte[]? Photo { get; init; }
    public string[] Categories { get; init; } = [];
    public Guid[] GroupIds { get; init; } = [];
    public bool Favorite { get; init; }
    public DateTimeOffset Created { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Modified { get; init; } = DateTimeOffset.UtcNow;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Name => DisplayName.Length > 0 ? DisplayName : GivenName.Length + Surname.Length > 0 ? $"{GivenName} {Surname}".Trim() :
        Company.Length > 0 ? Company : Emails.FirstOrDefault() ?? "Unbenannter Kontakt";

    [System.Text.Json.Serialization.JsonIgnore]
    public string MainEmail => PreferredEmail.Length > 0 ? PreferredEmail : Emails.FirstOrDefault() ?? "";

    public override string ToString() => "Lokaler Kontakt";
}

public sealed record ContactGroup(Guid Id, string? AccountId, string Name, string Color = "", bool Distribution = false);
public sealed record AddressBookPreferences(double Width = 980, double Height = 670, bool GroupsExpanded = true, bool CategoriesExpanded = true)
{
    public const string AllBooks = "*";
    // null: keine gespeicherte Wahl, leer: gemeinsames Adressbuch, sonst Gesamtansicht oder Kontokennung.
    public string? LastScope { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public double NavigationWidth { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public double DetailRatio { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NavigationCollapsed { get; init; }
}
public sealed record AddressBookDocument
{
    public Guid Revision { get; init; }
    public MailContact[] Contacts { get; init; } = [];
    public ContactGroup[] Groups { get; init; } = [];
    public AddressBookPreferences Preferences { get; init; } = new();
}

