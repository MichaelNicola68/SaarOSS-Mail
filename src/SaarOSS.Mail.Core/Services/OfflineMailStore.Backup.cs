// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SaarOSS.Mail.Services;

public sealed record OfflineBackupPreview(long DatabaseBytes, int Messages, int Attachments, string Sha256);

public sealed partial class OfflineMailStore
{
    public const int MaximumBackupDatabaseBytes = 96 * 1024 * 1024;
    private const int BackupHeader = 36, BackupTag = 16, BackupKey = 32;
    private static ReadOnlySpan<byte> BackupMagic => "SAAROFF1"u8;

    public string SaveBackup(string path, char[] password, CancellationToken token = default)
    {
        ValidatePassword(password);
        path = Path.GetFullPath(path);
        if (File.Exists(path)) throw new IOException("Eine Datei mit diesem Namen ist bereits vorhanden.");
        using var session = Open();
        if (new FileInfo(DatabasePath).Length > MaximumBackupDatabaseBytes)
            throw new InvalidDataException("Diese Datenbank überschreitet die Sicherungsgrenze von 96 MiB.");
        var stage = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".snapshot.db");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var snapshot = OpenSnapshot(stage, SqliteOpenMode.ReadWriteCreate))
                session.Db.BackupDatabase(snapshot);
            token.ThrowIfCancellationRequested();
            _ = ValidateSnapshot(stage, session.Key);
            var data = ReadLimited(stage, MaximumBackupDatabaseBytes);
            var plain = new byte[BackupKey + data.Length];
            try
            {
                session.Key.CopyTo(plain, 0);
                data.CopyTo(plain, BackupKey);
                var result = new byte[BackupHeader + plain.Length + BackupTag];
                BackupMagic.CopyTo(result);
                RandomNumberGenerator.Fill(result.AsSpan(8, BackupHeader - 8));
                using (var cipher = BackupCipher(result, password))
                    cipher.Encrypt(result.AsSpan(24, 12), plain, result.AsSpan(BackupHeader, plain.Length),
                        result.AsSpan(BackupHeader + plain.Length), result.AsSpan(0, BackupHeader));
                var checkedPlain = Unseal(result, password);
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(plain, checkedPlain))
                        throw new InvalidDataException("Die Kontrollprüfung der Nachrichtensicherung ist fehlgeschlagen.");
                }
                finally { CryptographicOperations.ZeroMemory(checkedPlain); }
                token.ThrowIfCancellationRequested();
                OpenPgpKeyBackup.SaveNewFile(path, result);
                return Convert.ToHexString(SHA256.HashData(result));
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { if (File.Exists(stage)) File.Delete(stage); }
    }

    public static OfflineBackupPreview InspectBackup(string path, char[] password, string probeDirectory, CancellationToken token = default)
    {
        var file = ReadLimited(path, BackupHeader + BackupKey + MaximumBackupDatabaseBytes + BackupTag);
        var plain = Unseal(file, password);
        var stage = Path.Combine(probeDirectory, Guid.NewGuid().ToString("N") + ".probe.db");
        var key = plain.AsSpan(0, BackupKey).ToArray();
        try
        {
            Directory.CreateDirectory(probeDirectory);
            token.ThrowIfCancellationRequested();
            WriteSnapshot(stage, plain);
            var (messages, attachments) = ValidateSnapshot(stage, key);
            return new(plain.Length - BackupKey, messages, attachments, Convert.ToHexString(SHA256.HashData(file)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(stage)) File.Delete(stage);
        }
    }

    public void RestoreBackup(string path, char[] password, OfflineBackupPreview approved, CancellationToken token = default)
    {
        if (Directory.Exists(_directory) || File.Exists(_directory))
            throw new InvalidOperationException("Am Ziel befindet sich bereits ein Offline-Speicher. Wähle eine getrennte leere Ablage.");
        var file = ReadLimited(path, BackupHeader + BackupKey + MaximumBackupDatabaseBytes + BackupTag);
        if (!string.Equals(approved.Sha256, Convert.ToHexString(SHA256.HashData(file)), StringComparison.Ordinal))
            throw new InvalidDataException("Die ausgewählte Offline-Sicherung wurde seit der Vorschau verändert.");
        var plain = Unseal(file, password);
        var key = plain.AsSpan(0, BackupKey).ToArray();
        var stage = _directory + "." + Guid.NewGuid().ToString("N") + ".wiederherstellung";
        var stagedDb = Path.Combine(stage, DatabaseName);
        var stagedKey = Path.Combine(stage, KeyName);
        try
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(stage);
            WriteSnapshot(stagedDb, plain);
            var (messages, attachments) = ValidateSnapshot(stagedDb, key);
            if (plain.Length - BackupKey != approved.DatabaseBytes || messages != approved.Messages || attachments != approved.Attachments)
                throw new InvalidDataException("Der Inhalt der Sicherung stimmt nicht mit der bestätigten Vorschau überein.");
            OpenPgpKeyBackup.SaveNewFile(stagedKey, protector.Protect(key));
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, _directory);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(stagedDb)) File.Delete(stagedDb);
            if (File.Exists(stagedKey)) File.Delete(stagedKey);
            if (Directory.Exists(stage)) Directory.Delete(stage);
        }
    }

    private static void WriteSnapshot(string path, byte[] plain)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(plain.AsSpan(BackupKey));
        output.Flush(flushToDisk: true);
    }

    private static (int Messages, int Attachments) ValidateSnapshot(string path, byte[] key)
    {
        using var db = OpenSnapshot(path, SqliteOpenMode.ReadOnly);
        VerifySchema(db);
        using (var quick = Command(db, null, "PRAGMA quick_check"))
            if (!Equals(quick.ExecuteScalar(), "ok")) throw new InvalidDataException("Die gesicherte Datenbankstruktur ist beschädigt.");
        using (var format = Command(db, null, "SELECT id,data FROM metadata"))
        using (var reader = format.ExecuteReader())
            if (!reader.Read() || Decode<int>(reader, key, "schema", 16) != Schema || reader.Read())
                throw new InvalidDataException("Die gesicherte Datenbankversion wird nicht unterstützt.");
        using (var folders = Command(db, null, "SELECT id,data FROM folders"))
        using (var reader = folders.ExecuteReader())
            while (reader.Read()) _ = Decode<Models.OfflineFolder>(reader, key, "folder", 32768);
        var messages = 0;
        using (var list = Command(db, null, "SELECT id,header,body FROM messages"))
        using (var reader = list.ExecuteReader())
        {
            while (reader.Read())
            {
                _ = Decode<Models.OfflineMailHeader>(reader, key, "header", MaxHeader);
                if (!reader.IsDBNull(2) && Decode<Models.OfflineMailBody>(reader, key, "body", MaxBody, 2).CipherMime is { } raw)
                    CryptographicOperations.ZeroMemory(raw);
                messages++;
            }
        }
        var attachments = 0;
        using (var list = Command(db, null, "SELECT id,data FROM attachments"))
        using (var reader = list.ExecuteReader())
        {
            while (reader.Read())
            {
                var attachment = Decode<Models.OfflineAttachment>(reader, key, "attachment", 28 * 1024 * 1024);
                try
                {
                    if (Convert.ToHexString(SHA256.HashData(attachment.Content)) != attachment.Sha256)
                        throw new InvalidDataException("Ein gesicherter Anhang hat eine abweichende Prüfsumme.");
                }
                finally { CryptographicOperations.ZeroMemory(attachment.Content); }
                attachments++;
            }
        }
        return (messages, attachments);
    }

    private static SqliteConnection OpenSnapshot(string file, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var guard = Command(db, null, "PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY;");
            guard.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static byte[] ReadLimited(string path, int maximum)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 || stream.Length > maximum)
            throw new InvalidDataException("Die Größe der Offline-Sicherung ist ungültig oder überschreitet die festgelegte Grenze.");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Die Offline-Sicherung wurde während des Lesens geändert.");
        return data;
    }

    private static byte[] Unseal(byte[] file, char[] password)
    {
        ValidatePassword(password);
        var count = file.Length - BackupHeader - BackupTag;
        if (count <= BackupKey || !file.AsSpan(0, 8).SequenceEqual(BackupMagic))
            throw new InvalidDataException("Das Format der Offline-Sicherung wird nicht unterstützt.");
        var plain = new byte[count];
        try
        {
            using var cipher = BackupCipher(file, password);
            cipher.Decrypt(file.AsSpan(24, 12), file.AsSpan(BackupHeader, count), file.AsSpan(BackupHeader + count),
                plain, file.AsSpan(0, BackupHeader));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new InvalidDataException("Das Kennwort ist falsch oder die Offline-Sicherung wurde verändert.");
        }
    }

    private static void ValidatePassword(char[] password)
    {
        if (password.Length is < 16 or > 256)
            throw new InvalidDataException("Wähle ein Sicherungskennwort mit 16 bis 256 Zeichen.");
    }

    private static AesGcm BackupCipher(byte[] header, char[] password)
    {
        var utf8 = Encoding.UTF8.GetBytes(password);
        try
        {
            var key = Rfc2898DeriveBytes.Pbkdf2(utf8, header.AsSpan(8, 16), 600_000, HashAlgorithmName.SHA256, 32);
            try { return new AesGcm(key, 16); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
    }
}
