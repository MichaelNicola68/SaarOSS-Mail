// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public class ProtectedOAuthTokenStore(ILocalDataProtector protector, string directory, Action<string>? prepare = null, Action<string>? checkPath = null) : IOAuthTokenStore
{

    private string PathFor(string key)
    {
        prepare?.Invoke(directory);
        var path =
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".dat");
        checkPath?.Invoke(path);
        return path;
    }

    public OAuthMailToken? Read(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 256 * 1024) throw new OAuthMailException("Der geschützte OAuth-Eintrag ist unlesbar. Melde das Konto erneut an.", true);
        byte[]? plaintext = null;
        try
        {
            plaintext = protector.Unprotect(File.ReadAllBytes(path));
            return JsonSerializer.Deserialize<OAuthMailToken>(plaintext) ?? throw new JsonException();
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        { throw new OAuthMailException("Der geschützte OAuth-Eintrag ist unlesbar. Melde das Konto erneut an.", true); }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }

    public void Save(string key, OAuthMailToken token)
    {
        var path = PathFor(key);
        Directory.CreateDirectory(directory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(token);
        try
        {
            File.WriteAllBytes(temporary, protector.Protect(plaintext));
            File.Move(temporary, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Delete(string key)
    {
        try { File.Delete(PathFor(key)); }
        catch (DirectoryNotFoundException) { }
    }
}

