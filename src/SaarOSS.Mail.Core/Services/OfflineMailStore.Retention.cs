// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record OfflineRetentionReview(string? AccountId, string? Folder, DateTimeOffset StoredBefore,
    int Messages, int Attachments, string Revision);

public sealed partial class OfflineMailStore
{
    public OfflineRetentionReview ReviewRetention(string? account, string? folder, DateTimeOffset cutoff, CancellationToken token = default)
    {
        if (folder is not null && account is null) throw new ArgumentException("Ein Ordner braucht ein zugehöriges Konto.");
        return ReadEmpty((db, key) =>
        {
            using var tx = db.BeginTransaction(deferred: true);
            return RetentionSet(db, tx, key, account, folder, cutoff, token).Review;
        }, new OfflineRetentionReview(account, folder, cutoff, 0, 0, ""));
    }

    public void ClearRetention(OfflineRetentionReview approved, CancellationToken token = default)
    {
        if (!Exists || approved.Messages == 0) return;
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        var current = RetentionSet(session.Db, tx, session.Key, approved.AccountId, approved.Folder, approved.StoredBefore, token);
        if (current.Review != approved)
            throw new InvalidOperationException("Alte lokale Kopien haben sich seit der Vorschau geändert. Erstelle eine neue Vorschau.");
        using var remove = Command(session.Db, tx, "DELETE FROM messages WHERE id=$id", ("$id", Array.Empty<byte>()));
        foreach (var id in current.Ids)
        {
            token.ThrowIfCancellationRequested();
            remove.Parameters["$id"].Value = id;
            if (remove.ExecuteNonQuery() != 1) throw new InvalidOperationException("Lokale Nachrichtenlage änderte sich während der Bereinigung.");
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static (OfflineRetentionReview Review, List<byte[]> Ids) RetentionSet(SqliteConnection db, SqliteTransaction tx, byte[] key,
        string? account, string? folder, DateTimeOffset cutoff, CancellationToken token)
    {
        var (scope, parameters) = CleanupScope(key, account, folder);
        using var command = Command(db, tx, "SELECT id,header,substr(body,1,28) FROM messages WHERE 1=1" + scope + " ORDER BY id", parameters);
        using var reader = command.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var selected = new List<byte[]>();
        var attachments = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var item = Decode<OfflineMailHeader>(reader, key, "header", MaxHeader);
            if (item.StoredAt >= cutoff) continue;
            if (selected.Count == 100_000) throw new InvalidDataException("Wähle für die Bereinigung einen kleineren Bereich.");
            var id = reader.GetFieldValue<byte[]>(0);
            selected.Add(id);
            hash.AppendData(id);
            hash.AppendData(reader.GetFieldValue<byte[]>(1).AsSpan(0, 28));
            if (!reader.IsDBNull(2)) hash.AppendData(reader.GetFieldValue<byte[]>(2));
            attachments += item.AvailableAttachments.Length;
        }
        return (new(account, folder, cutoff, selected.Count, attachments, Convert.ToHexString(hash.GetHashAndReset())), selected);
    }
}
