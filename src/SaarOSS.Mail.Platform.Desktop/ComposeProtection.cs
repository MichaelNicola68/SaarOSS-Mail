// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Platform;

public static class ComposeProtection
{
    public static ILocalDataProtector ForProfile(DesktopProfile profile) => OperatingSystem.IsWindows()
        ? new WindowsDraftProtection()
        : new SecretServiceProtection(new SecretServiceCredentialStore(profile.CredentialNamespace + "/Nachrichteneditor"),
            "Entwuerfe-und-Signaturen", "SaarOSS Mail Avalonia · Editor 1"u8.ToArray());

    public static ILocalDataProtector ForContacts(DesktopProfile profile) => OperatingSystem.IsWindows()
        ? new WindowsDraftProtection()
        : new SecretServiceProtection(new SecretServiceCredentialStore(profile.CredentialNamespace + "/Adressbuch"),
            "Lokales-Adressbuch", "SaarOSS Mail Avalonia · Adressbuch 1"u8.ToArray());

    public static ILocalDataProtector ForOpenPgp(DesktopProfile profile) => ForArea(profile, "OpenPGP", "OpenPGP-Schluessel");
    public static ILocalDataProtector ForOffline(DesktopProfile profile) => ForArea(profile, "Offline", "Offline-Nachrichtenspeicher");
    public static ILocalDataProtector ForRules(DesktopProfile profile) => ForArea(profile, "Regeln", "Regeln-und-Protokoll");

    private static ILocalDataProtector ForArea(DesktopProfile profile, string area, string key) => OperatingSystem.IsWindows()
        ? new WindowsDraftProtection()
        : new SecretServiceProtection(new SecretServiceCredentialStore(profile.CredentialNamespace + "/" + area),
            key, System.Text.Encoding.UTF8.GetBytes("SaarOSS Mail Avalonia · " + area + " 1"));

    private sealed class SecretServiceProtection(ICredentialStore wallet, string keyName, byte[] purpose) : ILocalDataProtector
    {
        private const int NonceLength = 12;
        private const int TagLength = 16;
        private const int HeaderLength = 1 + NonceLength + TagLength;

        public byte[] Protect(byte[] plaintext)
        {
            var key = Key(create: true);
            try
            {
                var result = new byte[HeaderLength + plaintext.Length];
                result[0] = 1;
                var nonce = result.AsSpan(1, NonceLength);
                RandomNumberGenerator.Fill(nonce);
                using var aes = new AesGcm(key, TagLength);
                aes.Encrypt(nonce, plaintext, result.AsSpan(HeaderLength), result.AsSpan(1 + NonceLength, TagLength), purpose);
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        public byte[] Unprotect(byte[] ciphertext)
        {
            if (ciphertext.Length <= HeaderLength || ciphertext[0] != 1)
                throw new CryptographicException("Die geschützte Ablage hat ein unbekanntes Format.");
            var key = Key(create: false);
            var result = new byte[ciphertext.Length - HeaderLength];
            try
            {
                using var aes = new AesGcm(key, TagLength);
                aes.Decrypt(ciphertext.AsSpan(1, NonceLength), ciphertext.AsSpan(HeaderLength),
                    ciphertext.AsSpan(1 + NonceLength, TagLength), result, purpose);
                return result;
            }
            catch { CryptographicOperations.ZeroMemory(result); throw; }
            finally { CryptographicOperations.ZeroMemory(key); }
        }

        private byte[] Key(bool create)
        {
            byte[] key;
            try { key = Convert.FromBase64String(wallet.Read(keyName)); }
            catch (AccountCredentialMissingException) when (create)
            {
                key = RandomNumberGenerator.GetBytes(32);
                try { wallet.Save(keyName, "", Convert.ToBase64String(key)); }
                catch { CryptographicOperations.ZeroMemory(key); throw; }
            }
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("Der Schlüssel für die geschützte Ablage ist ungültig.");
        }
    }
}
