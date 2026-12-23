// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed partial class OfflineMailStore(string directory, ILocalDataProtector protector)
{
    public const string DatabaseName = "offline.db";
    public const string KeyName = "offline-key.dat";
    private const int Schema = 1;
    private const int MaxHeader = 512 * 1024;
    private const int MaxBody = 70 * 1024 * 1024;
    private readonly string _directory = Path.GetFullPath(directory);
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 24 };
    private static readonly byte[] Marker = "SaarOSS Offline 1"u8.ToArray();
    private const string DatabaseSchema = """
        CREATE TABLE metadata(id BLOB PRIMARY KEY,data BLOB NOT NULL);
        CREATE TABLE folders(id BLOB PRIMARY KEY,data BLOB NOT NULL);
        CREATE TABLE messages(id BLOB PRIMARY KEY,folder BLOB NOT NULL REFERENCES folders(id),account BLOB NOT NULL,
            header BLOB NOT NULL,body BLOB);
        CREATE INDEX message_folder ON messages(folder);
        CREATE INDEX message_account ON messages(account);
        CREATE TABLE attachments(id BLOB PRIMARY KEY,message BLOB NOT NULL REFERENCES messages(id) ON DELETE CASCADE,data BLOB NOT NULL);
        CREATE INDEX attachment_message ON attachments(message);
        """;

    public bool Exists => File.Exists(DatabasePath);
    public string DatabasePath => Path.Combine(_directory, DatabaseName);
    private string KeyPath => Path.Combine(_directory, KeyName);

    public OfflineFolder[] Folders() => ReadEmpty((db, key) =>
    {
        using var select = Command(db, null, "SELECT id,data FROM folders ORDER BY id");
        using var reader = select.ExecuteReader();
        var result = new List<OfflineFolder>();
        while (reader.Read()) result.Add(Decode<OfflineFolder>(reader, key, "folder", 32768));
        return result.ToArray();
    }, []);

    public void SetFolder(OfflineFolder folder)
    {
        if (string.IsNullOrEmpty(folder.AccountId) || folder.AccountId.Length > 128 ||
            string.IsNullOrEmpty(folder.Path) || folder.Path.Length > 1024 || folder.Path.Any(char.IsControl))
            throw new InvalidDataException("Die Konto- oder Ordnerkennung ist ungültig.");
        if (!Exists && !folder.Enabled) return;
        using var session = Open(create: true);
        using var tx = session.Db.BeginTransaction();
        var id = FolderId(session.Key, folder.AccountId, folder.Path);
        var current = FindFolder(session, tx, id);
        var data = current is null ? folder : current with { Enabled = folder.Enabled, SaveAttachments = folder.SaveAttachments, Role = folder.Role };
        SaveFolder(session, tx, id, data);
        tx.Commit();
    }

    public OfflineFolder BeginSync(string account, string path, uint uidValidity, int count)
    {
        if (uidValidity == 0 || count < 0) throw new InvalidDataException("Der Server meldet keine gültige Ordnerkennung.");
        return UpdateFolder(account, path, old => old with
        {
            UidValidity = uidValidity, ServerCount = count, Status = OfflineSyncState.Running, LastAttempt = DateTimeOffset.UtcNow,
            LastComplete = old.UidValidity == uidValidity ? old.LastComplete : null
        });
    }

    public void EndSync(string account, string path, uint uidValidity, OfflineSyncState status)
    {
        if (status is not (OfflineSyncState.Complete or OfflineSyncState.Partial or OfflineSyncState.Failed))
            throw new ArgumentOutOfRangeException(nameof(status));
        UpdateFolder(account, path, old =>
        {
            if (old.UidValidity != uidValidity || old.Status != OfflineSyncState.Running)
                throw new InvalidOperationException("Der lokale Synchronisierungsstand hat sich geändert.");
            return old with { Status = status, LastComplete = status == OfflineSyncState.Complete ? DateTimeOffset.UtcNow : old.LastComplete };
        });
    }

    private OfflineFolder UpdateFolder(string account, string path, Func<OfflineFolder, OfflineFolder> update)
    {
        using var session = Open();
        using var tx = session.Db.BeginTransaction();
        var id = FolderId(session.Key, account, path);
        var old = FindFolder(session, tx, id);
        if (old is not { Enabled: true }) throw new InvalidOperationException("Der Ordner ist für Offline-Speicherung nicht aktiviert.");
        var next = update(old);
        SaveFolder(session, tx, id, next);
        tx.Commit();
        return next;
    }

    public OfflineMailHeader? Header(MessageIdentity identity) => ReadEmpty((db, key) =>
    {
        var id = MessageId(key, identity);
        using var select = Command(db, null, "SELECT id,header FROM messages WHERE id=$id", ("$id", id));
        using var reader = select.ExecuteReader();
        return reader.Read() ? Decode<OfflineMailHeader>(reader, key, "header", MaxHeader) : null;
    }, (OfflineMailHeader?)null);

    internal Dictionary<uint, OfflineMailHeader> Headers(IEnumerable<MailSummary> summaries) => ReadEmpty((db, key) =>
    {
        var result = new Dictionary<uint, OfflineMailHeader>();
        using var select = Command(db, null, "SELECT id,header FROM messages WHERE id=$id", ("$id", Array.Empty<byte>()));
        foreach (var item in summaries)
        {
            select.Parameters["$id"].Value = MessageId(key, item.Identity);
            using var reader = select.ExecuteReader();
            if (reader.Read()) result.Add(item.Uid, Decode<OfflineMailHeader>(reader, key, "header", MaxHeader));
        }
        return result;
    }, new Dictionary<uint, OfflineMailHeader>());

    public OfflineMailBody? Body(MessageIdentity identity) => ReadEmpty((db, key) =>
    {
        var id = MessageId(key, identity);
        using var select = Command(db, null, "SELECT id,body FROM messages WHERE id=$id AND body IS NOT NULL", ("$id", id));
        using var reader = select.ExecuteReader();
        return reader.Read() ? Decode<OfflineMailBody>(reader, key, "body", MaxBody) : null;
    }, (OfflineMailBody?)null);

    public void SaveBatch(string account, string path, uint validity,
        IReadOnlyList<(MailSummary Summary, OfflineMailBody? Body)> batch, OfflineLimits limits, CancellationToken token = default) =>
        SaveMessages(account, path, validity, batch, limits, token, null, null);

    internal void SavePageCopies(OfflineFolder target, IReadOnlyList<(MailSummary Summary, OfflineMailBody? Body)> batch,
        OfflineLimits limits, CancellationToken token, (uint First, uint Last, HashSet<uint> Present)? range = null) =>
        SaveMessages(target.AccountId, target.Path, target.UidValidity, batch, limits, token, target, range);

    private void SaveMessages(string account, string path, uint validity,
        IReadOnlyList<(MailSummary Summary, OfflineMailBody? Body)> batch, OfflineLimits limits, CancellationToken token,
        OfflineFolder? pageTarget, (uint First, uint Last, HashSet<uint> Present)? range)
    {
        if (batch.Count > 200 || batch.Count == 0 && pageTarget is null) throw new ArgumentOutOfRangeException(nameof(batch));
        if (validity == 0 || batch.Any(item => item.Summary.AccountId != account || item.Summary.FolderPath != path ||
            item.Summary.UidValidity != validity || item.Summary.Uid == 0))
            throw new InvalidDataException("Die Nachricht stimmt nicht mit dem bestätigten IMAP-Ordner überein.");
        limits = limits.Normalize();
        using var session = Open(create: pageTarget is not null);
        using var tx = session.Db.BeginTransaction();
        var folder = FolderId(session.Key, account, path);
        var current = FindFolder(session, tx, folder);
        if (pageTarget is null)
        {
            if (current is not { Enabled: true, Status: OfflineSyncState.Running } || current.UidValidity != validity)
                throw new InvalidOperationException("Der Ordner wird nicht mit der erwarteten UIDVALIDITY synchronisiert.");
        }
        else
        {
            if (current is { PageCopyOwner: not null } && current.PageCopyOwner != pageTarget.PageCopyOwner ||
                current is { Status: OfflineSyncState.Running } && current.UidValidity != validity)
                throw new InvalidOperationException("Der lokale Ordner gehört zu einem anderen Zugang oder Abgleich.");
            var updated = current is null ? pageTarget : current with
            {
                UidValidity = validity,
                Role = pageTarget.Role,
                PageCopyOwner = pageTarget.PageCopyOwner,
                LastComplete = current.UidValidity == validity ? current.LastComplete : null,
                Status = current.UidValidity == validity ? current.Status : OfflineSyncState.Never
            };
            if (updated != current) SaveFolder(session, tx, folder, updated);
        }
        var scope = Id(session.Key, "account", account);
        DiskSpace(limits);
        var total = Usage(session.Db, tx, null);
        var subtotal = Usage(session.Db, tx, scope);
        foreach (var (summary, value) in batch)
        {
            token.ThrowIfCancellationRequested();
            var id = MessageId(session.Key, summary.Identity);
            var (previous, previousHeaderBytes, previousBodyBytes) = ExistingMessage(session, tx, id);
            if (value is { CipherMime: not null, SafeText: not null } ||
                value?.SafeText?.OpenPgp is { Encrypted: true } or { Decrypted: true })
                throw new InvalidDataException("Entschlüsselter OpenPGP-Inhalt darf nicht offline gespeichert werden.");
            var partial = value?.SafeText is { WasLoaded: true, Limited: true };
            var savedValue = partial && previous is { Availability: OfflineAvailability.Content, PartialText: false } ? null : value;
            var header = new OfflineMailHeader(summary, savedValue is not null || previous is null ? DateTimeOffset.UtcNow : previous.StoredAt,
                savedValue is { CipherMime: not null } ? OfflineAvailability.OpenPgp :
                    savedValue?.SafeText is { WasLoaded: true } && (pageTarget is not null || !partial) ?
                        OfflineAvailability.Content : previous?.Availability ?? OfflineAvailability.HeadersOnly,
                previous?.AvailableAttachments ?? [])
            {
                PartialText = savedValue is null ? previous?.PartialText == true : partial
            };
            var protectedHeader = Encode(header, session.Key, "header", id, MaxHeader);
            var body = savedValue is null ? null : Encode(savedValue, session.Key, "body", id, MaxBody);
            var added = protectedHeader.Length - previousHeaderBytes + (body is null ? 0 : body.Length - previousBodyBytes);
            if (total + added > limits.MaximumBytes || subtotal + added > limits.MaximumAccountBytes)
                throw new IOException("Das konfigurierte Speicherlimit für lokale Nachrichten ist erreicht.");
            total += added;
            subtotal += added;
            using var command = Command(session.Db, tx,
                """
                INSERT INTO messages(id, folder, account, header, body) VALUES($id,$folder,$account,$header,$body)
                ON CONFLICT(id) DO UPDATE SET header=excluded.header, body=coalesce(excluded.body,messages.body)
                """, ("$id", id), ("$folder", folder), ("$account", scope),
                ("$header", protectedHeader), ("$body", (object?)body ?? DBNull.Value));
            command.ExecuteNonQuery();
        }
        if (range is { } known)
            MarkMissingPageCopies(session, tx, folder, validity, known.First, known.Last, known.Present, token);
        token.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static (OfflineMailHeader? Header, int HeaderBytes, int BodyBytes) ExistingMessage(Session session, SqliteTransaction tx, byte[] id)
    {
        using var cmd = Command(session.Db, tx, "SELECT id,header,length(header),coalesce(length(body),0) FROM messages WHERE id=$id", ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (Decode<OfflineMailHeader>(reader, session.Key, "header", MaxHeader), reader.GetInt32(2), reader.GetInt32(3))
            : (null, 0, 0);
    }

    private static OfflineFolder? FindFolder(Session session, SqliteTransaction tx, byte[] id)
    {
        using var select = Command(session.Db, tx, "SELECT id,data FROM folders WHERE id=$id", ("$id", id));
        using var reader = select.ExecuteReader();
        return reader.Read() ? Decode<OfflineFolder>(reader, session.Key, "folder", 32768) : null;
    }

    private static void SaveFolder(Session session, SqliteTransaction tx, byte[] id, OfflineFolder folder)
    {
        using var insert = Command(session.Db, tx, "INSERT INTO folders(id,data) VALUES($id,$data) ON CONFLICT(id) DO UPDATE SET data=excluded.data",
            ("$id", id), ("$data", Encode(folder, session.Key, "folder", id, 32768)));
        insert.ExecuteNonQuery();
    }

    private T ReadEmpty<T>(Func<SqliteConnection, byte[], T> action, T empty)
    {
        if (!Exists) return empty;
        using var session = Open();
        return action(session.Db, session.Key);
    }

    private static byte[] MessageId(byte[] key, MessageIdentity identity) =>
        Id(key, "message", identity.Mailbox.AccountId, identity.Mailbox.Path, identity.Mailbox.Validity, identity.Uid);

    private static byte[] FolderId(byte[] key, string account, string path) => Id(key, "folder", account, path);

    private static byte[] Id(byte[] key, params object[] fields) =>
        HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(fields, Json));

    private static byte[] Aad(string table, byte[] id) => [.. Encoding.ASCII.GetBytes("SaarOSS Offline 1 " + table), .. id];

    private static AesGcm CreateCipher(byte[] key)
    {
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 32, null, "SaarOSS Offline 1 AES-GCM"u8.ToArray());
        try { return new AesGcm(derived, 16); }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    private static byte[] Encode<T>(T value, byte[] key, string table, byte[] id, int maximum)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        try
        {
            if (plain.Length > maximum) throw new InvalidDataException("Eine lokale Nachricht überschreitet die Speichergrenze.");
            var result = new byte[plain.Length + 28];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            using var aes = CreateCipher(key);
            aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16), Aad(table, id));
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static T Decode<T>(SqliteDataReader row, byte[] key, string table, int maximum, int column = 1)
    {
        var size = row.GetBytes(column, 0, null, 0, 0);
        if (size is < 29 || size > maximum + 28L)
            throw new InvalidDataException("Eine lokale Kopie enthält eine ungültige Datengröße.");
        var encrypted = row.GetFieldValue<byte[]>(column);
        var id = row.GetFieldValue<byte[]>(0);
        var plain = new byte[encrypted.Length - 28];
        try
        {
            using var aes = CreateCipher(key);
            aes.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16), plain, Aad(table, id));
            return JsonSerializer.Deserialize<T>(plain, Json) ?? throw new InvalidDataException("Die lokale Kopie ist unvollständig.");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        { throw new InvalidDataException("Die Integrität der lokalen Kopie konnte nicht bestätigt werden."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private Session Open(bool create = false)
    {
        if (!Exists && !create) throw new InvalidOperationException("Ein lokaler Nachrichtenspeicher wurde noch nicht eingerichtet.");
        RejectLink(_directory);
        Directory.CreateDirectory(_directory);
        RejectLink(DatabasePath);
        RejectLink(KeyPath);
        if (!Exists && create) EnsureCreated();
        if (!File.Exists(KeyPath)) throw new InvalidDataException("Der geschützte Schlüssel des lokalen Speichers fehlt. Die Datenbank wurde beibehalten.");
        var wrapped = new FileInfo(KeyPath);
        if (wrapped.Length is < 1 or > 8192) throw new InvalidDataException("Die geschützte Schlüsseldatei ist ungültig.");
        var key = protector.Unprotect(File.ReadAllBytes(KeyPath));
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWrite,
            Pooling = false, DefaultTimeout = 5, ForeignKeys = true
        }.ToString());
        try
        {
            if (key.Length != 32) throw new InvalidDataException("Der geschützte Schlüssel des lokalen Speichers ist ungültig.");
            db.Open();
            using (var safe = Command(db, null, "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA synchronous=FULL;"))
                safe.ExecuteNonQuery();
            VerifySchema(db);
            using var verify = Command(db, null, "SELECT id,data FROM metadata");
            using var reader = verify.ExecuteReader();
            if (!reader.Read() || Decode<int>(reader, key, "schema", 16) != Schema || reader.Read())
                throw new InvalidDataException("Der lokale Nachrichtenspeicher verwendet ein unbekanntes Format.");
            return new(db, key);
        }
        catch
        {
            db.Dispose();
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private void EnsureCreated()
    {
        using var mutex = new Mutex(false, "SaarOSS-Offline-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? _directory.ToUpperInvariant() : _directory))));
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("Der Offline-Speicher wird gerade eingerichtet."); }
        catch (AbandonedMutexException) { }
        try
        {
            if (Exists) return;
            if (!File.Exists(KeyPath)) CreateKey();
            var file = new FileInfo(KeyPath);
            if (file.Length is < 1 or > 8192) throw new InvalidDataException("Die geschützte Schlüsseldatei ist ungültig.");
            var key = protector.Unprotect(File.ReadAllBytes(KeyPath));
            var stage = DatabasePath + "." + Guid.NewGuid().ToString("N") + ".unvollstaendig";
            try
            {
                if (key.Length != 32) throw new InvalidDataException("Der geschützte Schlüssel des lokalen Speichers ist ungültig.");
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = stage, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
                {
                    db.Open();
                    Initialize(db, key);
                }
                File.Move(stage, DatabasePath, overwrite: false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                if (File.Exists(stage)) File.Delete(stage);
            }
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Initialize(SqliteConnection db, byte[] key)
    {
        using var tx = db.BeginTransaction();
        using var schema = Command(db, tx, DatabaseSchema);
        schema.ExecuteNonQuery();
        using var verify = Command(db, tx, "INSERT INTO metadata(id,data) VALUES($id,$data)", ("$id", Marker), ("$data", Encode(Schema, key, "schema", Marker, 16)));
        verify.ExecuteNonQuery();
        tx.Commit();
    }

    private static readonly string[] ExpectedSchema = DatabaseSchema.ReplaceLineEndings("\n").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Order(StringComparer.Ordinal).ToArray();

    private static void VerifySchema(SqliteConnection db)
    {
        using var schema = Command(db, null, "SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY sql COLLATE BINARY");
        using var reader = schema.ExecuteReader();
        foreach (var expected in ExpectedSchema)
            if (!reader.Read() || !StringComparer.Ordinal.Equals(expected, reader.GetString(0).ReplaceLineEndings("\n")))
                throw new InvalidDataException("Die Offline-Datenbank enthält ein unerwartetes Schema.");
        if (reader.Read()) throw new InvalidDataException("Die Offline-Datenbank enthält zusätzliche Schemaobjekte.");
    }

    private void CreateKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        try { OpenPgpKeyBackup.SaveNewFile(KeyPath, protector.Protect(key)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Der Offline-Speicher folgt keinen verknüpften Datenbankpfaden.");
    }

    private void DiskSpace(OfflineLimits limits)
    {
        var drive = new DriveInfo(Path.GetPathRoot(DatabasePath)!);
        if (drive.AvailableFreeSpace < 128 * 1024 * 1024)
            throw new IOException("Auf dem Datenträger ist zu wenig Platz für eine sichere Offline-Synchronisierung verfügbar.");
        if (File.Exists(DatabasePath) && new FileInfo(DatabasePath).Length >= limits.MaximumBytes)
            throw new IOException("Die Offline-Datenbank hat das Speicherlimit erreicht. Prüfe den Speicherverbrauch und bereinige bei Bedarf lokale Kopien.");
    }

    private static long Usage(SqliteConnection db, SqliteTransaction tx, byte[]? account)
    {
        using var select = account is null
            ? Command(db, tx, "SELECT coalesce(sum(length(header)+coalesce(length(body),0)),0)+(SELECT coalesce(sum(length(data)),0) FROM attachments) FROM messages")
            : Command(db, tx, """
                SELECT coalesce(sum(length(header)+coalesce(length(body),0)),0)
                +(SELECT coalesce(sum(length(a.data)),0) FROM attachments a JOIN messages m ON m.id=a.message WHERE m.account=$account)
                FROM messages WHERE account=$account
                """, ("$account", account));
        return (long)select.ExecuteScalar()!;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object Value)[] parameters)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private sealed class Session(SqliteConnection db, byte[] key) : IDisposable
    {
        public SqliteConnection Db { get; } = db;
        public byte[] Key { get; } = key;
        public void Dispose()
        {
            Db.Dispose();
            CryptographicOperations.ZeroMemory(Key);
        }
    }
}
