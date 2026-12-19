// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Services;

public enum TrashPurgeSupport { Available, Unknown, TrashUnavailable, UidPlusMissing, PermissionMissing, DeletedFlagUnavailable }
public sealed class TrashPurgeUnavailableException(TrashPurgeSupport support, string message) : InvalidOperationException(message)
{
    public TrashPurgeSupport Support { get; } = support;
}

public sealed class TrashPurgeApproval
{
    private readonly MailboxSnapshot _snapshot;
    private int _used;

    private TrashPurgeApproval(MailboxSnapshot snapshot) => _snapshot = snapshot;

    public static TrashPurgeApproval Confirm(MailboxSnapshot snapshot, bool acknowledged)
    {
        if (!acknowledged || snapshot.Uids.Count == 0)
            throw new MailboxRequestException("Die endgültige Löschung muss für die erfassten Nachrichten ausdrücklich bestätigt werden.");
        return new(snapshot);
    }

    public MailboxSnapshot TakeSnapshot()
    {
        if (Interlocked.Exchange(ref _used, 1) != 0)
            throw new MailboxRequestException("Diese Löschfreigabe wurde bereits verwendet. Prüfe den Ordner neu.");
        return _snapshot;
    }
}

public interface ITrashPurgeFolder
{
    uint Validity { get; }
    bool SupportsTargetedPurge { get; }
    Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token);
    Task MarkDeletedAsync(uint[] uids, CancellationToken token);
    Task<IReadOnlyList<uint>> FindMarkedAsync(uint[] uids, CancellationToken token);
    Task PurgeMarkedAsync(uint[] uids, CancellationToken token);
}

public sealed class TrashPurgeBatch(MailboxIdentity expected, ITrashPurgeFolder folder) : IMailboxBatchTransport
{
    public uint Validity => folder.Validity;

    public Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token)
    {
        EnsureCanPurge();
        return folder.FindAsync(uids, token);
    }

    public async Task<MailboxStep> ApplyAsync(uint[] uids, CancellationToken token)
    {
        EnsureCanPurge();
        token.ThrowIfCancellationRequested();
        await folder.MarkDeletedAsync(uids, token);
        if (Validity != expected.Validity || !folder.SupportsTargetedPurge) return Interrupted(uids.Length);
        var marked = uids.Intersect(await folder.FindMarkedAsync(uids, token)).ToArray();
        if (Validity != expected.Validity || !folder.SupportsTargetedPurge) return Interrupted(uids.Length);
        if (marked.Length == 0)
            return new(0, 0, uids.Length, "Der Server hat die Löschmarkierung für keine dieser Nachrichten bestätigt.");
        token.ThrowIfCancellationRequested();
        await folder.PurgeMarkedAsync(marked, token);
        if (Validity != expected.Validity) return Interrupted(uids.Length);
        var stillPresent = await folder.FindAsync(marked, token);
        if (Validity != expected.Validity) return Interrupted(uids.Length);
        var confirmed = marked.Except(stillPresent).Count();
        return new(confirmed, 0, uids.Length - confirmed,
            confirmed == uids.Length ? "" : "Der Server hat die endgültige Löschung nur teilweise bestätigt. Prüfe den Papierkorb neu.");
    }

    private void EnsureCanPurge()
    {
        if (Validity != expected.Validity) throw new MailboxChangedException();
        if (!folder.SupportsTargetedPurge)
            throw new MailboxRequestException("Der Server bietet kein gezieltes UID EXPUNGE. Die endgültige Löschung wurde nicht begonnen.");
    }

    private static MailboxStep Interrupted(int count) =>
        new(0, 0, count, "Ordnerkennung oder Serverunterstützung hat sich während der Löschung geändert. Der Status ist unklar.");
}
