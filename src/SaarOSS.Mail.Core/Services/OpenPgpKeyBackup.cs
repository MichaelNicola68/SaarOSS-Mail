// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;

namespace SaarOSS.Mail.Services;

public static class OpenPgpKeyBackup
{
    private static ReadOnlySpan<byte> Magic => "SAARPGP1"u8;
    private const int HeaderSize = 8 + 16 + 12, TagSize = 16;

    public static string Save(string path, OpenPgpKeyMaterial material, char[] password)
    {
        var secret = material.Private ?? throw new InvalidDataException("Wähle einen privaten Schlüssel für die Schlüsselsicherung.");
        var plain = new byte[4 + material.Public.Length + secret.Length];
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(plain, material.Public.Length);
            material.Public.CopyTo(plain, 4);
            secret.CopyTo(plain, 4 + material.Public.Length);
            var result = new byte[HeaderSize + plain.Length + TagSize];
            Magic.CopyTo(result);
            RandomNumberGenerator.Fill(result.AsSpan(8, HeaderSize - 8));
            using (var cipher = Cipher(password, result))
                cipher.Encrypt(result.AsSpan(24, 12), plain, result.AsSpan(HeaderSize, plain.Length), result.AsSpan(HeaderSize + plain.Length), result.AsSpan(0, HeaderSize));
            var checkedResult = ReadMaterial(result, password);
            if (checkedResult.Info.Fingerprint != material.Info.Fingerprint || checkedResult.Info.Revoked != material.Info.Revoked ||
                !CryptographicOperations.FixedTimeEquals(secret, checkedResult.Private!))
                throw new InvalidDataException("Die Kontrollprüfung der Schlüsselsicherung ist fehlgeschlagen.");
            OpenPgpVault.WriteAtomic(Path.GetFullPath(path), result, overwrite: false);
            return Convert.ToHexString(SHA256.HashData(result));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static OpenPgpKeyMaterial Read(string path, char[] password)
    {
        var file = ReadBounded(path, HeaderSize + 4 + 2 * OpenPgpKeys.MaximumKeyBytes + TagSize);
        return ReadMaterial(file, password);
    }

    private static OpenPgpKeyMaterial ReadMaterial(byte[] file, char[] password)
    {
        var plain = Decode(file, password);
        try
        {
            if (plain.Length < 6) throw new InvalidDataException("Der geschützte Schlüsselinhalt ist unvollständig.");
            var publicSize = BinaryPrimitives.ReadInt32LittleEndian(plain);
            if (publicSize is < 1 or > OpenPgpKeys.MaximumKeyBytes || publicSize >= plain.Length - 4)
                throw new InvalidDataException("Die Schlüsselgrößen der Sicherung stimmen nicht.");
            var publicData = OpenPgpKeys.Read(plain.AsSpan(4, publicSize).ToArray());
            var secretBytes = plain.AsSpan(4 + publicSize).ToArray();
            try
            {
                var privateData = OpenPgpKeys.Read(secretBytes);
                if (publicData.Private is not null || privateData.Private is null || publicData.Info.Fingerprint != privateData.Info.Fingerprint)
                    throw new InvalidDataException("Öffentlicher und privater Schlüssel der Sicherung stimmen nicht überein.");
                return publicData with { Private = privateData.Private };
            }
            finally { CryptographicOperations.ZeroMemory(secretBytes); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static byte[] ReadBounded(string path, int maximum = OpenPgpKeys.MaximumKeyBytes)
    {
        using var input = File.OpenRead(path);
        if (input.Length < 1 || input.Length > maximum)
            throw new InvalidDataException("Die Schlüsseldatei ist leer oder überschreitet die Größenbegrenzung.");
        var data = new byte[(int)input.Length];
        input.ReadExactly(data);
        if (input.ReadByte() != -1) throw new InvalidDataException("Die Schlüsseldatei wurde während des Lesens geändert.");
        return data;
    }

    public static void SaveNewFile(string path, byte[] bytes) => OpenPgpVault.WriteAtomic(Path.GetFullPath(path), bytes, overwrite: false);

    private static byte[] Decode(byte[] file, char[] password)
    {
        if (file.Length <= HeaderSize + TagSize || !file.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("Die Datei ist keine unterstützte SaarOSS-Schlüsselsicherung.");
        var secret = new byte[file.Length - HeaderSize - TagSize];
        try
        {
            using var cipher = Cipher(password, file);
            cipher.Decrypt(file.AsSpan(24, 12), file.AsSpan(HeaderSize, secret.Length), file.AsSpan(HeaderSize + secret.Length), secret, file.AsSpan(0, HeaderSize));
            return secret;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new InvalidDataException("Das Sicherungskennwort ist falsch oder die Schlüsselsicherung wurde verändert.");
        }
    }

    private static AesGcm Cipher(char[] password, byte[] header)
    {
        if (password.Length is < 16 or > 256)
            throw new InvalidDataException("Das Sicherungskennwort muss 16 bis 256 Zeichen umfassen.");
        var utf8 = Encoding.UTF8.GetBytes(password);
        try
        {
            var key = Rfc2898DeriveBytes.Pbkdf2(utf8, header.AsSpan(8, 16), 600_000, HashAlgorithmName.SHA256, 32);
            try { return new AesGcm(key, TagSize); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
    }
}
