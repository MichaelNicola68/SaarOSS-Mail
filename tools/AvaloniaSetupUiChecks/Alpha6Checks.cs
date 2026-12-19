// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class Alpha6Checks
{
    private const string Alice = "alpha6-alice@example.invalid", Bob = "alpha6-bob@example.invalid";
    private const string Passphrase = "Nur-synthetische-Alpha6-Passphrase";

    internal static async Task<int> RunAsync(string directory)
    {
        var root = Path.Combine(directory, "Synthetische-Portierungspruefung-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var secret = Passphrase.ToCharArray();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var alice = OpenPgpKeys.Create("SaarOSS Test Alice", Alice, 90, secret);
        var bob = OpenPgpKeys.Create("SaarOSS Test Bob", Bob, 90, secret);
        var protector = new WindowsDraftProtection();
        try
        {
            var vault = new OpenPgpVault(root, protector);
            vault.Add(alice, secret);
            vault.Add(bob with { Private = null });
            vault.Confirm(bob.Info.Fingerprint, Bob, bob.Info.Fingerprint, true);
            var sender = new AccountConfig { DisplayName = "Alpha6 Prüfkonto", Email = Alice };
            const string privateText = "Synthetischer HTML-Inhalt für OpenPGP.";
            var safe = SafeMailHtml.Import("<p><strong>" + privateText + "</strong></p><table><tr><td>Wert</td></tr></table>");
            var name = Path.Combine(root, "alpha6-testdatei.txt");
            await File.WriteAllTextAsync(name, "Ausschließlich synthetischer Anhang.", limit.Token);
            var draft = new OutgoingDraft { AccountId = sender.Id, To = Bob, Subject = "SaarOSS-Test", Document = safe.Document,
                Body = safe.PlainText, OpenPgp = OpenPgpMode.EncryptAndSign, Attachments = [OutgoingReviewer.SelectFile(name)] };
            var plan = vault.Plan(draft.OpenPgp, Alice, [Bob], false);
            var review = OutgoingReviewer.Review(draft, sender, [Bob], "") with { OpenPgp = draft.OpenPgp, KeyPlan = plan };
            using var approval = OutgoingDelivery.Prepare(review, secret);
            var transport = new SyntheticSubmission();
            byte[]? sent = null;
            var accepted = await OutgoingDelivery.SubmitAsync(draft, review with { Approved = approval }, new OutgoingDraftStore(root, protector),
                () => Task.FromResult<IOutgoingTransport>(transport), message =>
                {
                    sent = Bytes(message);
                    return Task.CompletedTask;
                }, () => vault.Revision);
            Require(accepted is { State: OutgoingState.Accepted, CopySaved: true } && transport.Submitted is { } submitted && sent is not null &&
                submitted.SequenceEqual(sent) && !System.Text.Encoding.UTF8.GetString(sent).Contains(privateText, StringComparison.Ordinal),
                "SMTP-Übergabe und Gesendet-Kopie sind nicht dieselbe verschlüsselte Nachricht.");
            var trusted = new[] { new OpenPgpIdentity(alice.Public, [Alice]) };
            var received = ProtectedMessageReader.Read(sent!, trusted, bob, secret, limit.Token);
            Require(received.WasLoaded && received.Text.Contains(privateText) && received.OpenPgp is { Decrypted: true, Signature: OpenPgpSignatureStatus.Confirmed },
                "Avalonia erkennt oder prüft die vorbereitete PGP/MIME-Nachricht nicht.");
            var decoded = await ProtectedMessageReader.ReadAttachmentAsync(sent!, received.OpenPgpAttachments!.Single(), trusted, bob, secret, limit.Token);
            var originalAttachment = await File.ReadAllBytesAsync(name, limit.Token);
            Require(decoded.SequenceEqual(originalAttachment), "Anhang ist nach Freigabe nicht bytegleich.");
            var own = ProtectedMessageReader.Read(sent!, [], alice, secret, limit.Token);
            Require(own.OpenPgp is { Decrypted: true, Signature: OpenPgpSignatureStatus.UnknownKey }, "Eigene Kopie oder unbekannte Signatur falsch bewertet.");
            Console.WriteLine("BESTANDEN · HTML/Tabellen und Anhang im PGP/MIME-Rundlauf. SMTP-Nutzlast und Gesendet-Kopie bytegleich verschlüsselt, Signaturprüfung und unbekannte Identität getrennt.");

            var called = false;
            var refused = false;
            try
            {
                await OutgoingDelivery.SubmitAsync(draft, review, new OutgoingDraftStore(root, protector),
                    () => { called = true; return Task.FromResult<IOutgoingTransport>(transport); }, _ => Task.CompletedTask, () => vault.Revision);
            }
            catch (InvalidOperationException) { refused = true; }
            Require(refused && !called, "Verschlüsselter Ersatzversand wurde nicht gesperrt.");
            try { vault.Plan(OpenPgpMode.Encrypt, Alice, [Bob], true); throw new InvalidOperationException("Verschlüsseltes BCC wurde akzeptiert."); }
            catch (InvalidDataException) { }
            Console.WriteLine("BESTANDEN · Fehlende geschützte Freigabe erreicht SMTP nicht. Verschlüsseltes BCC bleibt blockiert.");

            var local = new OfflineMailStore(Path.Combine(root, "Offline"), protector);
            var folder = new OfflineFolder("synthetisch", "INBOX", MailboxRole.Inbox);
            local.SetFolder(folder);
            local.BeginSync(folder.AccountId, folder.Path, 7, 2);
            MailSummary Row(uint uid) => new() { AccountId = folder.AccountId, FolderPath = folder.Path, UidValidity = 7, Uid = uid,
                Subject = "Synthetisch " + uid, SenderAddress = Alice, Date = DateTimeOffset.UtcNow, OverviewConfirmed = true };
            local.SaveBatch(folder.AccountId, folder.Path, 7, [(Row(1), new OfflineMailBody(null, null, sent!)),
                (Row(2), new OfflineMailBody(new("Suchphrase der lokalen Prüfkopie", true), null))], new(), limit.Token);
            local.EndSync(folder.AccountId, folder.Path, 7, OfflineSyncState.Complete);
            Require(local.Search(new("Suchphrase")).Messages.Single().Summary.Uid == 2 &&
                local.Search(new(privateText)).Messages.Length == 0 &&
                local.Body(Row(1).Identity)?.CipherMime?.SequenceEqual(sent!) == true, "Offline-Suche oder Schutz des Original-MIME fehlerhaft.");
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(5);
            var retention = local.ReviewRetention(folder.AccountId, folder.Path, cutoff, limit.Token);
            Require(retention.Messages == 2, "Die Aufbewahrungsvorschau hat eine falsche Anzahl.");
            local.ClearRetention(retention, limit.Token);
            Require(local.Statistics().Messages == 0, "Die bestätigten lokalen Kopien wurden nicht entfernt.");
            Console.WriteLine("BESTANDEN · Verschlüsseltes Original bleibt erhalten und ist nicht im Volltextindex. Lokale Aufbewahrungsvorschau und bestätigte Löschung geprüft.");

            var ruleStore = new MailRuleStore(Path.Combine(root, "Regeln"), protector);
            var rules = new RuleDefinitions(1, [new(Guid.NewGuid(), 1, "Lokaler Testhinweis", new([]), true,
                [new(RuleField.Subject, RuleComparison.Contains, "Synthetisch")], [new(RuleActionKind.Notice)], true, true)]);
            var ruleDoc = ruleStore.Edit(Guid.Empty, rules);
            var before = File.ReadAllBytes(Path.Combine(root, "Regeln", MailRuleStore.FileName));
            var planned = MailRuleEngine.Plan(ruleDoc, [new(Row(2), MailboxRole.Inbox)], new Dictionary<string, MailboxFolder[]>(),
                DateTimeOffset.UtcNow, false, automatic: true);
            var exported = Path.Combine(root, "Regeln.saarrules");
            MailRuleFormat.Export(exported, rules);
            var merged = MailRuleFormat.Merge(RuleDefinitions.Empty, MailRuleFormat.ReadTransfer(exported).Rules);
            Require(planned.Steps.Length == 1 && planned.Steps[0].Key.Action == RuleActionKind.Notice &&
                before.SequenceEqual(File.ReadAllBytes(Path.Combine(root, "Regeln", MailRuleStore.FileName))) &&
                merged.Rules.Single() is { Enabled: false, Automatic: false }, "Regelsimulation hat geschrieben oder aktiv importiert.");
            Console.WriteLine("BESTANDEN · Geschützte Regeln, schreibfreie Simulation und deaktivierter Import geprüft.");
            return 0;
        }
        finally
        {
            Array.Clear(secret);
            CryptographicOperations.ZeroMemory(alice.Private!);
            CryptographicOperations.ZeroMemory(bob.Private!);
        }
    }

    internal static async Task<int> GnuPgAsync(string program, string directory)
    {
        // Kurzer, privater Testpfad wie bei der separaten Windows-Abnahme.
        var root = Path.GetFullPath(Path.Combine(directory, "G-" + Guid.NewGuid().ToString("N")[..10]));
        Directory.CreateDirectory(root);
        var keyringPath = Directory.CreateDirectory(Path.Combine(root, "ring")).FullName;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyringPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var conf = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(program))!, OperatingSystem.IsWindows() ? "gpgconf.exe" : "gpgconf");
        if (!File.Exists(conf)) throw new FileNotFoundException("gpgconf muss neben GnuPG liegen.");
        Console.WriteLine($"GnuPG | Separater Schlüsselring | Pfadlänge {NativePath(keyringPath).Length}");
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
            return 0;
        }
        finally
        {
            Array.Clear(secret);
            CryptographicOperations.ZeroMemory(material.Private!);
            // Nur den eigens für diesen Lauf angelegten Schlüsselring beenden.
            var stop = new ProcessStartInfo(conf) { UseShellExecute = false, CreateNoWindow = true };
            stop.Environment["GNUPGHOME"] = NativePath(keyringPath);
            stop.ArgumentList.Add("--homedir");
            stop.ArgumentList.Add(NativePath(keyringPath));
            stop.ArgumentList.Add("--kill");
            stop.ArgumentList.Add("gpg-agent");
            using var cleanup = Process.Start(stop);
            if (cleanup is null || !cleanup.WaitForExit(10000) || cleanup.ExitCode != 0)
                throw new IOException("Der temporäre GnuPG-Agent konnte nicht beendet werden.");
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
            Console.WriteLine("GnuPG | " + args[0]);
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
    private static byte[] Bytes(MimeMessage message)
    {
        using var buffer = new MemoryStream();
        message.WriteTo(Canonical(), buffer);
        return buffer.ToArray();
    }

    private sealed class SyntheticSubmission : IOutgoingTransport
    {
        internal byte[]? Submitted;
        public Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients)
        { Submitted = Bytes(message); return Task.CompletedTask; }
        public Task DisconnectAsync() => Task.CompletedTask;
        public void Dispose() { }
    }
}
