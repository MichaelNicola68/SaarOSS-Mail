// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed class SmartMailboxIndex
{
    public const int MaximumMessages = 20_000;
    public const int MaximumSources = 400;
    public const int PageSize = 20;
    private readonly Dictionary<SmartSourceKey, SourceMessages> _sources = [];

    public sealed class SourceMessages
    {
        internal readonly Dictionary<MessageIdentity, MailSummary> Entries = [];
        public uint Validity { get; internal set; }
        public int NextOffset { get; internal set; }
        public bool HasOlder { get; internal set; }
        public MailboxActionSupport? Support { get; internal set; }
        public int Count => Entries.Count;
        public bool MayBeIncomplete { get; internal set; }
    }

    public int Count { get; private set; }
    public SourceMessages? Get(SmartSourceKey key) => _sources.GetValueOrDefault(key);

    public bool Apply(SmartSourceKey source, MailSummaryPage page, bool append)
    {
        if (page.UidValidity == 0 || page.Messages.Any(item => item.Uid == 0 ||
                item.AccountId != source.AccountId || item.FolderPath != source.Path || item.UidValidity != page.UidValidity))
            throw new MailboxChangedException();
        var previous = Get(source);
        if (append && previous?.Validity != page.UidValidity)
        {
            Remove(source);
            return false;
        }
        var state = append ? previous! : new SourceMessages { Validity = page.UidValidity };
        var remaining = MaximumMessages - Count + (append ? 0 : previous?.Count ?? 0);
        if (page.Messages.Select(item => item.Identity).Distinct().Count(id => !state.Entries.ContainsKey(id)) > remaining)
        {
            if (previous is not null) previous.MayBeIncomplete = true;
            return false;
        }
        if (!append) Remove(source);
        var before = state.Count;
        foreach (var message in page.Messages) state.Entries[message.Identity] = message;
        state.NextOffset = page.NextOffset;
        state.HasOlder = page.HasOlderMessages;
        state.Support = page.ActionSupport ?? state.Support;
        _sources[source] = state;
        Count += state.Count - before;
        return true;
    }

    public bool Owns(MessageIdentity id) => _sources.TryGetValue(new(id.Mailbox.AccountId, id.Mailbox.Path), out var state)
        && state.Validity == id.Mailbox.Validity && state.Entries.ContainsKey(id);

    public MailSummary? Message(MessageIdentity id) => Get(new(id.Mailbox.AccountId, id.Mailbox.Path))?.Entries.GetValueOrDefault(id);

    public void RemoveMessage(MessageIdentity id)
    {
        if (Get(new(id.Mailbox.AccountId, id.Mailbox.Path)) is { } state && state.Entries.Remove(id))
        {
            Count--;
            // Ein Entfall kann den Seitenversatz verschieben. Ein erneuter Abruf stellt die Grenze wieder her.
            state.NextOffset = 0;
            state.HasOlder = state.MayBeIncomplete = true;
        }
    }

    public IReadOnlyList<uint> Retained(SmartSourceKey key) =>
        Get(key)?.Entries.Keys.Select(id => id.Uid).ToArray() ?? [];

    public MailSummary[] Rows(IEnumerable<SmartSourceKey> sources, SmartCriteria criterion, SmartCriteria? extra = null) =>
        sources.Distinct().Where(_sources.ContainsKey).SelectMany(key => _sources[key].Entries.Values)
            .Where(item => criterion.Matches(item) && (extra is null || extra.Matches(item)))
            .OrderByDescending(item => item.Date).ThenBy(item => item.AccountId, StringComparer.Ordinal)
            .ThenBy(item => item.FolderPath, StringComparer.Ordinal).ThenByDescending(item => item.Uid).ToArray();

    public void Remove(SmartSourceKey source)
    {
        if (_sources.Remove(source, out var previous)) Count -= previous.Count;
    }

    public void RetainSources(IEnumerable<SmartSourceKey> sources)
    {
        var allowed = sources.ToHashSet();
        foreach (var key in _sources.Keys.Where(key => !allowed.Contains(key)).ToArray()) Remove(key);
    }
}

