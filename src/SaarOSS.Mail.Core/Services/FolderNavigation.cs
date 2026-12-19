// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;

namespace SaarOSS.Mail.Services;

public enum NavigationFolderRole { Inbox, Drafts, Outbox, Sent, Important, Archive, Spam, Trash }

public sealed record FolderNavigationSettings(string[]? PersonalOrder = null, string? OutboxPath = null);
public sealed record NavigationFolder(MailboxFolder Folder, NavigationFolderRole? Role, bool Primary);

public static class FolderNavigation
{
    public const int Limit = 1000;
    private static readonly StringComparer GermanOrder = StringComparer.Create(CultureInfo.GetCultureInfo("de-DE"), true);

    public static NavigationFolder[] Order(IEnumerable<MailboxFolder> folders, FolderNavigationSettings settings)
    {
        var selectable = folders.Where(folder => folder.Selectable).DistinctBy(folder => folder.Path)
            .Select(folder => new NavigationFolder(folder, Role(folder, settings.OutboxPath), Primary: false)).ToArray();
        var rank = (settings.PersonalOrder ?? []).Distinct(StringComparer.Ordinal)
            .Select((path, index) => (path, index)).ToDictionary(item => item.path, item => item.index, StringComparer.Ordinal);
        var system = selectable.Where(item => item.Role.HasValue).GroupBy(item => item.Role!.Value).OrderBy(group => group.Key)
            .SelectMany(group => group.OrderByDescending(item => item.Folder.PreferredForNavigation)
                .ThenBy(item => item.Folder.Path, GermanOrder).ThenBy(item => item.Folder.Path, StringComparer.Ordinal)
                .Select((item, index) => item with { Primary = index == 0 }));
        var personal = selectable.Where(item => item.Role is null)
            .OrderBy(item => rank.GetValueOrDefault(item.Folder.Path, int.MaxValue))
            .ThenBy(item => item.Folder.Path, GermanOrder).ThenBy(item => item.Folder.Path, StringComparer.Ordinal);
        return [.. system, .. personal];
    }

    public static string[]? Move(IReadOnlyList<string> personal, string source, string destination, bool after)
    {
        if (source == destination || !personal.Contains(source, StringComparer.Ordinal) ||
            !personal.Contains(destination, StringComparer.Ordinal)) return null;
        var order = personal.ToList();
        order.Remove(source);
        order.Insert(order.IndexOf(destination) + (after ? 1 : 0), source);
        return order.SequenceEqual(personal, StringComparer.Ordinal) ? null : [.. order];
    }

    private static NavigationFolderRole? Role(MailboxFolder folder, string? outboxPath)
    {
        var role = folder.NavigationRole ?? (folder.Role switch
        {
            MailboxRole.Inbox => NavigationFolderRole.Inbox,
            MailboxRole.Drafts => NavigationFolderRole.Drafts,
            MailboxRole.Sent => NavigationFolderRole.Sent,
            MailboxRole.Archive => NavigationFolderRole.Archive,
            MailboxRole.Spam => NavigationFolderRole.Spam,
            MailboxRole.Trash => NavigationFolderRole.Trash,
            _ => (NavigationFolderRole?)null
        });
        return role ?? (folder.Path == outboxPath ? NavigationFolderRole.Outbox : null);
    }
}
