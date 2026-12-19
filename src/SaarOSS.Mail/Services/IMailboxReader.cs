// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public interface IMailboxReader
{
    Task<MailboxFolder[]> ListMailboxesAsync(AccountConfig account, CancellationToken token = default);
    Task<IReadOnlyDictionary<string, int?>> GetUnreadCountsAsync(AccountConfig account, IEnumerable<string> folderPaths,
        CancellationToken cancellationToken = default);
    async Task<(MailboxFolder[] Folders, IReadOnlyDictionary<string, int?> Unread)> ReadNavigationAsync(AccountConfig account, CancellationToken token)
    {
        var folders = await ListMailboxesAsync(account, token);
        var unread = await GetUnreadCountsAsync(account, folders.Where(folder => folder.Selectable).Select(folder => folder.Path), token);
        return (folders, unread);
    }

    Task<MailSummaryPage> LoadSummariesAsync(AccountConfig account, string folderPath, int skipNewest = 0, int limit = 20,
        CancellationToken cancellationToken = default, uint retainedValidity = 0, IReadOnlyList<uint>? retainedUids = null);
    Task<SafeMessageContent> LoadSafePlainTextAsync(AccountConfig account, string folderPath, uint uidValue,
        CancellationToken cancellationToken = default, uint uidValidity = 0);
    Task<MessageSafetyReport> AnalyzeHeadersAsync(AccountConfig account, string folderPath, uint uidValue,
        CancellationToken cancellationToken = default, uint uidValidity = 0);
}
