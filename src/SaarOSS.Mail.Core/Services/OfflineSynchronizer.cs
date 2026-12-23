// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public interface IOfflineMailboxSource : IDisposable
{
    uint UidValidity { get; }
    Task<uint[]> InventoryAsync(CancellationToken token);
    Task<MailSummary[]> SummariesAsync(uint[] uids, CancellationToken token);
    Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token);
    Task<byte[]?> AttachmentAsync(MailSummary item, MailAttachmentInfo attachment, OfflineLimits limits, CancellationToken token);
}

public sealed record OfflineSyncProgress(string AccountId, string Folder, int Completed, int Total);
public sealed record OfflineSyncOutcome(OfflineSyncState Status, int Processed, int Total);

public sealed class OfflineSynchronizer(OfflineMailStore store)
{
    private readonly SemaphoreSlim _work = new(1, 1);
    public bool IsRunning => _work.CurrentCount == 0;

    public async Task<bool> SaveDisplayedPageAsync(OfflineFolder target, MailSummary[] summaries, uint? olderThan,
        uint? next, OfflineLimits limits, Func<CancellationToken, Task<IOfflineMailboxSource>> connect, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        token.ThrowIfCancellationRequested();
        limits = limits.Normalize();
        var first = next ?? 1;
        var last = olderThan is { } anchor && anchor > 0 ? anchor - 1 : uint.MaxValue;
        if (target.PageCopyOwner is null || summaries.Any(row => row.Uid < first || row.Uid > last))
            throw new InvalidDataException("Die Nachrichtenliste passt nicht zum bestätigten Ordnerausschnitt.");
        store.SavePageCopies(target, summaries.Select(item => (item, (OfflineMailBody?)null)).ToArray(), limits, token,
            (first, last, summaries.Select(item => item.Uid).ToHashSet()));
        var previous = store.Headers(summaries);
        var missing = summaries.Where(item => !previous.TryGetValue(item.Uid, out var saved) ||
            saved.Availability == OfflineAvailability.HeadersOnly).ToArray();
        var eligible = missing.Where(item => item.OpenPgpMimeEncrypted != true && !item.OpenPgpMimeSigned ||
            item.Size <= limits.MaximumMessageBytes).ToArray();
        if (eligible.Length == 0) return missing.Length == 0;

        using var source = await connect(token).ConfigureAwait(false);
        var complete = eligible.Length == missing.Length && previous.Values.All(saved => !saved.PartialText);
        var pending = new List<(MailSummary, OfflineMailBody?)>();
        long pendingBytes = 0;
        try
        {
            foreach (var item in eligible)
            {
                EnsureCurrent(source, target.UidValidity, token);
                var body = await source.ContentAsync(item, limits, token).ConfigureAwait(false);
                if (body?.CipherMime is not null || body?.SafeText is { WasLoaded: true })
                {
                    if (body.SafeText?.Limited == true) complete = false;
                    pending.Add((item, body));
                    pendingBytes += 4L * (body.SafeText?.Text.Length ?? 0) + (body.CipherMime?.Length ?? 0);
                    if (pendingBytes >= 4 * 1024 * 1024 || pending.Count >= 12) Flush();
                }
                else complete = false;
            }
            Flush();
        }
        finally { ReleasePending(); }
        return complete;

        void Flush()
        {
            if (pending.Count == 0) return;
            EnsureCurrent(source, target.UidValidity, token);
            store.SavePageCopies(target, pending, limits, token);
            ReleasePending();
        }

        void ReleasePending()
        {
            foreach (var (_, body) in pending)
                if (body?.CipherMime is { } original) CryptographicOperations.ZeroMemory(original);
            pending.Clear();
            pendingBytes = 0;
        }
    }

    public async Task<OfflineSyncOutcome> RunAsync(OfflineFolder target, OfflineLimits limits,
        Func<CancellationToken, Task<IOfflineMailboxSource>> connect, IProgress<OfflineSyncProgress>? progress, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        if (!await _work.WaitAsync(0, token)) throw new InvalidOperationException("Eine Offline-Synchronisierung läuft bereits.");
        var completed = 0;
        var total = 0;
        uint startedValidity = 0;
        try
        {
            limits = limits.Normalize();
            using var source = await connect(token);
            var validity = source.UidValidity;
            if (validity == 0) throw new InvalidDataException("Der Server meldet keine gültige UIDVALIDITY.");
            var initial = ValidateInventory(await source.InventoryAsync(token));
            total = initial.Length;
            store.BeginSync(target.AccountId, target.Path, validity, total);
            startedValidity = validity;
            var partial = false;
            progress?.Report(new(target.AccountId, target.Path, 0, total));
            foreach (var group in initial.OrderDescending().Chunk(120))
            {
                EnsureCurrent(source, validity, token);
                var summaries = await source.SummariesAsync(group, token);
                if (!group.Order().SequenceEqual(summaries.Select(item => item.Uid).Order()))
                    throw new InvalidDataException("Die Serverantwort war unvollständig. Vorhandene lokale Kopien bleiben erhalten.");
                EnsureCurrent(source, validity, token);
                var previous = store.Headers(summaries);
                var pending = new List<(MailSummary, OfflineMailBody?)>();
                long pendingBytes = 0;
                try
                {
                    foreach (var item in summaries)
                    {
                        EnsureCurrent(source, validity, token);
                        previous.TryGetValue(item.Uid, out var header);
                        OfflineMailBody? body = null;
                        if (header is null || header.Availability == OfflineAvailability.HeadersOnly || header.PartialText)
                        {
                            if (item.Size > 0 && item.Size <= limits.MaximumMessageBytes)
                                body = await source.ContentAsync(item, limits, token);
                            partial |= body?.CipherMime is null && body?.SafeText is not { WasLoaded: true, Limited: false };
                        }
                        pending.Add((item, body));
                        pendingBytes += 4L * (body?.SafeText?.Text.Length ?? 0) + (body?.CipherMime?.Length ?? 0);
                        if (pendingBytes >= 4 * 1024 * 1024) Flush();
                        if (target.SaveAttachments && header?.Availability != OfflineAvailability.OpenPgp && body?.CipherMime is null && item.Attachments.Length > 0)
                        {
                            Flush();
                            var already = header?.AvailableAttachments ?? [];
                            foreach (var attachment in item.Attachments.Where(part => !already.Contains(part.PartSpecifier, StringComparer.Ordinal)))
                            {
                                EnsureCurrent(source, validity, token);
                                var bytes = await source.AttachmentAsync(item, attachment, limits, token);
                                if (bytes is null) { partial = true; continue; }
                                try
                                {
                                    EnsureCurrent(source, validity, token);
                                    store.SaveAttachment(item.Identity, attachment.PartSpecifier, bytes, limits, token);
                                }
                                finally { CryptographicOperations.ZeroMemory(bytes); }
                            }
                        }
                    }
                    Flush();
                }
                finally { ReleasePending(); }

                void Flush()
                {
                    if (pending.Count == 0) return;
                    EnsureCurrent(source, validity, token);
                    store.SaveBatch(target.AccountId, target.Path, validity, pending, limits, token);
                    completed += pending.Count;
                    progress?.Report(new(target.AccountId, target.Path, completed, total));
                    ReleasePending();
                }

                void ReleasePending()
                {
                    foreach (var (_, body) in pending)
                        if (body?.CipherMime is { } cipherMime) CryptographicOperations.ZeroMemory(cipherMime);
                    pending.Clear();
                    pendingBytes = 0;
                }
            }
            EnsureCurrent(source, validity, token);
            var check = ValidateInventory(await source.InventoryAsync(token));
            EnsureCurrent(source, validity, token);
            if (initial.ToHashSet().SetEquals(check))
                store.Reconcile(target.AccountId, target.Path, validity, check.ToHashSet(), token);
            else partial = true;
            var result = partial ? OfflineSyncState.Partial : OfflineSyncState.Complete;
            store.EndSync(target.AccountId, target.Path, validity, result);
            startedValidity = 0;
            return new(result, completed, total);
        }
        catch
        {
            if (startedValidity != 0)
            {
                try { store.EndSync(target.AccountId, target.Path, startedValidity, completed > 0 ? OfflineSyncState.Partial : OfflineSyncState.Failed); }
                catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
                { /* Der letzte gespeicherte Versuch bleibt erkennbar. */ }
            }
            throw;
        }
        finally { _work.Release(); }
    }

    private static uint[] ValidateInventory(uint[] uids)
    {
        if (uids.Length > 250000 || uids.Contains(0u) || uids.Distinct().Count() != uids.Length)
            throw new InvalidDataException("Die Serverliste ist unvollständig, mehrdeutig oder überschreitet die Abgleichgrenze.");
        return uids;
    }

    private static void EnsureCurrent(IOfflineMailboxSource source, uint validity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        OfflineNetwork.RequireOnline();
        if (source.UidValidity != validity) throw new InvalidDataException("Die UIDVALIDITY hat sich beim Abgleich geändert.");
    }
}
