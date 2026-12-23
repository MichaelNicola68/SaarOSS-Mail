// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed partial class OfflineMailStore
{
    public OfflineStatistics Statistics(bool verifyStructure = false) => ReadEmpty((db, key) =>
    {
        if (verifyStructure)
        {
            using var check = Command(db, null, "PRAGMA quick_check");
            if (!Equals(check.ExecuteScalar(), "ok")) throw new InvalidDataException("SQLite meldet eine beschädigte Datenbankstruktur.");
        }
        using var select = Command(db, null, """
            SELECT count(*),coalesce(sum(length(header)+coalesce(length(body),0)),0),
                (SELECT count(*) FROM attachments),(SELECT coalesce(sum(length(data)),0) FROM attachments)
            FROM messages
            """);
        using var reader = select.ExecuteReader();
        reader.Read();
        var messages = reader.GetInt32(0);
        var protectedBytes = reader.GetInt64(1);
        var attachments = reader.GetInt32(2);
        var attachmentBytes = reader.GetInt64(3);
        reader.Dispose();
        using var folders = Command(db, null, "SELECT id,data FROM folders");
        using var folderReader = folders.ExecuteReader();
        var enabled = 0;
        while (folderReader.Read()) if (Decode<OfflineFolder>(folderReader, key, "folder", 32768).Enabled) enabled++;
        var disk = new[] { DatabasePath, KeyPath, DatabasePath + "-journal", DatabasePath + "-wal", DatabasePath + "-shm" }
            .Select(path => new FileInfo(path)).Where(file => file.Exists).Sum(file => file.Length);
        return new OfflineStatistics(messages, attachments, disk, protectedBytes + attachmentBytes, attachmentBytes, enabled);
    }, new OfflineStatistics(0, 0, 0, 0, 0, 0));

    public OfflineSearchResult Search(OfflineSearch criteria, CancellationToken token = default) =>
        Find(criteria, null, null, token);

    public OfflineSearchResult ReadPage(string account, string folder, OfflinePageCursor? after, int limit, CancellationToken token = default) =>
        Find(new("", account, folder, Limit: limit, IncludeBody: false),
            after is { } cursor ? new(cursor, account, folder) : null, null, token);

    public OfflineSearchResult ReadCurrentPage(MailboxIdentity mailbox, OfflinePageCursor? after, int limit, CancellationToken token = default) =>
        Find(new("", mailbox.AccountId, mailbox.Path, Limit: limit, IncludeBody: false),
            after is { } cursor ? new(cursor, mailbox.AccountId, mailbox.Path) : null, null, token, mailbox.Validity);

    public OfflineSearchResult BrowseArchive(OfflineSearch criteria, OfflineArchiveCursor? after,
        IReadOnlySet<OfflineFolderScope>? scope, CancellationToken token = default) => Find(criteria, after, scope, token);

    private OfflineSearchResult Find(OfflineSearch criteria, OfflineArchiveCursor? after,
        IReadOnlySet<OfflineFolderScope>? scope, CancellationToken token, uint? currentValidity = null) => ReadEmpty((db, key) =>
    {
        var terms = criteria.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(12).ToArray();
        var limit = Math.Clamp(criteria.Limit, 1, 200);
        var folders = CurrentFolders(db, key);
        var accounts = criteria.AccountId is null ? null : Id(key, "account", criteria.AccountId);
        var path = criteria is { AccountId: not null, Folder: not null } ? FolderId(key, criteria.AccountId, criteria.Folder) : null;
        using var select = path is not null ? Command(db, null, "SELECT id,header,body FROM messages WHERE folder=$scope", ("$scope", path))
            : accounts is not null ? Command(db, null, "SELECT id,header,body FROM messages WHERE account=$scope", ("$scope", accounts))
            : Command(db, null, "SELECT id,header,body FROM messages");
        using var reader = select.ExecuteReader();
        var newest = new PriorityQueue<OfflineMailHeader, OfflineArchiveCursor>();
        int examined = 0, partial = 0, protectedCount = 0, matches = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var value = Decode<OfflineMailHeader>(reader, key, "header", MaxHeader);
            var item = value.Summary;
            if ((currentValidity is { } validity && (value.Stale || item.UidValidity != validity)) ||
                (scope is not null && !scope.Contains(new(item.AccountId, item.FolderPath))) ||
                (criteria.AccountId is not null && item.AccountId != criteria.AccountId) ||
                (criteria.Folder is not null && item.FolderPath != criteria.Folder) ||
                (criteria.From.HasValue && item.Date < criteria.From.Value) || (criteria.To.HasValue && item.Date > criteria.To.Value) ||
                (criteria.Read.HasValue && item.IsRead != criteria.Read) || (criteria.Flagged.HasValue && item.IsFlagged != criteria.Flagged) ||
                (criteria.Attachments.HasValue && item.HasAttachments != criteria.Attachments)) continue;
            examined++;
            if (value.Availability == OfflineAvailability.HeadersOnly) partial++;
            if (value.Availability == OfflineAvailability.OpenPgp) protectedCount++;
            var untested = terms.Where(term => !SummaryContains(item, term)).ToArray();
            if (untested.Length > 0)
            {
                if (!criteria.IncludeBody || value.Availability != OfflineAvailability.Content || reader.IsDBNull(2)) continue;
                var body = Decode<OfflineMailBody>(reader, key, "body", MaxBody, 2).SafeText;
                if (body is null || !untested.All(term => body.Text.Contains(term, StringComparison.OrdinalIgnoreCase))) continue;
            }
            var stale = !folders.TryGetValue((item.AccountId, item.FolderPath), out var folder) ||
                folder.UidValidity != item.UidValidity || folder.Status != OfflineSyncState.Complete || value.Stale;
            var result = value with { Stale = stale };
            var order = OfflineArchiveCursor.From(item);
            matches++;
            if (after is { } cursor && order.CompareTo(cursor) >= 0) continue;
            if (newest.Count < limit) newest.Enqueue(result, order);
            else if (newest.TryPeek(out _, out var oldest) && order.CompareTo(oldest) > 0) newest.EnqueueDequeue(result, order);
        }
        var rows = newest.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element).ToArray();
        return new OfflineSearchResult(rows, examined, partial, protectedCount, matches);
    }, new OfflineSearchResult([], 0, 0, 0, 0));

    private static bool SummaryContains(MailSummary summary, string term) =>
        summary.Sender.Contains(term, StringComparison.OrdinalIgnoreCase) || summary.SenderAddress.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        summary.Recipients.Contains(term, StringComparison.OrdinalIgnoreCase) || summary.Subject.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<(string Account, string Path), OfflineFolder> CurrentFolders(SqliteConnection db, byte[] key)
    {
        using var select = Command(db, null, "SELECT id,data FROM folders");
        using var reader = select.ExecuteReader();
        var result = new Dictionary<(string, string), OfflineFolder>();
        while (reader.Read())
        {
            var folder = Decode<OfflineFolder>(reader, key, "folder", 32768);
            result[(folder.AccountId, folder.Path)] = folder;
        }
        return result;
    }

    public void Reconcile(string account, string path, uint validity, IReadOnlySet<uint> confirmedUids, CancellationToken token)
    {
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        var folder = FolderId(session.Key, account, path);
        if (FindFolder(session, tx, folder) is not { Enabled: true, Status: OfflineSyncState.Running } active || active.UidValidity != validity)
            throw new InvalidOperationException("Die bestätigte Ordnerkennung ist nicht mehr aktuell.");
        MarkStale(session, tx, folder, item => item.AccountId == account && item.FolderPath == path &&
            (item.UidValidity != validity || !confirmedUids.Contains(item.Uid)), token);
        tx.Commit();
    }

    private static void MarkMissingPageCopies(Session session, SqliteTransaction tx, byte[] folder, uint validity,
        uint first, uint last, HashSet<uint> present, CancellationToken token) =>
        MarkStale(session, tx, folder, item => item.UidValidity == validity && item.Uid >= first &&
            item.Uid <= last && !present.Contains(item.Uid), token);

    private static void MarkStale(Session session, SqliteTransaction tx, byte[] folder, Func<MailSummary, bool> isMissing,
        CancellationToken token)
    {
        using var select = Command(session.Db, tx, "SELECT id,header FROM messages WHERE folder=$folder", ("$folder", folder));
        using var reader = select.ExecuteReader();
        var stale = new List<(byte[] Id, OfflineMailHeader Header)>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var row = Decode<OfflineMailHeader>(reader, session.Key, "header", MaxHeader);
            if (!row.Stale && isMissing(row.Summary))
                stale.Add((reader.GetFieldValue<byte[]>(0), row with { Stale = true }));
        }
        reader.Dispose();
        foreach (var (id, value) in stale)
        {
            token.ThrowIfCancellationRequested();
            ReplaceHeader(session, tx, id, value);
        }
    }

    public OfflineAttachment? Attachment(MessageIdentity identity, string part) => ReadEmpty((db, key) =>
    {
        var id = AttachmentId(key, identity, part);
        using var select = Command(db, null, "SELECT id,data FROM attachments WHERE id=$id", ("$id", id));
        using var reader = select.ExecuteReader();
        if (!reader.Read()) return null;
        var item = Decode<OfflineAttachment>(reader, key, "attachment", 28 * 1024 * 1024);
        if (item.Part != part || item.Sha256 != Convert.ToHexString(SHA256.HashData(item.Content)))
        {
            CryptographicOperations.ZeroMemory(item.Content);
            throw new InvalidDataException("Der lokale Anhang hat eine abweichende Prüfsumme.");
        }
        return item;
    }, (OfflineAttachment?)null);

    public void MarkRead(MessageIdentity identity)
    {
        if (!Exists) return;
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        var id = MessageId(session.Key, identity);
        var (header, _, _) = ExistingMessage(session, tx, id);
        if (header is { Stale: false, Summary.IsRead: false })
        {
            header.Summary.IsRead = true;
            ReplaceHeader(session, tx, id, header);
        }
        tx.Commit();
    }

    public void SaveAttachment(MessageIdentity identity, string part, byte[] bytes, OfflineLimits limits, CancellationToken token)
    {
        limits = limits.Normalize();
        if (bytes.Length > limits.MaximumOneAttachmentBytes || limits.MaximumAttachmentBytes == 0)
            throw new IOException("Der Anhang überschreitet das eingestellte Offline-Limit.");
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        var message = MessageId(session.Key, identity);
        var (header, _, _) = ExistingMessage(session, tx, message);
        if (header is null || !header.Summary.Attachments.Any(item => item.PartSpecifier == part))
            throw new InvalidDataException("Der Anhang ist keiner vorhandenen Offline-Nachricht eindeutig zugeordnet.");
        DiskSpace(limits);
        var id = AttachmentId(session.Key, identity, part);
        var original = 0L;
        using (var existing = Command(session.Db, tx, "SELECT length(data) FROM attachments WHERE id=$id", ("$id", id)))
            if (existing.ExecuteScalar() is long length) original = length;
        var data = Encode(new OfflineAttachment(part, bytes, Convert.ToHexString(SHA256.HashData(bytes))),
            session.Key, "attachment", id, 28 * 1024 * 1024);
        using var used = Command(session.Db, tx, "SELECT coalesce(sum(length(data)),0) FROM attachments");
        if ((long)used.ExecuteScalar()! - original + data.Length > limits.MaximumAttachmentBytes ||
            Usage(session.Db, tx, null) - original + data.Length > limits.MaximumBytes ||
            Usage(session.Db, tx, Id(session.Key, "account", identity.Mailbox.AccountId)) - original + data.Length > limits.MaximumAccountBytes)
            throw new IOException("Das konfigurierte Speicherlimit für lokale Anhänge ist erreicht.");
        using var insert = Command(session.Db, tx,
            "INSERT INTO attachments(id,message,data) VALUES($id,$message,$data) ON CONFLICT(id) DO UPDATE SET data=excluded.data",
            ("$id", id), ("$message", message), ("$data", data));
        insert.ExecuteNonQuery();
        ReplaceHeader(session, tx, message, header with
        { AvailableAttachments = [.. header.AvailableAttachments.Append(part).Distinct(StringComparer.Ordinal)] });
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static void ReplaceHeader(Session session, SqliteTransaction tx, byte[] id, OfflineMailHeader value)
    {
        using var cmd = Command(session.Db, tx, "UPDATE messages SET header=$data WHERE id=$id",
            ("$id", id), ("$data", Encode(value, session.Key, "header", id, MaxHeader)));
        cmd.ExecuteNonQuery();
    }

    private static byte[] AttachmentId(byte[] key, MessageIdentity identity, string part) =>
        Id(key, "attachment", MessageId(key, identity), part);

    public OfflineCleanup ReviewCleanup(string? account, string? folder, bool attachmentsOnly)
    {
        if (folder is not null && account is null) throw new ArgumentException("Ein Ordner braucht ein zugehöriges Konto.");
        return ReadEmpty((db, key) =>
        {
            using var tx = db.BeginTransaction(deferred: true);
            return ComputeCleanup(db, tx, key, account, folder, attachmentsOnly);
        }, new OfflineCleanup(account, folder, attachmentsOnly, 0, 0, 0, ""));
    }

    public void Clear(OfflineCleanup approved, CancellationToken token = default)
    {
        if (!Exists || approved.Messages + approved.Attachments == 0) return;
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        if (ComputeCleanup(session.Db, tx, session.Key, approved.AccountId, approved.Folder, approved.AttachmentsOnly) != approved)
            throw new InvalidOperationException("Der Umfang der lokalen Bereinigung hat sich geändert. Prüfe die Auswahl erneut.");
        var (where, parameters) = CleanupScope(session.Key, approved.AccountId, approved.Folder);
        if (approved.AttachmentsOnly)
        {
            using var select = Command(session.Db, tx, "SELECT id,header FROM messages WHERE id IN (SELECT message FROM attachments)" + where, parameters);
            using var reader = select.ExecuteReader();
            var updates = new List<(byte[] Id, OfflineMailHeader Value)>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                updates.Add((reader.GetFieldValue<byte[]>(0), Decode<OfflineMailHeader>(reader, session.Key, "header", MaxHeader) with { AvailableAttachments = [] }));
            }
            reader.Dispose();
            foreach (var (id, value) in updates) ReplaceHeader(session, tx, id, value);
        }
        var sql = approved.AttachmentsOnly
            ? "DELETE FROM attachments WHERE message IN (SELECT id FROM messages WHERE 1=1" + where + ")"
            : "DELETE FROM messages WHERE 1=1" + where;
        using var remove = Command(session.Db, tx, sql, parameters);
        remove.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static OfflineCleanup ComputeCleanup(SqliteConnection db, SqliteTransaction tx, byte[] key, string? account, string? folder, bool attachmentsOnly)
    {
        var (where, parameters) = CleanupScope(key, account, folder);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var attachments = 0;
        var messages = 0;
        long bytes = 0;
        if (!attachmentsOnly)
        {
            using var select = Command(db, tx, "SELECT id,substr(header,1,28),substr(body,1,28),length(header)+coalesce(length(body),0) FROM messages WHERE 1=1" + where +
                " ORDER BY id", parameters);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                messages++;
                bytes += reader.GetInt64(3);
                hash.AppendData(reader.GetFieldValue<byte[]>(0));
                hash.AppendData(reader.GetFieldValue<byte[]>(1));
                if (!reader.IsDBNull(2)) hash.AppendData(reader.GetFieldValue<byte[]>(2));
            }
        }
        using (var select = Command(db, tx, "SELECT id,substr(data,1,28),length(data) FROM attachments WHERE message IN (SELECT id FROM messages WHERE 1=1" +
            where + ") ORDER BY id", parameters))
        using (var reader = select.ExecuteReader())
        {
            while (reader.Read())
            {
                attachments++;
                bytes += reader.GetInt64(2);
                hash.AppendData(reader.GetFieldValue<byte[]>(0));
                hash.AppendData(reader.GetFieldValue<byte[]>(1));
            }
        }
        return new(account, folder, attachmentsOnly, messages, attachments, bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static (string Sql, (string Key, object Value)[] Params) CleanupScope(byte[] key, string? account, string? folder) =>
        account is null ? ("", []) : folder is null ? (" AND account=$scope", [("$scope", Id(key, "account", account))])
        : (" AND folder=$scope", [("$scope", FolderId(key, account, folder))]);

    public void Compact()
    {
        using var session = Open();
        using var vacuum = Command(session.Db, null, "VACUUM");
        vacuum.ExecuteNonQuery();
    }
}
