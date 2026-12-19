// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record SmartBatchPlan(AccountConfig Account, MailboxSnapshot Source, MailboxTarget? Target, MailboxRole? ExpectedRole = null);
public sealed record SmartBatchOutcome(SmartBatchPlan Plan, MailboxBatchResult Result);

public static class SmartMailboxBatch
{
    public static MailboxSnapshot[] Group(IEnumerable<MessageIdentity> selection) => selection.Distinct()
        .GroupBy(item => new SmartSourceKey(item.Mailbox.AccountId, item.Mailbox.Path))
        .OrderBy(group => group.Key.AccountId, StringComparer.Ordinal).ThenBy(group => group.Key.Path, StringComparer.Ordinal)
        .Select(group =>
        {
            var identity = group.First().Mailbox;
            if (group.Any(item => item.Mailbox != identity)) throw new MailboxChangedException();
            return new MailboxSnapshot(identity, group.Select(item => item.Uid));
        }).ToArray();

    public static async Task<SmartBatchOutcome[]> ExecuteAsync(IReadOnlyList<SmartBatchPlan> plans,
        Func<SmartBatchPlan, bool> current, Func<SmartBatchPlan, CancellationToken, Task<MailboxBatchResult>> execute,
        IProgress<int>? progress, CancellationToken token)
    {
        var results = new List<SmartBatchOutcome>();
        var blockedSources = new HashSet<MailboxIdentity>();
        var processed = 0;
        foreach (var plan in plans)
        {
            var total = plan.Source.Uids.Count;
            MailboxBatchResult result;
            if (token.IsCancellationRequested)
                result = new(total, Cancelled: true);
            else if (blockedSources.Contains(plan.Source.Mailbox))
                result = new(total, Detail: "Ein vorheriger Abschnitt dieses Quellordners wurde nicht vollständig bestätigt.");
            else if (plan.Account.Paused || plan.Account.Id != plan.Source.Mailbox.AccountId ||
                plan.Target is { } target && (target.AccountId != plan.Account.Id || target.Path == plan.Source.Mailbox.Path) || !current(plan))
                result = new(total, Detail: "Quelle, Konto oder Ziel stimmen nicht mehr mit der bestätigten Vorschau überein.");
            else
            {
                try
                {
                    result = await execute(plan, token);
                    if (result.Total != total || result.Confirmed < 0 || result.Missing < 0 || result.Uncertain < 0 || result.NotAttempted < 0)
                        throw new InvalidDataException();
                }
                catch (MailboxRequestException error) { result = new(total, Detail: error.Message); }
                catch (MailboxChangedException error) { result = new(total, Detail: error.Message); }
                catch (Exception)
                {
                    result = new(total, Uncertain: total, Cancelled: token.IsCancellationRequested,
                        Detail: "Die Serverantwort war unklar. Diese Aktion wurde nicht wiederholt.");
                }
            }
            if (!result.Complete) blockedSources.Add(plan.Source.Mailbox);
            results.Add(new(plan, result));
            processed += total;
            progress?.Report(processed);
        }
        return results.ToArray();
    }
}

