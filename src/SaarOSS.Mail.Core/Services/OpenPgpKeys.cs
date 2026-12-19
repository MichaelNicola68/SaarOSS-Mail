// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Bcpg.Sig;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Security;

namespace SaarOSS.Mail.Services;

public sealed record OpenPgpKeyInfo(string Fingerprint, string[] Identities, DateTime Created, DateTime? Expires,
    string Algorithm, bool Revoked, bool CanSign, bool CanEncrypt);

public sealed record OpenPgpKeyMaterial(byte[] Public, byte[]? Private, OpenPgpKeyInfo Info);

public static class OpenPgpKeys
{
    public const int MaximumKeyBytes = 256 * 1024;
    internal static readonly SecureRandom Random = new();
    private const int EncryptionFlags = KeyFlags.EncryptComms | KeyFlags.EncryptStorage;

    public static OpenPgpKeyMaterial Create(string name, string address, int days, char[] passphrase)
    {
        if (name.Length > 120 || name.Any(char.IsControl) || address.Length > 254 ||
            !MailboxAddress.TryParse(address, out var mailbox) || !string.Equals(mailbox.Address, address, StringComparison.Ordinal))
            throw new InvalidDataException("Name oder E-Mail-Adresse ist ungültig.");
        if (days is < 30 or > 1095 || passphrase.Length is < 16 or > 256)
            throw new InvalidDataException("Wähle 30 bis 1095 Gültigkeitstage und eine Passphrase mit 16 bis 256 Zeichen.");

        var rsa = new RsaKeyPairGenerator();
        rsa.Init(new Org.BouncyCastle.Crypto.KeyGenerationParameters(Random, 3072));
        var now = DateTime.UtcNow;
        var signing = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, rsa.GenerateKeyPair(), now);
        var encrypting = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, rsa.GenerateKeyPair(), now);
        var secret = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            var generator = new PgpKeyRingGenerator(PgpSignature.PositiveCertification, signing,
                string.IsNullOrWhiteSpace(name) ? address : name.Trim() + " <" + address + ">",
                SymmetricKeyAlgorithmTag.Aes256, HashAlgorithmTag.Sha256, secret, true,
                Usage(KeyFlags.CertifyOther | KeyFlags.SignData, days), null, Random);
            generator.AddSubKey(encrypting, Usage(EncryptionFlags, days), null, HashAlgorithmTag.Sha256);
            var ring = generator.GeneratePublicKeyRing();
            return new(ring.GetEncoded(), generator.GenerateSecretKeyRing().GetEncoded(), Describe(ring));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static PgpSignatureSubpacketVector Usage(int flags, int days)
    {
        var packets = new PgpSignatureSubpacketGenerator();
        packets.SetKeyFlags(false, flags);
        packets.SetKeyExpirationTime(false, days * 86400L);
        packets.SetPreferredSymmetricAlgorithms(false, [(int)SymmetricKeyAlgorithmTag.Aes256, (int)SymmetricKeyAlgorithmTag.Aes128]);
        packets.SetPreferredHashAlgorithms(false, [(int)HashAlgorithmTag.Sha256, (int)HashAlgorithmTag.Sha512]);
        return packets.Generate();
    }

    public static OpenPgpKeyMaterial Read(byte[] data)
    {
        var parsed = ReadObject(data);
        if (parsed is PgpPublicKeyRing publicRing)
            return new(publicRing.GetEncoded(), null, Describe(publicRing));
        if (parsed is not PgpSecretKeyRing privateRing)
            throw new InvalidDataException("Die Datei enthält keinen unterstützten OpenPGP-Schlüsselbund.");
        var keys = privateRing.GetSecretKeys().ToArray();
        if (keys.Length is < 1 or > 12 || keys.All(key => key.IsPrivateKeyEmpty) ||
            keys.Any(key => !key.IsPrivateKeyEmpty && (!StrongCipher(key.KeyEncryptionAlgorithm) ||
                key.S2k is null || key.S2k.IterationCount < 65536 ||
                key.S2kUsage != SecretKeyPacket.UsageSha1)))
            throw new InvalidDataException("Der private Schlüssel hat keinen unterstützten Passphrasenschutz.");
        using var buffer = new MemoryStream();
        foreach (var key in privateRing.GetPublicKeys()) key.Encode(buffer, forTransfer: true);
        var ring = new PgpPublicKeyRing(buffer.ToArray());
        return new(ring.GetEncoded(), privateRing.GetEncoded(), Describe(ring));
    }

    private static PgpObject ReadObject(byte[] data)
    {
        if (data.Length is < 1 or > MaximumKeyBytes)
            throw new InvalidDataException("OpenPGP-Schlüsseldateien dürfen höchstens 256 KiB groß sein.");
        try
        {
            using var source = new MemoryStream(data, writable: false);
            using var decoded = PgpUtilities.GetDecoderStream(source);
            var parser = new PgpObjectFactory(decoded);
            var value = parser.NextPgpObject();
            if (value is null || parser.NextPgpObject() is not null)
                throw new InvalidDataException("Die Datei muss genau einen OpenPGP-Schlüsselbund enthalten.");
            return value;
        }
        catch (Exception error) when (error is PgpException or ArgumentException or IOException)
        { throw new InvalidDataException("Die OpenPGP-Schlüsseldatei ist beschädigt oder verwendet ein nicht unterstütztes Format."); }
    }

    public static void CheckPassphrase(byte[] privateData, char[] passphrase)
    {
        var ring = new PgpSecretKeyRing(privateData);
        foreach (var key in ring.GetSecretKeys().Where(key => !key.IsPrivateKeyEmpty))
            Unlock(key, passphrase);
    }

    internal static PgpPrivateKey Unlock(PgpSecretKey secret, char[] passphrase)
    {
        try { return secret.ExtractPrivateKeyUtf8(passphrase) ?? throw new PgpException(); }
        catch (PgpException) { throw new InvalidDataException("Die Passphrase ist falsch oder der private Schlüssel ist beschädigt."); }
    }

    public static byte[] Armor(byte[] data)
    {
        using var output = new MemoryStream();
        using (var armor = new ArmoredOutputStream(output)) armor.Write(data);
        return output.ToArray();
    }

    public static byte[] CreateRevocation(OpenPgpKeyMaterial material, char[] passphrase)
    {
        var secret = new PgpSecretKeyRing(material.Private ??
            throw new InvalidDataException("Der private Schlüssel für den Widerruf fehlt.")).GetSecretKey();
        var generator = new PgpSignatureGenerator(secret.PublicKey.Algorithm, HashAlgorithmTag.Sha256);
        generator.InitSign(PgpSignature.KeyRevocation, Unlock(secret, passphrase), Random);
        return Armor(generator.GenerateCertification(secret.PublicKey).GetEncoded());
    }

    public static byte[] ApplyRevocation(byte[] publicData, byte[] revocation)
    {
        var ring = new PgpPublicKeyRing(publicData);
        var primary = ring.GetPublicKey();
        if (ReadObject(revocation) is not PgpSignatureList signatures || signatures.Count != 1 ||
            signatures[0].SignatureType != PgpSignature.KeyRevocation ||
            !CheckCertification(signatures[0], primary, primary, null))
            throw new InvalidDataException("Der Widerruf ist ungültig oder gehört zu einem anderen Schlüssel.");
        return PgpPublicKeyRing.InsertPublicKey(ring, PgpPublicKey.AddCertification(primary, signatures[0])).GetEncoded();
    }

    public static OpenPgpKeyInfo Describe(byte[] publicData) => Describe(new PgpPublicKeyRing(publicData));

    private static OpenPgpKeyInfo Describe(PgpPublicKeyRing ring)
    {
        var primary = ring.GetPublicKey();
        if (ring.GetPublicKeys().Take(13).Count() > 12 || !primary.IsMasterKey ||
            primary.Version != 4 || !StrongRsa(primary))
            throw new InvalidDataException("Unterstützt werden OpenPGP-v4-Schlüssel mit mindestens 3072 Bit RSA.");
        var now = DateTime.UtcNow;
        var identities = Identities(primary, now).ToArray();
        var newest = identities.OrderByDescending(item => item.Certification.CreationTime).FirstOrDefault().Certification;
        if (newest is null)
            throw new InvalidDataException("Der Schlüssel hat keine unterstützte, kryptografisch geprüfte Selbstbescheinigung.");
        var expires = Expiration(primary, newest);
        var active = !Revoked(primary, primary) && (expires is null || expires > now) && primary.CreationTime <= now;
        return new(Fingerprint(primary), identities.Select(item => item.Id).ToArray(), primary.CreationTime,
            expires, $"RSA {primary.BitStrength} · OpenPGP v{primary.Version}", Revoked(primary, primary),
            active && (Flags(newest) & KeyFlags.SignData) != 0, active && EncryptionKeys(ring, now).Any());
    }

    public static bool HasIdentity(byte[] publicData, string address)
    {
        var expected = AddressBookRules.CanonicalEmail(address);
        return !string.IsNullOrEmpty(expected) && Describe(publicData).Identities
            .Any(id => MailboxAddress.TryParse(id, out var mailbox) &&
                string.Equals(AddressBookRules.CanonicalEmail(mailbox.Address), expected, StringComparison.OrdinalIgnoreCase));
    }

    internal static PgpPublicKey SelectEncryptionKey(byte[] data, string address)
    {
        if (!HasIdentity(data, address) || !Describe(data).CanEncrypt)
            throw new InvalidDataException("Der Schlüssel ist für diese Adresse nicht zur Verschlüsselung verwendbar.");
        var keys = EncryptionKeys(new PgpPublicKeyRing(data), DateTime.UtcNow).Take(2).ToArray();
        if (keys.Length != 1)
            throw new InvalidDataException("Für einen Schlüsselbund sind mehrere aktive Verschlüsselungsschlüssel vorhanden.");
        return keys[0];
    }

    internal static bool HasPrivateEncryptionKey(OpenPgpKeyMaterial material, string address)
    {
        if (material.Private is null) return false;
        var selected = SelectEncryptionKey(material.Public, address);
        var secret = new PgpSecretKeyRing(material.Private).GetSecretKey(selected.KeyId);
        return secret is { IsPrivateKeyEmpty: false } && Fingerprint(secret.PublicKey) == Fingerprint(selected);
    }

    private static IEnumerable<PgpPublicKey> EncryptionKeys(PgpPublicKeyRing ring, DateTime now)
    {
        var primary = ring.GetPublicKey();
        foreach (var key in ring.GetPublicKeys())
        {
            if (!key.IsEncryptionKey || !StrongRsa(key) || key.CreationTime > now || Revoked(primary, key)) continue;
            var certification = key.IsMasterKey
                ? Identities(key, now).Select(item => item.Certification).OrderByDescending(sig => sig.CreationTime).FirstOrDefault()
                : key.GetSignaturesOfType(PgpSignature.SubkeyBinding)
                    .Where(sig => ActiveCertification(sig, now) && CheckCertification(sig, primary, key, null))
                    .OrderByDescending(sig => sig.CreationTime).FirstOrDefault();
            if (certification is not null && (Flags(certification) & EncryptionFlags) != 0 &&
                (Expiration(key, certification) is not { } expiration || expiration > now)) yield return key;
        }
    }

    private static IEnumerable<(string Id, PgpSignature Certification)> Identities(PgpPublicKey primary, DateTime now)
    {
        foreach (var id in primary.GetUserIds().Take(32))
        {
            if (id.Length > 400 || id.Any(ch => char.IsControl(ch) ||
                char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)) continue;
            var signatures = primary.GetSignaturesForId(id)?.Take(64).ToArray() ?? [];
            if (signatures.Any(sig => sig.SignatureType == PgpSignature.CertificationRevocation &&
                CheckCertification(sig, primary, primary, id))) continue;
            var certification = signatures.Where(sig => PgpSignature.IsCertification(sig.SignatureType) &&
                ActiveCertification(sig, now) && CheckCertification(sig, primary, primary, id))
                .OrderByDescending(sig => sig.CreationTime).FirstOrDefault();
            if (certification is not null) yield return (id, certification);
        }
    }

    private static bool Revoked(PgpPublicKey primary, PgpPublicKey key) =>
        key.GetSignaturesOfType(key.IsMasterKey ? PgpSignature.KeyRevocation : PgpSignature.SubkeyRevocation)
            .Any(sig => sig.KeyId != primary.KeyId || CheckCertification(sig, primary, key, null));

    private static bool CheckCertification(PgpSignature signature, PgpPublicKey primary, PgpPublicKey key, string? id)
    {
        try
        {
            signature.InitVerify(primary);
            return id is not null ? signature.VerifyCertification(id, key) : key.IsMasterKey
                ? signature.VerifyCertification(key)
                : signature.VerifyCertification(primary, key);
        }
        catch (PgpException) { return false; }
    }

    private static DateTime? Expiration(PgpPublicKey key, PgpSignature signature) =>
        signature.GetHashedSubPackets()?.GetKeyExpirationTime() is > 0 and <= uint.MaxValue and var seconds
            ? key.CreationTime.AddSeconds(seconds) : null;

    private static bool ActiveCertification(PgpSignature signature, DateTime now)
    {
        var seconds = signature.GetHashedSubPackets()?.GetSignatureExpirationTime() ?? 0;
        return StrongHash(signature.HashAlgorithm) && signature.CreationTime <= now &&
            (seconds == 0 || seconds is > 0 and <= uint.MaxValue && signature.CreationTime.AddSeconds(seconds) > now);
    }

    private static int Flags(PgpSignature signature) => signature.GetHashedSubPackets()?.GetKeyFlags() ?? 0;
    internal static bool StrongHash(HashAlgorithmTag hash) => hash is HashAlgorithmTag.Sha256 or HashAlgorithmTag.Sha384 or HashAlgorithmTag.Sha512;
    internal static bool StrongCipher(SymmetricKeyAlgorithmTag cipher) => cipher is SymmetricKeyAlgorithmTag.Aes128 or SymmetricKeyAlgorithmTag.Aes192 or SymmetricKeyAlgorithmTag.Aes256;
    private static bool StrongRsa(PgpPublicKey key) => key.BitStrength is >= 3072 and <= 4096 &&
        key.Algorithm is PublicKeyAlgorithmTag.RsaGeneral or PublicKeyAlgorithmTag.RsaSign or PublicKeyAlgorithmTag.RsaEncrypt;
    internal static string Fingerprint(PgpPublicKey key) => Convert.ToHexString(key.GetFingerprint());
}
