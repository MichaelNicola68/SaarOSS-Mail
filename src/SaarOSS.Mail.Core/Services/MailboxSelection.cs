// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Services;

public sealed class MailboxSelection
{
    private readonly HashSet<MessageIdentity> _selected = [];
    private HashSet<uint>? _wholeFolderUids;

    public MailboxSnapshot? WholeFolder { get; private set; }
    public MessageIdentity? Anchor { get; private set; }
    public int Count => WholeFolder?.Uids.Count ?? _selected.Count;

    public bool Contains(MessageIdentity message) => WholeFolder is { } whole
        ? message.Mailbox == whole.Mailbox && _wholeFolderUids!.Contains(message.Uid)
        : _selected.Contains(message);

    public void Clear()
    {
        _selected.Clear();
        WholeFolder = null;
        _wholeFolderUids = null;
        Anchor = null;
    }

    public void SelectWhole(MailboxSnapshot snapshot)
    {
        Clear();
        if (snapshot.Uids.Count == 0) return;
        WholeFolder = snapshot;
        _wholeFolderUids = snapshot.Uids.ToHashSet();
    }

    public void SetVisible(IEnumerable<MessageIdentity> messages)
    {
        Clear();
        _selected.UnionWith(messages);
    }

    public void Toggle(MessageIdentity message, IReadOnlyList<MessageIdentity> visible)
    {
        if (!visible.Contains(message)) return;
        RestrictWholeToVisible(visible);
        if (!_selected.Remove(message)) _selected.Add(message);
        Anchor = message;
    }

    public void SelectRange(IReadOnlyList<MessageIdentity> visible, MessageIdentity end, bool additive, MessageIdentity? startingRow = null)
    {
        var anchor = Anchor ?? startingRow;
        int first = -1, last = -1;
        for (var index = 0; index < visible.Count; index++)
        {
            if (visible[index] == anchor) first = index;
            if (visible[index] == end) last = index;
        }
        if (last < 0) return;
        if (first < 0) first = last;
        Anchor = visible[first];
        RestrictWholeToVisible(visible);
        if (!additive) _selected.Clear();
        for (var index = Math.Min(first, last); index <= Math.Max(first, last); index++) _selected.Add(visible[index]);
    }

    public void Reconcile(MailboxIdentity? mailbox, IEnumerable<MessageIdentity> visible, bool filtered)
    {
        if (WholeFolder is { } whole && (filtered || whole.Mailbox != mailbox)) Clear();
        var current = visible.ToHashSet();
        _selected.IntersectWith(current);
        if (Anchor is MessageIdentity anchor && !current.Contains(anchor)) Anchor = null;
    }

    private void RestrictWholeToVisible(IEnumerable<MessageIdentity> visible)
    {
        if (WholeFolder is null) return;
        _selected.UnionWith(visible.Where(Contains));
        WholeFolder = null;
        _wholeFolderUids = null;
    }
}
