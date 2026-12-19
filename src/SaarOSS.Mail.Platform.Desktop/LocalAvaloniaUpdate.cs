// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using System.Text.Json;

namespace SaarOSS.Mail.Platform;

public sealed record LocalUpdateManifest(string Product, string Platform, string Version, string Changes, string Sha256);

public static class LocalAvaloniaUpdate
{
    private const long PackageLimit = 600L * 1024 * 1024;

    private static byte[] ReadLimited(string path, int limit)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 || stream.Length > limit) throw new InvalidDataException("Die Prüfdatei hat eine unzulässige Größe.");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    public static LocalUpdateManifest Inspect(string manifestPath, string publicKey, string current)
    {
        var bytes = ReadLimited(manifestPath, 256 * 1024);
        var signature = Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(ReadLimited(manifestPath + ".sig", 16 * 1024)));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        if (rsa.KeySize < 2048 || !rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("Die Signatur der Aktualisierungsbeschreibung ist ungültig.");
        var manifest = JsonSerializer.Deserialize<LocalUpdateManifest>(bytes) ?? throw new InvalidDataException("Die Updatebeschreibung fehlt.");
        if (manifest.Product != "SaarOSS.Mail.Desktop.Avalonia" || manifest.Platform != "win-x64" ||
            manifest.Changes is not { Length: > 0 and <= 4096 } || manifest.Sha256 is not { Length: 64 } || !manifest.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Das Manifest passt nicht zur Avalonia-Ausgabe oder enthält unvollständige Angaben.");
        SaarOssUpdateVersion.EnsureNewer(manifest.Version, current);
        return manifest;
    }

    public static FileStream OpenVerifiedInstaller(string directory, LocalUpdateManifest manifest)
    {
        SaarOssUpdateVersion.Validate(manifest.Version);
        var path = Path.Combine(directory, $"SaarOSS-Mail-{manifest.Version}-Avalonia-Setup.exe");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length is < 1 || stream.Length > PackageLimit ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Dateigröße oder SHA-256-Prüfsumme des Installers stimmt nicht.");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
