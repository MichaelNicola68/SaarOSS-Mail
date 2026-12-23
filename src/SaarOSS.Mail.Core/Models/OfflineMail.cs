// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Models;

public sealed record OfflineLimits
{
    public const long GiB = 1024L * 1024 * 1024;
    public long MaximumBytes { get; init; } = 5 * GiB;
    public long MaximumAccountBytes { get; init; } = 2 * GiB;
    public long MaximumAttachmentBytes { get; init; } = GiB;
    public int MaximumOneAttachmentBytes { get; init; } = 10 * 1024 * 1024;
    public int MaximumMessageBytes { get; init; } = 8 * 1024 * 1024;
    public int RetentionDays { get; init; } = 90;

    public OfflineLimits Normalize() => this with
    {
        MaximumBytes = Math.Clamp(MaximumBytes, GiB, 500 * GiB),
        MaximumAccountBytes = Math.Clamp(MaximumAccountBytes, 1024 * 1024, 500 * GiB),
        MaximumAttachmentBytes = Math.Clamp(MaximumAttachmentBytes, 0, 100 * GiB),
        MaximumOneAttachmentBytes = Math.Clamp(MaximumOneAttachmentBytes, 0, 20 * 1024 * 1024),
        MaximumMessageBytes = Math.Clamp(MaximumMessageBytes, 64 * 1024, 48 * 1024 * 1024),
        RetentionDays = Math.Clamp(RetentionDays, 0, 3650)
    };
}

public sealed record OfflineFolder(string AccountId, string Path, MailboxRole Role, bool Enabled = true,
    bool SaveAttachments = false, uint UidValidity = 0, DateTimeOffset? LastComplete = null, DateTimeOffset? LastAttempt = null,
    OfflineSyncState Status = OfflineSyncState.Never, int? ServerCount = null)
{
    public string? PageCopyOwner { get; init; }
}

public enum OfflineSyncState { Never, Running, Complete, Partial, Failed }
public enum OfflineAvailability { HeadersOnly, Content, OpenPgp }

public sealed record OfflineMailHeader(MailSummary Summary, DateTimeOffset StoredAt, OfflineAvailability Availability,
    string[] AvailableAttachments, bool Stale = false)
{
    public bool PartialText { get; init; }
}

public sealed record OfflineMailBody(SafeMessageContent? SafeText, MessageSafetyReport? SafetyHeaders, byte[]? CipherMime = null);

public sealed record OfflineAttachment(string Part, byte[] Content, string Sha256);

public sealed record OfflineSearch(string Text = "", string? AccountId = null, string? Folder = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, bool? Read = null, bool? Flagged = null,
    bool? Attachments = null, int Limit = 200, bool IncludeBody = true);

public sealed record OfflineSearchResult(OfflineMailHeader[] Messages, int Examined, int HeadersOnly,
    int OpenPgpNotSearched, int TotalMatches);

public readonly record struct OfflinePageCursor(DateTimeOffset Date, uint UidValidity, uint Uid) : IComparable<OfflinePageCursor>
{
    public static OfflinePageCursor From(MailSummary item) => new(item.Date, item.UidValidity, item.Uid);
    public int CompareTo(OfflinePageCursor other) => (Date, UidValidity, Uid).CompareTo((other.Date, other.UidValidity, other.Uid));
}

public readonly record struct OfflineFolderScope(string AccountId, string Path);

public readonly record struct OfflineArchiveCursor(OfflinePageCursor Order, string AccountId, string Folder) : IComparable<OfflineArchiveCursor>
{
    public static OfflineArchiveCursor From(MailSummary item) => new(OfflinePageCursor.From(item), item.AccountId, item.FolderPath);

    public int CompareTo(OfflineArchiveCursor other)
    {
        var existingOrder = Order.CompareTo(other.Order);
        if (existingOrder != 0) return existingOrder;
        var accountOrder = StringComparer.Ordinal.Compare(AccountId, other.AccountId);
        return accountOrder != 0 ? accountOrder : StringComparer.Ordinal.Compare(Folder, other.Folder);
    }
}

public sealed record OfflineStatistics(int Messages, int Attachments, long DiskBytes, long ProtectedBytes,
    long AttachmentBytes, int EnabledFolders);

public sealed record OfflineCleanup(string? AccountId, string? Folder, bool AttachmentsOnly,
    int Messages, int Attachments, long Bytes, string Revision);
