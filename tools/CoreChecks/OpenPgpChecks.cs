// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MimeKit;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Bcpg.Sig;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Security;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class OpenPgpChecks
{
    public static int Run()
    {
        const string alice = "alice@example.invalid", bob = "bob@example.invalid", carol = "carol@example.invalid";
        var root = Path.Combine(Path.GetTempPath(), "SaarOSS-OpenPGP-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var password = "ausschliesslich-synthetische-passphrase".ToCharArray();
        var backupPassword = "ausschliesslich-synthetisches-sicherungskennwort".ToCharArray();
        var failed = 0;
        try
        {
            var own = OpenPgpKeys.Create("Alice Test", alice, 365, password);
            var recipient = OpenPgpKeys.Create("Bob Test", bob, 365, password);
            var second = OpenPgpKeys.Create("Carol Test", carol, 365, password);
            Check("Zufällige Schlüssel mit 40-stelligen Fingerabdrücken und eigenem Verschlüsselungsunterschlüssel",
                () => own.Info is { CanSign: true, CanEncrypt: true, Expires: not null } &&
                    own.Info.Fingerprint.Length == 40 && own.Info.Fingerprint != recipient.Info.Fingerprint &&
                    new PgpPublicKeyRing(own.Public).GetPublicKeys().Count() == 2);
            Check("Öffentliche ASCII-Datei enthält keine privaten Pakete und liefert denselben Fingerabdruck",
                () => OpenPgpKeys.Read(OpenPgpKeys.Armor(own.Public)) is { Private: null } parsed && parsed.Info.Fingerprint == own.Info.Fingerprint);
            Check("Geschützter privater Schlüssel lässt sich als Binärdatei und ASC einlesen",
                () => OpenPgpKeys.Read(OpenPgpKeys.Armor(own.Private!)).Info.Fingerprint == own.Info.Fingerprint &&
                    OpenPgpKeys.Read(own.Private!).Private is not null);
            Check("Falsche Passphrase wird blockiert", () => Throws<InvalidDataException>(() =>
                OpenPgpKeys.CheckPassphrase(own.Private!, "falsche-test-passphrase".ToCharArray())));
            Check("Manipulierte oder übergroße Schlüsseldateien werden verworfen", () =>
                Throws<InvalidDataException>(() => OpenPgpKeys.Read("kein Schlüssel"u8.ToArray())) &&
                Throws<InvalidDataException>(() => OpenPgpKeys.Read(new byte[OpenPgpKeys.MaximumKeyBytes + 1])) &&
                Throws<InvalidDataException>(() => OpenPgpKeys.Read([.. own.Public, .. recipient.Public])));
            Check("Verifizierter Widerruf des Primärschlüssels blockiert neue Verschlüsselung",
                () => OpenPgpKeys.Describe(OpenPgpKeys.ApplyRevocation(own.Public, OpenPgpKeys.CreateRevocation(own, password))) is
                    { Revoked: true, CanSign: false, CanEncrypt: false });
            Check("Ein Widerruf durch einen fremden Schlüssel wird abgelehnt", () => Throws<InvalidDataException>(() =>
                OpenPgpKeys.ApplyRevocation(own.Public, OpenPgpKeys.CreateRevocation(recipient, password))));
            Check("Abgelaufener RSA-Schlüssel bleibt erkennbar, wird aber für neue Nachrichten gesperrt", () =>
            {
                var expired = HistoricalKey(alice, DateTime.UtcNow.AddDays(-3), 86400, 3072, password);
                var info = OpenPgpKeys.Read(expired).Info;
                return info.Expires <= DateTime.UtcNow && !info.CanEncrypt && !info.CanSign &&
                    Throws<InvalidDataException>(() => OpenPgpMime.Protect(new TextPart("plain"), OpenPgpMode.Encrypt,
                        [new(expired, alice)], null, false));
            });
            Check("Alte RSA-Schlüssel mit 2048 Bit werden nicht in den unterstützten Bestand übernommen", () =>
                Throws<InvalidDataException>(() => OpenPgpKeys.Read(HistoricalKey(alice, DateTime.UtcNow.AddDays(-1), 86400L * 10, 2048, password))));

            var vault = new OpenPgpVault(root, new EphemeralProtector());
            vault.Add(own, password);
            vault.Add(recipient with { Private = null });
            Check("Passphrase und Schlüsselzuordnung bleiben getrennt, öffentlicher Import ist unbestätigt", () =>
                vault.List().All(entry => entry.Confirmed.Length == 0) &&
                !File.ReadAllBytes(Path.Combine(root, OpenPgpVault.FileName)).AsSpan().ContainsSequence(own.Private!) &&
                Throws<InvalidDataException>(() => vault.Plan(OpenPgpMode.Encrypt, alice, [bob], false)));
            Check("Unvollständiger Fingerabdruck und falsche Adresse sind gesperrt", () =>
                Throws<InvalidDataException>(() => vault.Confirm(recipient.Info.Fingerprint, bob, recipient.Info.Fingerprint[..16], false)) &&
                Throws<InvalidDataException>(() => vault.Confirm(recipient.Info.Fingerprint, alice, recipient.Info.Fingerprint, false)));
            vault.Confirm(recipient.Info.Fingerprint, bob, recipient.Info.Fingerprint, false);
            vault.Add(second with { Private = null });
            vault.Confirm(second.Info.Fingerprint, carol, second.Info.Fingerprint, false);
            var plan = vault.Plan(OpenPgpMode.EncryptAndSign, alice, [bob, carol], false);
            Check("An, CC und eine eigene verschlüsselte Kopie werden mit ausgewählten gültigen Schlüsseln gebunden",
                () => plan.Recipients.Length == 3 && plan.Signer?.Info.Fingerprint == own.Info.Fingerprint && plan.Revision == vault.Revision);
            Check("Verschlüsseltes BCC wird vor Vorbereitung abgelehnt", () =>
                Throws<InvalidDataException>(() => vault.Plan(OpenPgpMode.Encrypt, alice, [bob], true)));
            Check("Deaktivierter Schlüssel blockiert und ändert Prüfrevision", () =>
            {
                vault.SetDisabled(recipient.Info.Fingerprint, true);
                var result = plan.Revision != vault.Revision && Throws<InvalidDataException>(() => vault.Plan(OpenPgpMode.Encrypt, alice, [bob], false));
                vault.SetDisabled(recipient.Info.Fingerprint, false);
                return result;
            });
            Check("Unerwarteter Zweitschlüssel überschreibt die bestätigte Zuordnung nicht", () =>
            {
                var unexpected = OpenPgpKeys.Create("Bob Zweitschlüssel", bob, 180, password);
                vault.Add(unexpected with { Private = null });
                if (!vault.Plan(OpenPgpMode.Encrypt, alice, [bob], false).Fingerprints.Contains(recipient.Info.Fingerprint)) return false;
                vault.Confirm(unexpected.Info.Fingerprint, bob, unexpected.Info.Fingerprint, false);
                if (!Throws<InvalidDataException>(() => vault.Plan(OpenPgpMode.Encrypt, alice, [bob], false))) return false;
                vault.Confirm(recipient.Info.Fingerprint, bob, recipient.Info.Fingerprint, true);
                return vault.Plan(OpenPgpMode.Encrypt, alice, [bob], false).Fingerprints.Contains(recipient.Info.Fingerprint);
            });

            var signer = new OpenPgpSigner(own, alice, password);
            OpenPgpIdentity[] trust = [new(own.Public, [alice])];
            const string phrase = "Vertraulicher synthetischer Text.";
            using var plain = new TextPart("plain") { Text = phrase };
            using var html = new TextPart("html") { Text = "<p>Formatierter synthetischer Text <img src=\"cid:test-bild\"></p>" };
            var image = Part("png", [137, 80, 78, 71], "test-bild");
            var related = new MultipartRelated { Root = html };
            related.Add(image);
            using var bundle = new Multipart("mixed")
            {
                new MultipartAlternative { plain, related },
                Part("octet-stream", "synthetischer Anhang"u8.ToArray(), null)
            };
            using var encrypted = OpenPgpMime.Protect(bundle, OpenPgpMode.EncryptAndSign, plan.Recipients, signer, false);
            using var raw = new MemoryStream();
            encrypted.WriteTo(raw);
            var wire = raw.ToArray();
            Check("PGP/MIME-Transport enthält keinen Klartext, verschlüsselten Anhang oder sichtbare BCC-Adresse",
                () => !Encoding.UTF8.GetString(wire).Contains("synthetisch", StringComparison.OrdinalIgnoreCase) &&
                    !Encoding.UTF8.GetString(wire).Contains(bob) && OpenPgpMime.IsEncrypted(encrypted.ContentType));
            using var received = MimeEntity.Load(new MemoryStream(wire));
            Check("Absender und mehrere Empfänger entschlüsseln denselben vollständigen MIME-Inhalt", () =>
            {
                foreach (var key in new[] { own, recipient, second })
                {
                    var reading = OpenPgpMime.Read(received, trust, alice, key, password);
                    using var content = reading.Content;
                    if (reading is not { Encrypted: true, Signature: OpenPgpSignatureStatus.Confirmed } ||
                        content is not Multipart { Count: 2 } mixed || mixed[0] is not MultipartAlternative alternatives ||
                        alternatives[0] is not TextPart safe || !safe.Text.Contains(phrase) ||
                        alternatives[1] is not MultipartRelated { Count: 2 } images || images[1].ContentId != "test-bild" ||
                        mixed[1] is not MimePart { Content: { } attachment }) return false;
                    using var decoded = new MemoryStream();
                    attachment.DecodeTo(decoded);
                    if (!decoded.ToArray().AsSpan().SequenceEqual("synthetischer Anhang"u8)) return false;
                }
                return true;
            });
            Check("Entschlüsselung verlangt einen privaten Schlüssel und die passende Passphrase", () =>
                Throws<InvalidDataException>(() => OpenPgpMime.Read(received, [], alice)) &&
                Throws<InvalidDataException>(() => OpenPgpMime.Read(received, [], alice, own, "falsche-test-passphrase".ToCharArray())));
            Check("Empfang ohne Integritätspaket wird abgelehnt", () =>
            {
                using var unprotected = TestEncryptedPacket(own, 20, false, false);
                return Throws<InvalidDataException>(() => OpenPgpMime.Read(unprotected, [], alice, own, password));
            });
            Check("Aufgeblähte komprimierte Nutzlast wird vor MIME-Verarbeitung begrenzt", () =>
            {
                using var oversized = TestEncryptedPacket(own, OpenPgpMime.MaximumMimeBytes + 128 * 1024, true, true);
                return Throws<InvalidDataException>(() => OpenPgpMime.Read(oversized, [], alice, own, password));
            });
            Check("Gültige ZIP- und ZLIB-komprimierte signierte PGP/MIME-Nachrichten bleiben lesbar", () =>
            {
                using var signedPart = OpenPgpMime.Protect(new TextPart("plain") { Text = phrase }, OpenPgpMode.Sign, [], signer, true);
                using var mime = new MemoryStream();
                signedPart.WriteTo(mime);
                var bytes = mime.ToArray();
                foreach (var algorithm in new[] { CompressionAlgorithmTag.Zip, CompressionAlgorithmTag.ZLib })
                {
                    using var packed = TestEncryptedPacket(own, bytes.Length, true, true, bytes, algorithm);
                    var reading = OpenPgpMime.Read(packed, trust, alice, own, password);
                    using var content = reading.Content;
                    if (reading.Signature != OpenPgpSignatureStatus.Confirmed || content is not TextPart text || text.Text.Trim() != phrase)
                        return false;
                }
                return true;
            });
            Check("Kaputte OpenPGP-Version und manipulierte verschlüsselte Daten bleiben gesperrt", () =>
            {
                var parts = (Multipart)received;
                var cipher = (MimePart)parts[1];
                using var buffer = new MemoryStream();
                cipher.Content!.DecodeTo(buffer);
                buffer.Position = 0;
                using var binary = new MemoryStream();
                PgpUtilities.GetDecoderStream(buffer).CopyTo(binary);
                var corrupted = binary.ToArray();
                corrupted[^4] ^= 0x80;
                using var bad = new Multipart("encrypted") { parts[0], Part("octet-stream", OpenPgpKeys.Armor(corrupted), null) };
                bad.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
                return Throws<InvalidDataException>(() => OpenPgpMime.Read(bad, trust, alice, own, password));
            });
            using var signed = OpenPgpMime.Protect(new TextPart("plain") { Text = phrase }, OpenPgpMode.Sign, [], signer, true);
            Check("Signatur und lokale Bestätigung bleiben getrennt", () =>
                OpenPgpMime.Read(signed, [], alice).Signature == OpenPgpSignatureStatus.UnknownKey &&
                OpenPgpMime.Read(signed, trust, bob).Signature == OpenPgpSignatureStatus.Unconfirmed &&
                OpenPgpMime.Read(signed, trust, alice).Signature == OpenPgpSignatureStatus.Confirmed);
            Check("Veränderter signierter Text hat eine ungültige Signatur", () =>
            {
                ((TextPart)((Multipart)signed)[0]).Text += " manipuliert";
                return OpenPgpMime.Read(signed, trust, alice).Signature == OpenPgpSignatureStatus.Invalid;
            });
            Check("Gesonderte AES-GCM-Sicherung erhält den Schlüssel und stimmt mit SHA-256 überein", () =>
            {
                var path = Path.Combine(root, "schluessel.saarpgp");
                var hash = OpenPgpKeyBackup.Save(path, own, backupPassword);
                var file = File.ReadAllBytes(path);
                var decoded = OpenPgpKeyBackup.Read(path, backupPassword);
                return decoded.Info.Fingerprint == own.Info.Fingerprint && decoded.Private!.SequenceEqual(own.Private!) &&
                    hash == Convert.ToHexString(SHA256.HashData(file)) && !file.AsSpan().ContainsSequence(own.Private!) &&
                    Throws<IOException>(() => OpenPgpKeyBackup.Save(path, own, backupPassword));
            });
            Check("Manipulierte Schlüsselsicherung und falsches Sicherungskennwort werden abgewiesen", () =>
            {
                var path = Path.Combine(root, "schluessel.saarpgp");
                if (!Throws<InvalidDataException>(() => OpenPgpKeyBackup.Read(path, password))) return false;
                var damaged = File.ReadAllBytes(path);
                damaged[^1] ^= 1;
                var damagedPath = Path.Combine(root, "geaendert.saarpgp");
                File.WriteAllBytes(damagedPath, damaged);
                return Throws<InvalidDataException>(() => OpenPgpKeyBackup.Read(damagedPath, backupPassword));
            });
            Check("Gesonderte Sicherung bewahrt zuvor importierten Schlüsselwiderruf", () =>
            {
                var revoked = OpenPgpKeys.ApplyRevocation(own.Public, OpenPgpKeys.CreateRevocation(own, password));
                var path = Path.Combine(root, "widerrufen.saarpgp");
                OpenPgpKeyBackup.Save(path, new(revoked, own.Private, OpenPgpKeys.Describe(revoked)), backupPassword);
                return OpenPgpKeyBackup.Read(path, backupPassword).Info is { Revoked: true, CanEncrypt: false };
            });
            var interoperability = Environment.GetEnvironmentVariable("SAAROSS_TEST_GPG_DIRECTORY");
            if (!string.IsNullOrEmpty(interoperability))
            {
                Directory.CreateDirectory(interoperability);
                File.WriteAllBytes(Path.Combine(interoperability, "synthetisch-privat.asc"), OpenPgpKeys.Armor(own.Private!));
                File.WriteAllBytes(Path.Combine(interoperability, "synthetisch-oeffentlich.asc"), OpenPgpKeys.Armor(own.Public));
                var data = (MimePart)((Multipart)received)[1];
                using var output = File.Create(Path.Combine(interoperability, "synthetisch-verschluesselt.asc"));
                data.Content!.DecodeTo(output);
            }
        }
        finally
        {
            Array.Clear(password);
            Array.Clear(backupPassword);
            Directory.Delete(root, recursive: true);
        }
        return failed;

        void Check(string title, Func<bool> test)
        {
            try
            {
                var success = test();
                if (!success) failed++;
                Console.WriteLine($"{(success ? "BESTANDEN" : "FEHLER")}: OpenPGP · {title}");
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine($"FEHLER: OpenPGP · {title} ({error.GetType().Name}, {error.Message})");
            }
        }
    }

    private static MimePart Part(string subtype, byte[] bytes, string? contentId) => new MimePart(subtype == "png" ? "image" : "application", subtype)
    {
        Content = new MimeContent(new MemoryStream(bytes, writable: false)),
        ContentTransferEncoding = ContentEncoding.Base64,
        ContentId = contentId,
        FileName = contentId is null && subtype == "octet-stream" ? "synthetisch.txt" : null
    };

    private static byte[] HistoricalKey(string address, DateTime creation, long expires, int bits, char[] passphrase)
    {
        var random = new SecureRandom();
        var rsa = new RsaKeyPairGenerator();
        rsa.Init(new KeyGenerationParameters(random, bits));
        var key = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral, rsa.GenerateKeyPair(), creation);
        var metadata = new PgpSignatureSubpacketGenerator();
        metadata.SetKeyFlags(false, KeyFlags.SignData | KeyFlags.EncryptComms);
        metadata.SetKeyExpirationTime(false, expires);
        var generator = new PgpKeyRingGenerator(PgpSignature.PositiveCertification, key, address, SymmetricKeyAlgorithmTag.Aes256,
            HashAlgorithmTag.Sha256, passphrase, true, metadata.Generate(), null, random);
        return generator.GeneratePublicKeyRing().GetEncoded();
    }

    private static MimeEntity TestEncryptedPacket(OpenPgpKeyMaterial own, int size, bool integrity, bool compress,
        byte[]? content = null, CompressionAlgorithmTag algorithm = CompressionAlgorithmTag.Zip)
    {
        using var buffer = new MemoryStream();
        var generator = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, integrity, new SecureRandom());
        generator.AddMethod(new PgpPublicKeyRing(own.Public).GetPublicKeys().Single(key => !key.IsMasterKey));
        using (var encrypted = generator.Open(buffer, new byte[16384]))
        {
            if (compress)
            {
                var compressor = new PgpCompressedDataGenerator(algorithm);
                using var compressed = compressor.Open(encrypted);
                WriteLiteral(compressed);
            }
            else WriteLiteral(encrypted);
        }
        var mime = new Multipart("encrypted")
        {
            Part("pgp-encrypted", "Version: 1\r\n"u8.ToArray(), null),
            Part("octet-stream", OpenPgpKeys.Armor(buffer.ToArray()), null)
        };
        mime.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
        return mime;

        void WriteLiteral(Stream destination)
        {
            var literal = new PgpLiteralDataGenerator();
            using var stream = literal.Open(destination, PgpLiteralData.Binary, "", size, DateTime.UnixEpoch);
            if (content is not null) { stream.Write(content); return; }
            var chunk = new byte[16384];
            for (var written = 0; written < size; written += chunk.Length)
                stream.Write(chunk, 0, Math.Min(chunk.Length, size - written));
        }
    }

    private static bool ContainsSequence(this Span<byte> data, ReadOnlySpan<byte> needle) => ((ReadOnlySpan<byte>)data).IndexOf(needle) >= 0;
    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private sealed class EphemeralProtector : ILocalDataProtector
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        public byte[] Protect(byte[] plaintext)
        {
            var result = new byte[28 + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            using var aes = new AesGcm(_key, 16);
            aes.Encrypt(result.AsSpan(0, 12), plaintext, result.AsSpan(28), result.AsSpan(12, 16));
            return result;
        }
        public byte[] Unprotect(byte[] ciphertext)
        {
            var result = new byte[ciphertext.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(28), ciphertext.AsSpan(12, 16), result);
            return result;
        }
    }
}
