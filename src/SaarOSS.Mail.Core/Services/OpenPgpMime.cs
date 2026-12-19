// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;

namespace SaarOSS.Mail.Services;

public enum OpenPgpMode { None, Encrypt, Sign, EncryptAndSign }
public enum OpenPgpSignatureStatus { None, UnknownKey, Unconfirmed, Confirmed, Invalid, Expired, Revoked, Unsupported }

public sealed record OpenPgpSigner(OpenPgpKeyMaterial Material, string Address, char[] Passphrase);
public sealed record OpenPgpRecipient(byte[] PublicKey, string Address);
public sealed record OpenPgpIdentity(byte[] PublicKey, string[] ConfirmedAddresses);
public sealed record OpenPgpReading(MimeEntity Content, bool Encrypted, OpenPgpSignatureStatus Signature, string? Fingerprint);

public static class OpenPgpMime
{
    public const int MaximumMimeBytes = 32 * 1024 * 1024;
    private const int MaximumSignatureBytes = 32 * 1024;
    private const string EncryptionProtocol = "application/pgp-encrypted";
    private const string SignatureProtocol = "application/pgp-signature";
    private static FormatOptions Canonical
    {
        get
        {
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            format.EnsureNewLine = true;
            return format;
        }
    }

    public static bool IsEncrypted(ContentType? type) => type?.IsMimeType("multipart", "encrypted") == true;
    public static bool IsSigned(ContentType? type) => type?.IsMimeType("multipart", "signed") == true &&
        string.Equals(type.Parameters["protocol"], SignatureProtocol, StringComparison.OrdinalIgnoreCase);

    public static MimeEntity Protect(MimeEntity content, OpenPgpMode mode, IReadOnlyList<OpenPgpRecipient> recipients,
        OpenPgpSigner? signer, bool hasBlindCopy)
    {
        var encrypt = mode is OpenPgpMode.Encrypt or OpenPgpMode.EncryptAndSign;
        var sign = mode is OpenPgpMode.Sign or OpenPgpMode.EncryptAndSign;
        if (!Enum.IsDefined(mode)) throw new InvalidDataException("Der gewählte OpenPGP-Modus ist ungültig.");
        if (encrypt && hasBlindCopy)
            throw new InvalidDataException("Verschlüsselter Versand mit BCC ist gesperrt. Schlüsselkennungen könnten die BCC-Zuordnung offenlegen.");
        if (sign)
        {
            if (signer is null) throw new InvalidDataException("Ein eigener privater Signaturschlüssel ist erforderlich.");
            content = Sign(content, signer);
        }
        return encrypt ? Encrypt(content, recipients) : content;
    }

    private static MimeEntity Sign(MimeEntity content, OpenPgpSigner signer)
    {
        var info = OpenPgpKeys.Describe(signer.Material.Public);
        if (!info.CanSign || !OpenPgpKeys.HasIdentity(signer.Material.Public, signer.Address) || signer.Material.Private is null)
            throw new InvalidDataException("Für das Absenderkonto fehlt ein gültiger privater Signaturschlüssel.");
        var secret = new PgpSecretKeyRing(signer.Material.Private).GetSecretKey();
        if (OpenPgpKeys.Fingerprint(secret.PublicKey) != info.Fingerprint)
            throw new InvalidDataException("Öffentlicher und privater Schlüssel stimmen nicht überein.");
        var generator = new PgpSignatureGenerator(secret.PublicKey.Algorithm, HashAlgorithmTag.Sha256);
        generator.InitSign(PgpSignature.BinaryDocument, OpenPgpKeys.Unlock(secret, signer.Passphrase), OpenPgpKeys.Random);
        content.Prepare(EncodingConstraint.SevenBit, 76);
        using var canonical = Serialize(content);
        generator.Update(canonical.GetBuffer(), 0, (int)canonical.Length);
        var signature = OpenPgpKeys.Armor(generator.Generate().GetEncoded());
        var result = new Multipart("signed") { content, Part("pgp-signature", signature) };
        result.ContentType.Parameters["protocol"] = SignatureProtocol;
        result.ContentType.Parameters["micalg"] = "pgp-sha256";
        return result;
    }

    private static MimeEntity Encrypt(MimeEntity content, IReadOnlyList<OpenPgpRecipient> recipients)
    {
        if (recipients.Count is < 1 or > 51) throw new InvalidDataException("Die OpenPGP-Empfängerliste ist unvollständig oder zu groß.");
        var keys = recipients.Select(recipient => OpenPgpKeys.SelectEncryptionKey(recipient.PublicKey, recipient.Address))
            .DistinctBy(OpenPgpKeys.Fingerprint).ToArray();
        if (keys.Select(key => key.KeyId).Distinct().Count() != keys.Length)
            throw new InvalidDataException("Die Empfängerschlüssel besitzen mehrdeutige Schlüsselkennungen.");
        var encryptor = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, withIntegrityPacket: true, OpenPgpKeys.Random);
        foreach (var key in keys) encryptor.AddMethod(key);
        using var plain = Serialize(content);
        using var output = new MemoryStream();
        using (var encrypted = encryptor.Open(output, new byte[65536]))
        {
            var literal = new PgpLiteralDataGenerator();
            using var payload = literal.Open(encrypted, PgpLiteralData.Binary, "", plain.Length, DateTime.UnixEpoch);
            plain.CopyTo(payload);
        }
        var result = new Multipart("encrypted")
        {
            Part("pgp-encrypted", "Version: 1\r\n"u8.ToArray()),
            Part("octet-stream", OpenPgpKeys.Armor(output.ToArray()))
        };
        result.ContentType.Parameters["protocol"] = EncryptionProtocol;
        return result;
    }

    public static OpenPgpReading Read(MimeEntity entity, IReadOnlyList<OpenPgpIdentity> identities, string sender,
        OpenPgpKeyMaterial? own = null, char[]? passphrase = null, CancellationToken token = default)
    {
        var encrypted = IsEncrypted(entity.ContentType);
        if (encrypted)
        {
            if (own?.Private is null || passphrase is null)
                throw new InvalidDataException("Wähle einen privaten Schlüssel und gib seine Passphrase ein, um die Nachricht zu entschlüsseln.");
            entity = Decrypt(entity, own.Private, passphrase, token);
            if (IsEncrypted(entity.ContentType))
            {
                entity.Dispose();
                throw new InvalidDataException("Mehrfach verschachtelte OpenPGP-Verschlüsselung wird nicht verarbeitet.");
            }
        }
        if (!IsSigned(entity.ContentType)) return new(entity, encrypted, OpenPgpSignatureStatus.None, null);
        if (entity is not Multipart { Count: 2 } signed || signed[1] is not MimePart { Content: not null } signature ||
            !signature.ContentType.IsMimeType("application", "pgp-signature"))
            throw new InvalidDataException("Der Aufbau der OpenPGP-Signatur ist ungültig.");
        return Verify(signed[0], signature, encrypted, identities, sender, token);
    }

    private static MimeEntity Decrypt(MimeEntity entity, byte[] privateData, char[] passphrase, CancellationToken token)
    {
        var maximumCipher = MaximumMimeBytes * 3 / 2;
        if (entity is not Multipart { Count: 2 } parts || parts[0] is not MimePart { Content: not null } metadata ||
            parts[1] is not MimePart { Content: not null } cipher || !metadata.ContentType.IsMimeType("application", "pgp-encrypted") ||
            !cipher.ContentType.IsMimeType("application", "octet-stream") ||
            !string.Equals(entity.ContentType.Parameters["protocol"], EncryptionProtocol, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Der Aufbau der verschlüsselten PGP/MIME-Nachricht wird nicht unterstützt.");
        using var version = DecodePart(metadata, 80, token);
        if (Encoding.ASCII.GetString(version.GetBuffer(), 0, (int)version.Length).Trim() != "Version: 1")
            throw new InvalidDataException("Die PGP/MIME-Versionsangabe ist ungültig.");
        using var encoded = DecodePart(cipher, maximumCipher, token);
        try
        {
            using var decoded = PgpUtilities.GetDecoderStream(encoded);
            var parser = new PgpObjectFactory(decoded);
            if (Next(parser) is not PgpEncryptedDataList entries || entries.Count is < 1 or > 51)
                throw new InvalidDataException("Die Liste der OpenPGP-Empfänger ist ungültig.");
            var ring = new PgpSecretKeyRing(privateData);
            var candidates = entries.GetEncryptedDataObjects().OfType<PgpPublicKeyEncryptedData>()
                .Where(entry => ring.GetSecretKey(entry.KeyId) is { IsPrivateKeyEmpty: false }).Take(2).ToArray();
            if (candidates.Length != 1)
                throw new InvalidDataException("Der gewählte private Schlüssel ist für diese Nachricht nicht eindeutig verwendbar.");
            var entry = candidates[0];
            if (!entry.IsIntegrityProtected()) throw new InvalidDataException("OpenPGP-Inhalte ohne Integritätsschutz werden blockiert.");
            var secret = OpenPgpKeys.Unlock(ring.GetSecretKey(entry.KeyId), passphrase);
            if (!OpenPgpKeys.StrongCipher(entry.GetSymmetricAlgorithm(secret)))
                throw new InvalidDataException("Das verwendete OpenPGP-Verschlüsselungsverfahren wird nicht akzeptiert.");
            using var plaintext = new MemoryStream();
            try
            {
                using var stream = entry.GetDataStream(secret);
                CopyBounded(stream, plaintext, MaximumMimeBytes + 65536, token);
                if (!entry.Verify() || parser.NextPgpObject() is not null)
                    throw new InvalidDataException("Die Integritätsprüfung ist fehlgeschlagen. Der Inhalt wurde verworfen.");
                plaintext.Position = 0;
                var inner = new PgpObjectFactory(plaintext);
                return ReadLiteral(inner, Next(inner), token);
            }
            finally { CryptographicOperations.ZeroMemory(plaintext.GetBuffer()); }
        }
        catch (Exception error) when (error is PgpException or ArgumentException or IOException)
        { throw new InvalidDataException("Die verschlüsselte Nachricht ist beschädigt oder verwendet ein nicht unterstütztes OpenPGP-Verfahren."); }
    }

    private static MimeEntity ReadLiteral(PgpObjectFactory outer, PgpObject? value, CancellationToken token)
    {
        using var uncompressed = new MemoryStream();
        Stream? decompression = null;
        try
        {
            PgpObjectFactory parser = outer;
            if (value is PgpCompressedData compression)
            {
                if (compression.Algorithm is not (CompressionAlgorithmTag.Zip or CompressionAlgorithmTag.ZLib))
                    throw new InvalidDataException("Das OpenPGP-Kompressionsformat wird nicht unterstützt.");
                decompression = compression.GetDataStream();
                CopyBounded(decompression, uncompressed, MaximumMimeBytes + 65536, token);
                uncompressed.Position = 0;
                parser = new PgpObjectFactory(uncompressed);
                value = Next(parser);
            }
            if (value is not PgpLiteralData literal)
                throw new InvalidDataException("Der entschlüsselte Paketaufbau wird nicht unterstützt.");
            using var mime = new MemoryStream();
            try
            {
                CopyBounded(literal.GetInputStream(), mime, MaximumMimeBytes, token);
                if (parser.NextPgpObject() is not null || parser != outer && outer.NextPgpObject() is not null)
                    throw new InvalidDataException("Unerwartete zusätzliche OpenPGP-Daten wurden verworfen.");
                mime.Position = 0;
                var settings = ParserOptions.Default.Clone();
                settings.MaxMimeDepth = 16;
                settings.MaxHeaderLength = 16 * 1024;
                return MimeEntity.Load(settings, mime, MimeContentStorage.Memory, token);
            }
            finally { CryptographicOperations.ZeroMemory(mime.GetBuffer()); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(uncompressed.GetBuffer());
            decompression?.Dispose();
        }
    }

    private static OpenPgpReading Verify(MimeEntity content, MimePart part, bool encrypted, IReadOnlyList<OpenPgpIdentity> identities,
        string sender, CancellationToken token)
    {
        OpenPgpReading Result(OpenPgpSignatureStatus status, string? fingerprint = null) => new(content, encrypted, status, fingerprint);
        try
        {
            using var bytes = DecodePart(part, MaximumSignatureBytes, token);
            using var stream = PgpUtilities.GetDecoderStream(bytes);
            var factory = new PgpObjectFactory(stream);
            if (factory.NextPgpObject() is not PgpSignatureList signatures || signatures.Count != 1 || factory.NextPgpObject() is not null)
                return Result(OpenPgpSignatureStatus.Unsupported);
            var signature = signatures[0];
            if (!OpenPgpKeys.StrongHash(signature.HashAlgorithm) || signature.Version != 4 ||
                signature.SignatureType is not (PgpSignature.BinaryDocument or PgpSignature.CanonicalTextDocument) ||
                signature.CreationTime > DateTime.UtcNow.AddMinutes(5))
                return Result(OpenPgpSignatureStatus.Unsupported);
            var matches = identities.Select(identity => (identity, Key: new PgpPublicKeyRing(identity.PublicKey).GetPublicKey()))
                .Where(candidate => candidate.Key.KeyId == signature.KeyId).Take(2).ToArray();
            if (matches.Length != 1) return Result(OpenPgpSignatureStatus.UnknownKey);
            var (identity, key) = matches[0];
            var fingerprint = OpenPgpKeys.Fingerprint(key);
            using var canonical = Serialize(content, token);
            signature.InitVerify(key);
            signature.Update(canonical.GetBuffer(), 0, (int)canonical.Length);
            if (!signature.Verify()) return Result(OpenPgpSignatureStatus.Invalid, fingerprint);
            var now = DateTime.UtcNow;
            var info = OpenPgpKeys.Describe(identity.PublicKey);
            if (info.Revoked) return Result(OpenPgpSignatureStatus.Revoked, fingerprint);
            if (info.Expires <= now || signature.GetHashedSubPackets()?.GetSignatureExpirationTime() is > 0 and <= uint.MaxValue and var seconds &&
                signature.CreationTime.AddSeconds(seconds) <= now)
                return Result(OpenPgpSignatureStatus.Expired, fingerprint);
            if (!info.CanSign || signature.CreationTime < info.Created || signature.CreationTime > now)
                return Result(OpenPgpSignatureStatus.Unsupported, fingerprint);
            var trusted = identity.ConfirmedAddresses.Contains(AddressBookRules.CanonicalEmail(sender), StringComparer.OrdinalIgnoreCase) &&
                OpenPgpKeys.HasIdentity(identity.PublicKey, sender);
            return Result(trusted ? OpenPgpSignatureStatus.Confirmed : OpenPgpSignatureStatus.Unconfirmed, fingerprint);
        }
        catch (Exception error) when (error is PgpException or ArgumentException or IOException or InvalidDataException)
        { return Result(OpenPgpSignatureStatus.Invalid); }
    }

    private static PgpObject? Next(PgpObjectFactory parser)
    {
        var next = parser.NextPgpObject();
        return next is PgpMarker ? parser.NextPgpObject() : next;
    }

    private static MimePart Part(string subtype, byte[] bytes) => new("application", subtype)
    {
        Content = new MimeContent(new MemoryStream(bytes, writable: false)),
        ContentTransferEncoding = ContentEncoding.SevenBit
    };

    private static MemoryStream DecodePart(MimePart part, int maximum, CancellationToken token)
    {
        var memory = new MemoryStream();
        try
        {
            part.Content!.DecodeTo(new AttachmentLimitedWriteStream(memory, maximum), token);
            memory.Position = 0;
            return memory;
        }
        catch { memory.Dispose(); throw; }
    }

    private static MemoryStream Serialize(MimeEntity entity, CancellationToken token = default)
    {
        var memory = new WipingMemoryStream();
        try
        {
            entity.WriteTo(Canonical, new AttachmentLimitedWriteStream(memory, MaximumMimeBytes), token);
            memory.Position = 0;
            return memory;
        }
        catch { memory.Dispose(); throw; }
    }

    private static void CopyBounded(Stream source, Stream destination, int limit, CancellationToken token)
    {
        var buffer = new byte[32 * 1024];
        using var output = new AttachmentLimitedWriteStream(destination, limit);
        try
        {
            int count;
            while ((count = source.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, count);
            }
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private sealed class WipingMemoryStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) CryptographicOperations.ZeroMemory(GetBuffer());
            base.Dispose(disposing);
        }
    }
}
