// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
internal static partial class Pruefung
{
    private const string Alice = "alpha6-alice@example.invalid", Bob = "alpha6-bob@example.invalid";
    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    internal static async Task<int> GnuPgAsync(string program, string directory)
    {
        var root = Path.GetFullPath(Path.Combine(directory, "G-" + Guid.NewGuid().ToString("N")[..10]));
        Directory.CreateDirectory(root);
        var keyringPath = Directory.CreateDirectory(Path.Combine(root, "ring")).FullName;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyringPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToCharArray();
        bool checkCrLf = false;
        var material = OpenPgpKeys.Create("SaarOSS Test Alice", Alice, 90, secret);
        using var token = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            OpenPgpKeys.CheckPassphrase(material.Private!, secret);
            var privateFile = Path.Combine(root, "synthetischer-schluessel.asc");
            var armored = OpenPgpKeys.Armor(material.Private!);
            try
            {
                await File.WriteAllBytesAsync(privateFile, armored, token.Token);
                await GpgAsync("--import", privateFile);
            }
            finally { CryptographicOperations.ZeroMemory(armored); File.Delete(privateFile); }
            var key = Path.Combine(root, "export.asc");
            await GpgAsync("--armor", "--output", key, "--export", material.Info.Fingerprint);
            var returned = OpenPgpKeys.Read(await File.ReadAllBytesAsync(key, token.Token));
            Require(returned.Info.Fingerprint == material.Info.Fingerprint && returned.Private is null && OpenPgpKeys.HasIdentity(returned.Public, Alice) && !OpenPgpKeys.HasIdentity(returned.Public, Bob), "GnuPG exportiert nicht denselben öffentlichen Schlüssel.");
            Console.WriteLine("BESTANDEN · Passphrasengeschützter SaarOSS-Schlüssel in GnuPG importiert, öffentlicher GnuPG-Export in SaarOSS am identischen Fingerabdruck erkannt.");

            const string phrase = "Ausschließlich synthetische GnuPG-Gegenprobe";
            using var plain = new Multipart("mixed")
            {
                new Multipart("alternative") { new TextPart("plain") { Text = phrase }, new TextPart("html") { Text = "<p>" + phrase + "</p>" } },
                new MimePart("application", "octet-stream") { Content = new MimeContent(new MemoryStream("Testanhang"u8.ToArray())), FileName = "Test.bin", ContentTransferEncoding = ContentEncoding.Base64 }
            };
            plain.Prepare(EncodingConstraint.SevenBit, 76);
            static bool Matches(MimeEntity entity) => entity is Multipart { Count: 2 } mixed &&
                mixed[0] is Multipart { Count: 2 } alt && alt[0] is TextPart text && text.Text.Contains(phrase) &&
                alt[1] is TextPart { IsHtml: true } html && html.Text.Contains("<p>" + phrase + "</p>") &&
                mixed[1] is MimePart { FileName: "Test.bin", Content: not null } attachment && AttachmentMatches(attachment);
            static bool AttachmentMatches(MimePart part)
            {
                using var buffer = new MemoryStream();
                part.Content!.DecodeTo(buffer);
                return buffer.ToArray().AsSpan().SequenceEqual("Testanhang"u8);
            }
            var content = Path.Combine(root, "synthetischer-inhalt.mime");
            using (var output = File.Create(content)) plain.WriteTo(Canonical(), output);
            using var ours = OpenPgpMime.Protect(plain, OpenPgpMode.Encrypt, [new(material.Public, Alice)], null, false);
            var encrypted = Path.Combine(root, "saaross.asc");
            using (var output = File.Create(encrypted)) ((MimePart)((Multipart)ours)[1]).Content!.DecodeTo(output);
            var gpgDecoded = Path.Combine(root, "gpg-klartext.mime");
            // Vor der ersten erfolgreichen Entsperrung vergleichen, damit kein Agent-Cache das Ergebnis verfälscht.
            checkCrLf = true;
            try
            {
                await GpgAsync("--output", gpgDecoded, "--decrypt", encrypted);
                Console.WriteLine("DIAGNOSE · CRLF akzeptiert. Der frühere Fehler ist hier nicht reproduzierbar.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("Bad passphrase", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("DIAGNOSE · CRLF führte bei der Entschlüsselung zu Bad passphrase.");
            }
            finally { checkCrLf = false; }
            await GpgAsync("--output", gpgDecoded, "--decrypt", encrypted);
            Console.WriteLine("BESTANDEN · LF, identischer Schlüssel und identische verschlüsselte Nachricht.");
            using (var file = File.OpenRead(gpgDecoded))
            using (var clear = MimeEntity.Load(file))
                Require(Matches(clear), "GnuPG konnte SaarOSS-PGP nicht entschlüsseln.");
            var theirs = Path.Combine(root, "gnupg.asc");
            await GpgAsync("--trust-model", "always", "--cipher-algo", "AES256", "--compress-algo", "none", "--armor", "--recipient", material.Info.Fingerprint,
                "--output", theirs, "--encrypt", content);
            using var wrapped = new Multipart("encrypted") { Part("pgp-encrypted", "Version: 1\r\n"u8.ToArray()),
                Part("octet-stream", await File.ReadAllBytesAsync(theirs, token.Token)) };
            wrapped.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
            var decoded = OpenPgpMime.Read(wrapped, [], Alice, material, secret, token.Token);
            using (decoded.Content) Require(Matches(decoded.Content), "SaarOSS konnte GnuPG-PGP nicht entschlüsseln.");
            Console.WriteLine("BESTANDEN · GnuPG und SaarOSS entschlüsseln gegenseitig ihre OpenPGP-Nachrichten.");

            using var signingContent = MimeEntity.Load(content);
            using var signed = OpenPgpMime.Protect(signingContent, OpenPgpMode.Sign, [], new(material, Alice, secret), false);
            var signature = Path.Combine(root, "saaross.sig");
            using (var output = File.Create(signature)) ((MimePart)((Multipart)signed)[1]).Content!.DecodeTo(output);
            using (var output = File.Create(content)) signingContent.WriteTo(Canonical(), output);
            await GpgAsync("--verify", signature, content);
            var theirSignature = Path.Combine(root, "gnupg.sig");
            await GpgAsync("--digest-algo", "SHA256", "--local-user", material.Info.Fingerprint, "--output", theirSignature, "--detach-sign", content);
            using var signedByGpg = new Multipart("signed") { new TextPart("plain") { Text = phrase },
                Part("pgp-signature", await File.ReadAllBytesAsync(theirSignature, token.Token)) };
            using (var file = File.OpenRead(content)) signedByGpg[0] = MimeEntity.Load(file);
            signedByGpg.ContentType.Parameters["protocol"] = "application/pgp-signature";
            signedByGpg.ContentType.Parameters["micalg"] = "pgp-sha256";
            var checkedSignature = OpenPgpMime.Read(signedByGpg, [new(material.Public, [Alice])], Alice, token: token.Token);
            Require(checkedSignature.Signature == OpenPgpSignatureStatus.Confirmed, "SaarOSS erkannte die GnuPG-Signatur nicht.");
            Console.WriteLine("BESTANDEN · Binäre PGP/MIME-Signaturen gegenseitig kryptografisch verifiziert.");
            Console.WriteLine("GPG_OK");
            return 0;
        }
        finally
        {
            Array.Clear(secret);
            CryptographicOperations.ZeroMemory(material.Private!);
            // Nur den eigens für diesen Lauf angelegten Schlüsselring beenden.
            var conf = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(program))!, OperatingSystem.IsWindows() ? "gpgconf.exe" : "gpgconf");
            if (File.Exists(conf))
            {
                var stop = new ProcessStartInfo(conf) { UseShellExecute = false, CreateNoWindow = true };
                stop.ArgumentList.Add("--homedir");
                stop.ArgumentList.Add(NativePath(keyringPath));
                stop.ArgumentList.Add("--kill");
                stop.ArgumentList.Add("gpg-agent");
                using var cleanup = Process.Start(stop);
                if (cleanup is null || !cleanup.WaitForExit(10000) || cleanup.ExitCode != 0)
                    throw new IOException("Testagent konnte nicht beendet werden.");
            }
        }

        string NativePath(string value)
        {
            bool msys = OperatingSystem.IsWindows() && File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(program))!, "msys-2.0.dll"));
            return msys && Path.IsPathFullyQualified(value) && value[1] == ':'
                ? "/" + char.ToLowerInvariant(value[0]) + value[2..].Replace('\\', '/') : value;
        }

        async Task GpgAsync(params string[] args)
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["GNUPGHOME"] = NativePath(keyringPath);
            start.Environment["LC_ALL"] = "C";
            start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
            foreach (var arg in new[] { "--no-options", "--homedir", keyringPath, "--batch", "--yes", "--no-auto-key-retrieve",
                "--pinentry-mode", "loopback", "--passphrase-fd", "0" }.Concat(args)) start.ArgumentList.Add(NativePath(arg));
            using var process = Process.Start(start) ?? throw new InvalidOperationException("GnuPG konnte nicht gestartet werden.");
            // Vergleich beider Zeilenenden, um ein zusätzliches CR in der Passphrase zu prüfen.
            await process.StandardInput.WriteAsync(secret.AsMemory(), token.Token);
            await process.StandardInput.WriteAsync(checkCrLf ? "\r\n" : "\n");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(token.Token);
            var stderr = process.StandardError.ReadToEndAsync(token.Token);
            try { await process.WaitForExitAsync(token.Token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(true); throw; }
            _ = await stdout;
            var report = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException("GnuPG-Prüfschritt fehlgeschlagen (" + process.ExitCode + "): " +
                args.First(item => item.StartsWith("--", StringComparison.Ordinal)) + " · " + report);
        }
    }

    private static FormatOptions Canonical()
    {
        var result = FormatOptions.Default.Clone();
        result.NewLineFormat = NewLineFormat.Dos;
        result.EnsureNewLine = true;
        return result;
    }

    private static MimePart Part(string subtype, byte[] bytes) => new("application", subtype) { Content = new MimeContent(new MemoryStream(bytes, false)) };
}
