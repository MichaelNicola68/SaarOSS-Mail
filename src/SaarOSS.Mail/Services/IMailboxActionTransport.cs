// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public interface IMailboxActionTransport
{
    Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, string path, CancellationToken token = default);
    Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role, CancellationToken token = default);
    Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot, MailboxAction action,
        MailboxTarget? target = null, IProgress<int>? progress = null, ICollection<MoveReceipt>? receipts = null,
        CancellationToken token = default, MailboxRole? expectedSource = null);
    Task<int?> GetUnreadCountAsync(AccountConfig account, string folderPath, CancellationToken cancellationToken = default);
}

public interface IMailboxTrashTransport
{
    Task<MailboxSnapshot> PreviewTrashPurgeAsync(AccountConfig account, string path, MailboxSnapshot? selection, CancellationToken token);
    Task<MailboxBatchResult> PurgeTrashAsync(AccountConfig account, TrashPurgeApproval approval, IProgress<int>? progress,
        CancellationToken token);
    Task<int> GetTrashCountAsync(AccountConfig account, string path);
}
