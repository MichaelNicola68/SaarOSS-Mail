// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed class ProtectedContactStore(string directory, ILocalDataProtector protector)
{
    public const int MaximumBytes = 20 * 1024 * 1024 + 128 * 1024;
    public const string FileName = "contacts.dat";
    private string PathName => Path.Combine(directory, FileName);
    private string PendingName => PathName + ".pending";

    public AddressBookDocument Load()
    {
        if (!Directory.Exists(directory)) return new();
        using var locked = Acquire();
        var result = ReadCurrent();
        if (File.Exists(PendingName)) { ProfileRestoreTransaction.RejectLink(PendingName); File.Delete(PendingName); }
        return result;
    }

    public AddressBookDocument Save(AddressBookDocument proposed, CancellationToken token = default, Action? staged = null)
    {
        ProfileRestoreTransaction.RejectLink(directory);
        Directory.CreateDirectory(directory);
        using var locked = Acquire();
        var current = ReadCurrent();
        if (current.Revision != proposed.Revision)
            throw new IOException("Das Adressbuch wurde inzwischen geändert. Lade es neu und prüfe deine Änderung.");
        var committed = proposed with { Revision = Guid.NewGuid() };
        var bytes = Encode(committed, protector);
        ProfileRestoreTransaction.RejectLink(PendingName);
        if (File.Exists(PendingName)) File.Delete(PendingName);
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(PendingName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            staged?.Invoke();
            token.ThrowIfCancellationRequested();
            ProfileRestoreTransaction.RejectLink(PathName);
            File.Move(PendingName, PathName, overwrite: true);
            return committed;
        }
        finally { if (File.Exists(PendingName)) File.Delete(PendingName); }
    }

    private FileStream Acquire()
    {
        var path = PathName + ".lock";
        ProfileRestoreTransaction.RejectLink(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private AddressBookDocument ReadCurrent()
    {
        ProfileRestoreTransaction.RejectLink(PathName);
        using var stream = OpenIfPresent(PathName);
        if (stream is null) return new();
        if (stream.Length is < 1 or > MaximumBytes) throw new InvalidDataException("Die geschützte Adressbuchdatei überschreitet das Limit.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Decode(bytes, protector);

        static FileStream? OpenIfPresent(string path)
        {
            try { return File.OpenRead(path); }
            catch (FileNotFoundException) { return null; }
        }
    }

    public static AddressBookDocument Decode(byte[]? raw, ILocalDataProtector protector)
    {
        if (raw is null) return new();
        if (raw.Length is < 1 or > MaximumBytes) throw new InvalidDataException("Ungültige Größe der geschützten Kontaktdatei.");
        var plain = protector.Unprotect(raw);
        try
        {
            if (plain.Length > MaximumBytes) throw new InvalidDataException("Ungültige Größe der entschlüsselten Kontaktdatei.");
            var document = JsonSerializer.Deserialize<AddressBookDocument>(plain) ?? throw new InvalidDataException("Die Kontaktdatei ist unlesbar.");
            AddressBookRules.Validate(document);
            return document;
        }
        catch (JsonException) { throw new InvalidDataException("Die geschützte Kontaktdatei enthält ungültige Daten."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static byte[] Encode(AddressBookDocument document, ILocalDataProtector protector)
    {
        AddressBookRules.Validate(document);
        var plain = JsonSerializer.SerializeToUtf8Bytes(document);
        try
        {
            if (plain.Length > MaximumBytes - 128 * 1024) throw new InvalidDataException("Der Adressbuchinhalt überschreitet das Speicherlimit.");
            var encrypted = protector.Protect(plain);
            if (encrypted.Length is < 1 or > MaximumBytes) throw new InvalidDataException("Die verschlüsselte Kontaktdatei überschreitet das Speicherlimit.");
            return encrypted;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

