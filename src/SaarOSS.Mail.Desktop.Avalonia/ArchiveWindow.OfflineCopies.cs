// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private const int LocalPageSize = 50;
    private readonly Dictionary<OfflineFolderScope, OfflineFolder> _cachedFolders = [];
    private readonly HashSet<OfflineFolderScope> _incompleteCopies = [];
    private string? _cacheNotice;

    private static string PageCopyOwner(AccountConfig account) =>
        System.Text.Json.JsonSerializer.Serialize(new[]
        {
            AccountManagement.Host(account.ImapHost), string.IsNullOrEmpty(account.ImapLogin) ? account.Email : account.ImapLogin
        });

    private static bool CacheProblem(Exception error) => ComposeProblem(error) || error is
        Microsoft.Data.Sqlite.SqliteException or MailboxRequestException or MailboxChangedException or
        MailKit.ProtocolException or MailKit.CommandException or System.Net.Sockets.SocketException or TimeoutException;

    private async Task LoadCachedProfileAsync()
    {
        try
        {
            var store = OfflineStore;
            var folders = await Task.Run(store.Folders);
            if (_closing) return;
            foreach (var account in _liveAccounts)
            {
                var matching = folders.Where(folder => folder.AccountId == account.Id && folder.UidValidity != 0 &&
                    (folder.PageCopyOwner == PageCopyOwner(account) || folder.PageCopyOwner is null && folder.LastComplete is not null))
                    .ToArray();
                if (matching.Length == 0) continue;
                _liveFolders[account.Id] = matching.Select(folder => new MailboxFolder(folder.Path, folder.Role, true, true)).ToArray();
                foreach (var folder in matching) _cachedFolders[new(account.Id, folder.Path)] = folder;
            }
            await LoadCachedScopeAsync();
        }
        catch (Exception error) when (CacheProblem(error))
        {
            _cacheNotice = "Geschützte lokale Kopien konnten nicht geöffnet werden";
        }
    }

    private async Task LoadCachedScopeAsync(bool reset = false)
    {
        var revision = _navigationRevision;
        try
        {
            foreach (var key in LiveScope())
            {
                if (!_cachedFolders.TryGetValue(key, out var folder) ||
                    _livePages.TryGetValue(key, out var loaded) && (!reset || !loaded.FromCache)) continue;
                var page = await ReadCachedPageAsync(folder, null);
                if (_closing || _archive is not null || revision != _navigationRevision) return;
                if (_livePages.TryGetValue(key, out var current) && !current.FromCache) continue;
                _livePages[key] = page;
            }
        }
        catch (Exception error) when (CacheProblem(error))
        {
            _cacheNotice = "Geschützte lokale Kopien konnten nicht geöffnet werden";
        }
    }

    private async Task<bool> LoadMoreCachedAsync()
    {
        var pages = LiveScope().Select(key => (Key: key, Page: _livePages.GetValueOrDefault(key)))
            .Where(item => item.Page?.CachedAfter is not null && _cachedFolders.ContainsKey(item.Key)).ToArray();
        if (pages.Length == 0) return false;
        var revision = _navigationRevision;
        try
        {
            foreach (var (key, previous) in pages)
            {
                var page = await ReadCachedPageAsync(_cachedFolders[key], previous!.CachedAfter);
                if (_closing || _archive is not null || revision != _navigationRevision) return true;
                if (!ReferenceEquals(previous, _livePages.GetValueOrDefault(key))) continue;
                var rows = previous.Rows.Concat(page.Rows).DistinctBy(row => row.Identity).TakeLast(500).ToArray();
                _livePages[key] = page with { Rows = rows };
            }
        }
        catch (Exception error) when (CacheProblem(error))
        {
            _cacheNotice = "Weitere lokale Kopien konnten nicht geöffnet werden";
        }
        ApplyLiveRows();
        return true;
    }

    private async Task<LiveFolderPage> ReadCachedPageAsync(OfflineFolder folder, OfflinePageCursor? after)
    {
        var mailbox = new MailboxIdentity(folder.AccountId, folder.Path, folder.UidValidity);
        var store = OfflineStore;
        var result = await Task.Run(() => store.ReadCurrentPage(mailbox, after, LocalPageSize + 1));
        var rows = result.Messages.Take(LocalPageSize).Select(header => header.Summary).ToArray();
        return new(mailbox, rows, null, null, FromCache: true,
            CachedAfter: result.Messages.Length > LocalPageSize ? OfflinePageCursor.From(rows[^1]) : null);
    }

    private async Task SaveLivePageCopiesAsync(AccountConfig account, ReadOnlyPage page, uint? olderThan,
        CancellationToken token, CertificateConsentPrompt? prompt)
    {
        if (_transport is not IOfflineMailboxTransport transport) return;
        var key = new OfflineFolderScope(account.Id, page.Mailbox.Path);
        var role = _liveFolders.GetValueOrDefault(account.Id)?.FirstOrDefault(folder => folder.Path == key.Path)?.Role ?? MailboxRole.Custom;
        var folder = new OfflineFolder(key.AccountId, key.Path, role, Enabled: false, UidValidity: page.Mailbox.Validity)
        {
            PageCopyOwner = PageCopyOwner(account)
        };
        try
        {
            var sync = new OfflineSynchronizer(OfflineStore);
            var limits = _mailPreferences.OfflineStorage ?? new OfflineLimits();
            _activity.Text = "Neue Nachrichten werden verschlüsselt für das Offline-Lesen gespeichert · " + account.DisplayName;
            var complete = await Task.Run(() => sync.SaveDisplayedPageAsync(folder, page.Rows, olderThan,
                page.OlderThan, limits, ct => transport.OpenOfflineSourceAsync(account, key.Path, ct, prompt), token), token);
            token.ThrowIfCancellationRequested();
            _cachedFolders[key] = folder;
            if (complete) _incompleteCopies.Remove(key);
            else _incompleteCopies.Add(key);
            _cacheNotice = _incompleteCopies.Count == 0 ? null : "Einige Nachrichten sind offline nur teilweise verfügbar";
        }
        catch (Exception error) when (!token.IsCancellationRequested && (CacheProblem(error) || error is OperationCanceledException))
        {
            _incompleteCopies.Add(key);
            _cacheNotice = "Einige Nachrichten konnten nicht als lokale Kopie gespeichert werden";
        }
    }

    private async Task<(OfflineAvailability Availability, OfflineMailBody? Body)?> ReadCachedBodyAsync(
        AccountConfig account, MessageIdentity identity, CancellationToken token, bool original = false)
    {
        if (!_cachedFolders.TryGetValue(new(identity.Mailbox.AccountId, identity.Mailbox.Path), out var folder) ||
            identity.Mailbox.Validity != folder.UidValidity ||
            folder.PageCopyOwner is { } owner && owner != PageCopyOwner(account)) return null;
        var store = OfflineStore;
        try
        {
            return await Task.Run<(OfflineAvailability, OfflineMailBody?)?>(() =>
            {
                var header = store.Header(identity);
                if (header is null || header.Stale || header.Availability == OfflineAvailability.HeadersOnly) return null;
                var body = header.Availability == OfflineAvailability.Content || original ? store.Body(identity) : null;
                return (header.Availability, body);
            }, token);
        }
        catch (Exception error) when (CacheProblem(error))
        {
            _cacheNotice = "Geschützter Nachrichteninhalt konnte lokal nicht geöffnet werden";
            return null;
        }
    }

    private async Task UpdateReadCopyAsync(MailSummary summary)
    {
        summary.IsRead = true;
        var key = new OfflineFolderScope(summary.AccountId, summary.FolderPath);
        if (_unread.TryGetValue(key, out var unread) && unread > 0)
        {
            _unread[key] = unread - 1;
            if (_livePages.TryGetValue(key, out var page) && page.KnownUnread == unread && page.Identity == summary.Identity.Mailbox)
                _livePages[key] = page with { KnownUnread = unread - 1 };
        }
        if (!_cachedFolders.ContainsKey(key)) return;
        try
        {
            var store = OfflineStore;
            await Task.Run(() => store.MarkRead(summary.Identity));
        }
        catch (Exception error) when (CacheProblem(error))
        {
            _cacheNotice = "Der Gelesenstatus konnte lokal nicht gespeichert werden";
        }
    }
}
