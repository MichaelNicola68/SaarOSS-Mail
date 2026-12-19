// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using MailKit;
using MailKit.Search;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public interface IMailboxSmartSearch
{
    Task<MailSummaryPage> SearchMailboxAsync(AccountConfig account, string path, MailboxRole expectedRole, SmartCriteria baseline, SmartCriteria search,
        CancellationToken token);
}

public sealed partial class MailService : IMailboxSmartSearch
{
    public const int SearchWindow = 1_000;
    public const int SearchResultsPerFolder = 100;
    public async Task<MailSummaryPage> SearchMailboxAsync(AccountConfig account, string path, MailboxRole expectedRole, SmartCriteria baseline, SmartCriteria search,
        CancellationToken token)
    {
        if (!baseline.IsValid() || !search.IsValid() || !baseline.IncludesAccount(account.Id) || !search.IncludesAccount(account.Id) ||
            baseline.FolderPath.Length > 0 && baseline.FolderPath != path || search.FolderPath.Length > 0 && search.FolderPath != path)
            throw new MailboxRequestException("Die Suche passt nicht zum bestätigten Konto und Ordner.");
        using var client = await ConnectImapAsync(account, token);
        var folder = await client.GetFolderAsync(path, token);
        var described = Describe(client, folder);
        RequireSelectable(described);
        if (described.Role != expectedRole) throw new MailboxChangedException();
        await folder.OpenAsync(FolderAccess.ReadOnly, token);
        var validity = folder.UidValidity;
        if (validity == 0 || !StringComparer.Ordinal.Equals(path, folder.FullName)) throw new MailboxChangedException();
        var support = await InspectActionSupportAsync(client, folder, token);
        var count = folder.Count;
        if (count == 0) return new([], false, validity, ActionSupport: support, ActualRole: described.Role);
        var first = Math.Max(0, count - SearchWindow);
        var candidates = await folder.FetchAsync(first, count - 1, MessageSummaryItems.UniqueId, token);
        EnsureMessageValidity(folder, validity);
        var allowed = candidates.Select(item => item.UniqueId).Where(id => id.IsValid && (id.Validity == 0 || id.Validity == validity))
            .Distinct().ToArray();
        if (allowed.Length == 0) return new([], count > 0, validity, ActionSupport: support, ActualRole: described.Role);
        var found = await folder.SearchAsync(allowed, ToSearchQuery(baseline).And(ToSearchQuery(search)), token);
        EnsureMessageValidity(folder, validity);
        var allowedIds = allowed.Select(id => id.Id).ToHashSet();
        var matches = found.Where(id => id.IsValid && (id.Validity == 0 || id.Validity == validity) && allowedIds.Contains(id.Id))
            .Select(id => id.Id).Distinct().OrderDescending().ToArray();
        var displayed = matches.Take(SearchResultsPerFolder).ToHashSet();
        var fetched = displayed.Count == 0 ? [] : await folder.FetchAsync(displayed.Select(id => new UniqueId(validity, id)).ToArray(),
            OverviewFields, token);
        EnsureMessageValidity(folder, validity);
        var rows = fetched.Where(item => item.UniqueId.IsValid && displayed.Contains(item.UniqueId.Id))
            .DistinctBy(item => item.UniqueId.Id).Select(item => ToMailSummary(account, path, validity, item)).ToArray();
        return new(rows, first > 0 || matches.Length > displayed.Count || allowed.Length != count - first ||
            rows.Length != displayed.Count || folder.Count != count, validity, ActionSupport: support, ActualRole: described.Role);
    }

    private static SearchQuery ToSearchQuery(SmartCriteria criteria)
    {
        var query = SearchQuery.All;
        if (criteria.Sender.Length > 0) query = query.And(SearchQuery.FromContains(criteria.Sender));
        if (criteria.Recipient.Length > 0) query = query.And(SearchQuery.ToContains(criteria.Recipient).Or(SearchQuery.CcContains(criteria.Recipient)));
        if (criteria.Subject.Length > 0) query = query.And(SearchQuery.SubjectContains(criteria.Subject));
        if (criteria.Text.Length > 0)
            query = query.And(SearchQuery.FromContains(criteria.Text).Or(SearchQuery.SubjectContains(criteria.Text))
                .Or(SearchQuery.ToContains(criteria.Text)).Or(SearchQuery.CcContains(criteria.Text)));
        if (criteria.Read == SmartReadStatus.Read) query = query.And(SearchQuery.Seen);
        if (criteria.Read == SmartReadStatus.Unread) query = query.And(SearchQuery.NotSeen);
        if (criteria.Flagged) query = query.And(SearchQuery.Flagged);
        // Der abschließende lokale Datumsfilter beachtet die Windows-/Systemzeitzone.
        if (criteria.FromDate is { } from && from > DateOnly.MinValue)
            query = query.And(SearchQuery.DeliveredAfter(from.AddDays(-1).ToDateTime(TimeOnly.MinValue)));
        if (criteria.ToDate is { } to && to < DateOnly.MaxValue.AddDays(-1))
            query = query.And(SearchQuery.DeliveredBefore(to.AddDays(2).ToDateTime(TimeOnly.MinValue)));
        return query;
    }

}
