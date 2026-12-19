// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class ContactRestore
{
    public static (AddressBookDocument Book, int Added, int GroupsAdded, int Conflicts, int Unassigned)
        Merge(AddressBookDocument current, AddressBookDocument imported, Func<string, string> bound)
    {
        AddressBookRules.Validate(imported);
        var groups = current.Groups.ToList();
        var contacts = current.Contacts.ToList();
        var mappedGroups = new Dictionary<Guid, Guid>();
        var emailKeys = contacts.SelectMany(contact => contact.Emails.Select(email => (contact.AccountId, email.ToUpperInvariant()))).ToHashSet();
        var ids = contacts.Select(contact => contact.Id).ToHashSet();
        var conflicts = 0;
        var unassigned = 0;
        string? Scope(string? id) => id is null ? null : bound(id);
        foreach (var group in imported.Groups)
        {
            var scope = Scope(group.AccountId);
            if (scope == "") { unassigned++; continue; }
            var existing = groups.FirstOrDefault(item => item.AccountId == scope && item.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { mappedGroups[group.Id] = existing.Id; conflicts++; continue; }
            var copy = group with { Id = Guid.NewGuid(), AccountId = scope };
            groups.Add(copy);
            mappedGroups[group.Id] = copy.Id;
        }
        foreach (var contact in imported.Contacts)
        {
            var scope = Scope(contact.AccountId);
            if (scope == "") { unassigned++; continue; }
            var keys = contact.Emails.Select(email => (scope, email.ToUpperInvariant())).ToArray();
            if (ids.Contains(contact.Id) || keys.Any(emailKeys.Contains)) { conflicts++; continue; }
            emailKeys.UnionWith(keys);
            ids.Add(contact.Id);
            contacts.Add(contact with { AccountId = scope,
                GroupIds = contact.GroupIds.Where(mappedGroups.ContainsKey).Select(id => mappedGroups[id]).Distinct().ToArray() });
        }
        var preferences = imported.Preferences;
        if (preferences.LastScope is { Length: > 0 } lastScope && lastScope != AddressBookPreferences.AllBooks)
            preferences = preferences with { LastScope = bound(lastScope) };
        var result = current with { Contacts = contacts.ToArray(), Groups = groups.ToArray(),
            Preferences = current.Revision == Guid.Empty ? preferences : current.Preferences };
        AddressBookRules.Validate(result);
        return (result, contacts.Count - current.Contacts.Length, groups.Count - current.Groups.Length, conflicts, unassigned);
    }
}

