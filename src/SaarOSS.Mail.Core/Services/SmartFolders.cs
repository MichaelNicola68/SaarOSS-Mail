// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public enum SmartFolderKind { Inbox, Unread, Flagged, Sent, Drafts, Archive, Spam, Trash, All, Custom }
public enum SmartReadStatus { Any, Unread, Read }

public sealed record SmartCriteria
{
    // Null erfasst alle Konten. Ein leeres Feld erfasst ausdrücklich keines.
    public string[]? AccountIds { get; init; }
    public string Sender { get; init; } = "";
    public string Recipient { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Text { get; init; } = "";
    public DateOnly? FromDate { get; init; }
    public DateOnly? ToDate { get; init; }
    public SmartReadStatus Read { get; init; }
    public bool Flagged { get; init; }
    public bool Attachments { get; init; }
    public string FolderPath { get; init; } = "";

    public bool IncludesAccount(string id) => AccountIds is null || AccountIds.Contains(id, StringComparer.Ordinal);

    public bool Matches(MailSummary item)
    {
        var date = FromDate is not null || ToDate is not null ? DateOnly.FromDateTime(item.Date.LocalDateTime) : default;
        return IncludesAccount(item.AccountId) && (FolderPath.Length == 0 || FolderPath == item.FolderPath) &&
            (Read == SmartReadStatus.Any || (Read == SmartReadStatus.Read) == item.IsRead) &&
            (!Flagged || item.IsFlagged) && (!Attachments || item.HasAttachments) &&
            (FromDate is null || date >= FromDate) && (ToDate is null || date <= ToDate) &&
            (Contains(item.Sender, Sender) || Contains(item.SenderAddress, Sender)) &&
            Contains(item.Recipients, Recipient) && Contains(item.Subject, Subject) &&
            (Contains(item.Sender, Text) || Contains(item.SenderAddress, Text) || Contains(item.Subject, Text) || Contains(item.Recipients, Text));
    }

    private static bool Contains(string value, string filter) =>
        filter.Length == 0 || value.Contains(filter, StringComparison.OrdinalIgnoreCase);

    public bool IsValid() => SafeText(Sender, 160) && SafeText(Recipient, 160) && SafeText(Subject, 160) && SafeText(Text, 160) && SafeText(FolderPath, 512) &&
        Enum.IsDefined(Read) && (FromDate is null || ToDate is null || FromDate <= ToDate) &&
        (AccountIds is null || AccountIds.Length <= AccountManagement.Limit && AccountIds.All(id => SafeText(id, 128) && id.Length > 0));

    internal static bool SafeText(string? value, int max) => value is not null && value.Length <= max && !value.Any(char.IsControl);
}

public sealed record SmartFolderDefinition(Guid Id, string Name, SmartCriteria Criteria)
{
    public const int Limit = 40;
    public bool IsValid() => Id != Guid.Empty && SmartCriteria.SafeText(Name, 64) && Name.Trim().Length > 0 &&
        Criteria is not null && Criteria.IsValid();
}

public sealed record SmartFolder(string Title, SmartFolderKind Kind, string Scope, SmartFolderDefinition? Definition = null)
{
    public static IReadOnlyList<SmartFolder> BuiltIn { get; } =
    [
        new("Alle Posteingänge", SmartFolderKind.Inbox, "Vom Server bestätigte Posteingänge aktiver Konten."),
        new("Alle ungelesenen Nachrichten", SmartFolderKind.Unread, "Ungelesene Nachrichten aus auswählbaren Ordnern. Spam und Papierkorb bleiben außen vor."),
        new("Alle gekennzeichneten Nachrichten", SmartFolderKind.Flagged, "Gekennzeichnete Nachrichten. Spam und Papierkorb bleiben außen vor."),
        new("Alle gesendeten Nachrichten", SmartFolderKind.Sent, "Vom Server ausgewiesene Gesendet-Ordner."),
        new("Alle Entwürfe", SmartFolderKind.Drafts, "Serverentwürfe. Verschlüsselte lokale Entwürfe lassen sich im Nachrichteneditor öffnen."),
        new("Alle Archive", SmartFolderKind.Archive, "Vom Server ausgewiesene Archive."),
        new("Alle Spamordner", SmartFolderKind.Spam, "Vom Server ausgewiesene Spamordner je Konto."),
        new("Alle Papierkörbe", SmartFolderKind.Trash, "Vom Server ausgewiesene Papierkörbe. Endgültiges Löschen erfolgt im tatsächlichen Papierkorb eines Kontos."),
        new("Alle Nachrichten", SmartFolderKind.All, "Auswählbare Ordner aktiver Konten. Spam und Papierkorb bleiben außen vor.")
    ];

    public static SmartFolder Custom(SmartFolderDefinition value) =>
        new(value.Name, SmartFolderKind.Custom, "Virtuelle Ansicht mit lokal gespeicherten Regeln.", value);

    public bool IncludesFolder(MailboxFolder folder, SmartCriteria filter)
    {
        if (!folder.Selectable || folder.Path.Length == 0 ||
            filter.FolderPath.Length > 0 && !StringComparer.Ordinal.Equals(folder.Path, filter.FolderPath)) return false;
        return Kind switch
        {
            SmartFolderKind.Inbox => folder.Role == MailboxRole.Inbox,
            SmartFolderKind.Sent => folder.Role == MailboxRole.Sent,
            SmartFolderKind.Drafts => folder.Role == MailboxRole.Drafts,
            SmartFolderKind.Archive => folder.Role == MailboxRole.Archive,
            SmartFolderKind.Spam => folder.Role == MailboxRole.Spam,
            SmartFolderKind.Trash => folder.Role == MailboxRole.Trash,
            SmartFolderKind.Custom when filter.FolderPath.Length > 0 => true,
            _ => folder.Role is not (MailboxRole.Spam or MailboxRole.Trash or MailboxRole.Protected)
        };
    }

    public SmartCriteria BaseCriteria => Definition?.Criteria ?? Kind switch
    {
        SmartFolderKind.Unread => new() { Read = SmartReadStatus.Unread },
        SmartFolderKind.Flagged => new() { Flagged = true },
        _ => new()
    };
}

public readonly record struct SmartSourceKey(string AccountId, string Path);
public sealed record SmartSource(AccountConfig Account, MailboxFolder Folder)
{
    public SmartSourceKey Key => new(Account.Id, Folder.Path);
}

