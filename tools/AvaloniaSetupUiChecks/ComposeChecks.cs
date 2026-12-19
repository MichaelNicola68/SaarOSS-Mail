// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Pipelines;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SaarOSS.Mail.Desktop;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class ComposeChecks
{
    private static readonly AccountConfig Sender = new()
    {
        Email = "absender@example.invalid", DisplayName = "Synthetisches Testkonto"
    };

    internal static async Task<int> RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var root = Directory.CreateTempSubdirectory("saaross-editor-");
        try
        {
            var store = new OutgoingDraftStore(root.FullName, new WindowsDraftProtection());
            var clean = SafeMailHtml.Import("<p><strong>Prüftext</strong></p><table><tr><td>Hier</td></tr></table>" +
                "<script>blockierter-inhalt</script><img src=\"https://bilder.example.invalid/extern\">");
            Check("HTML enthält Format und Tabelle, externe Bilder und Skripte wurden entfernt",
                clean.RemovedItems > 0 && clean.Document.Html.Contains("<strong>") && clean.Document.Html.Contains("<table>") &&
                !clean.Document.Html.Contains("script") && !clean.Document.Html.Contains("bilder.example.invalid"));
            var png = SmallPng();
            var logo = new EmbeddedMailImage(Guid.NewGuid(), png);
            var formatted = new RichMailDocument($"<p><em>Signatur</em></p><img src=\"cid:{SafeMailHtml.ContentId(logo.Id)}\" alt=\"Logo\" width=\"1\" height=\"1\">", [logo]);
            var business = new MailSignature(Guid.NewGuid(), "Firma", Sender.Id, "", formatted);
            var common = new MailSignature(Guid.NewGuid(), "Gemeinsam", null, "Nurtext-Signatur");
            store.SaveManagedSignature(business, false);
            store.SaveManagedSignature(common, false);
            store.SaveSignatureDefaults(Sender.Id, new(business.Id, common.Id, common.Id));
            var reopened = new OutgoingDraftStore(root.FullName, new WindowsDraftProtection());
            Check("Geschützte Signaturen, Bild und alle drei Standardzuordnungen bleiben nach Wiederöffnen erhalten",
                reopened.SignatureCatalog().Resolve(Sender.Id, CompositionKind.New, null)?.Document?.Images.Single().Png.SequenceEqual(png) == true &&
                reopened.SignatureCatalog().Resolve(Sender.Id, CompositionKind.Reply, null)?.Id == common.Id &&
                reopened.SignatureCatalog().Resolve(Sender.Id, CompositionKind.Forward, null)?.Id == common.Id);
            Check("Kontobezogene Signatur ist für andere Konten gesperrt",
                reopened.SignatureCatalog().Resolve("fremd", CompositionKind.New, new(business.Id, Manual: true)) is null);
            var exported = Path.Combine(root.FullName, "Signatur.saarsig");
            MailSignatureFiles.Export(exported, business);
            Check("SaarOSS-Export und -Import erhalten das eingebettete Firmenlogo",
                MailSignatureFiles.Import(exported, "Import", Sender.Id).Signature.Document?.Images.Single().Png.SequenceEqual(png) == true);

            var saved = store.Save(Draft() with { Body = clean.PlainText, Document = clean.Document, AutomaticallySaved = true });
            Check("Automatische Entwurfssicherung stellt Inhalt und Status wieder her",
                reopened.List().Single(item => item.Id == saved.Id) is { AutomaticallySaved: true, Document: not null } restored &&
                restored.Revision == saved.Revision && restored.Cc == saved.Cc && restored.Bcc == saved.Bcc);
            var ciphertext = File.ReadAllBytes(Path.Combine(root.FullName, "compose.dat"));
            Check("Sicherung enthält Namen, Absender und Text nicht im Klartext",
                !Encoding.UTF8.GetString(ciphertext).Contains("absender@example.invalid") &&
                !Encoding.UTF8.GetString(ciphertext).Contains("kopie@example.invalid") &&
                !Encoding.UTF8.GetString(ciphertext).Contains("verdeckt@example.invalid") &&
                !Encoding.UTF8.GetString(ciphertext).Contains("Prüftext") &&
                !Encoding.UTF8.GetString(ciphertext).Contains("Nurtext-Signatur"));
            Check("Veraltete Entwurfsrevision kann einen aktuellen Entwurf nicht überschreiben",
                Rejects(() => reopened.Save(saved with { Revision = Guid.NewGuid() })));

            var source = new MailSummary { AccountId = Sender.Id, SenderAddress = "original@example.invalid",
                LiveTo = ["absender@example.invalid", "original@example.invalid", "sichtbar@example.invalid"],
                LiveCc = ["kopie@example.invalid", "sichtbar@example.invalid"], AttachmentNames = ["Original.pdf"],
                Subject = "Betreff" };
            const string original = "Vorheriger Nurtext\n\nLetzte Zeile";
            var safeSource = new SafeMessageContent(original, true, true, [new("PDF", "http://example.invalid/bericht")]);
            var headers = new MessageSafetyReport(source.SenderAddress, "", false, "");
            var reply = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Reply, false, source, safeSource, headers, [Sender]);
            Check("Antwort übernimmt den ursprünglichen Absender und keine CC- oder BCC-Adressen",
                reply.To == "original@example.invalid" && reply.Cc.Length == 0 && reply.Bcc.Length == 0);
            var response = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Reply, true, source, safeSource, headers, [Sender]);
            Check("Allen antworten übernimmt sichtbare Adressen einmalig und schließt eigene Adressen aus",
                response.To == "original@example.invalid; sichtbar@example.invalid" && response.Cc == "kopie@example.invalid" &&
                response.Bcc.Length == 0 && response.Subject == "Re: Betreff" && response.Body.Length == 0 &&
                response.Quote?.OriginalText == original && response.Quote.OriginalAttachmentCount == 1 && response.Attachments.Length == 0);
            var redirect = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Reply, false, source, safeSource,
                headers with { ReplyToHeader = "Antwort <antwort@example.invalid>" }, [Sender]);
            Check("Abweichende Antwortadresse wird gesetzt und im Versand-Wächter verständlich markiert",
                redirect.To == "antwort@example.invalid" && Review(redirect).Findings.Any(item =>
                    item.Title == "Antwortadresse prüfen" && item.Advice.Contains(source.SenderAddress)));
            var ambiguousReply = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Reply, true, source, safeSource,
                headers with { ReplyToHeader = "antwort@example.invalid, weiter@example.invalid" }, [Sender]);
            Check("Mehrdeutige Antwortadresse übernimmt keine Empfänger und blockiert die Freigabe ohne An-Adresse",
                ambiguousReply.To.Length == 0 && ambiguousReply.Cc.Length == 0 &&
                !Review(ambiguousReply with { Cc = "kopie@example.invalid" }).CanSend &&
                Review(ambiguousReply with { To = "geprueft@example.invalid" }).CanSend);
            var forward = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Forward, false, source, safeSource, headers, [Sender]);
            Check("Weiterleitung beginnt ohne Empfänger, ohne Dateianhänge und mit separatem Original",
                forward.To.Length == 0 && forward.Cc.Length == 0 && forward.Bcc.Length == 0 &&
                forward.Subject == "Fwd: Betreff" && forward.Quote?.OriginalText == original && forward.Attachments.Length == 0);
            Check("Gültiges Empfangskonto hat Vorrang und bei fehlendem Konto greift die bewusste Auswahl mit Warnung",
                ArchiveWindow.ComposeResponse(Draft() with { AccountId = "anderes-konto" }, CompositionKind.Reply, false,
                    source, safeSource, headers, [Sender]).AccountId == Sender.Id &&
                ArchiveWindow.ComposeResponse(Draft() with { AccountId = "anderes-konto" }, CompositionKind.Reply, false,
                    source, safeSource, headers, []).AccountId == "anderes-konto");
            var protectedReply = reopened.Save(redirect with { Body = "Neue Antwort", Document = null });
            Check("Geschützter Entwurf erhält Zitat und Zieladressen beim Wiederöffnen",
                reopened.List().Single(item => item.Id == protectedReply.Id).Quote is { } reopenedQuote &&
                reopenedQuote.OriginalText == original && reopenedQuote.Links.Single().Target == "http://example.invalid/bericht" &&
                !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root.FullName, "compose.dat"))).Contains(original));
            const string signature = "Prüfsignatur";
            var quotedRich = SafeMailHtml.Import("<p>Neue <strong>Antwort</strong></p>");
            var quotedReview = OutgoingReviewer.Review(redirect with { Body = quotedRich.PlainText, Document = quotedRich.Document },
                Sender, [], signature);
            using (var mime = OutgoingMime.Build(new MailboxAddress("Prüfung", Sender.Email), quotedReview.To, quotedReview.Cc,
                quotedReview.Subject, quotedReview.Body, quotedReview.Formatted, []))
            {
                var plain = mime.TextBody?.ReplaceLineEndings("\n") ?? "";
                Check("Nurtext-MIME enthält das vollständige Zitat einschließlich seiner Leerzeile", plain.Contains(original));
                Check("Versandprüfung akzeptiert die vorbereitete Antwort mit Signatur vor dem Zitat",
                    quotedReview.CanSend && plain.Contains(signature) &&
                    plain.IndexOf(signature, StringComparison.Ordinal) < plain.IndexOf("Ursprüngliche Nachricht", StringComparison.Ordinal));
                Check("HTML enthält das inaktive Zitat und der Link-Wächter prüft das ursprüngliche Linkziel",
                    mime.HtmlBody?.Contains("<blockquote>") == true && !mime.HtmlBody.Contains("href=") &&
                    quotedReview.LinkChecks.Any(link => link.OriginalAddress == "http://example.invalid/bericht"));
            }
            Check("Bereits vorhandene erkennbare Nurtextsignatur wird nicht doppelt angehängt",
                OutgoingReviewer.Review(reply with { Body = "Antwort\n\n-- \n" + signature }, Sender, [], signature)
                    .Body.Split(signature, StringSplitOptions.None).Length == 2);
            var veryLong = ArchiveWindow.ComposeResponse(Draft(), CompositionKind.Reply, false, source,
                safeSource with { Text = string.Concat(Enumerable.Repeat("😀", 60000)) }, headers, [Sender]);
            Check("Langes Zitat endet an einer Unicode-Grenze und wird ausdrücklich als unvollständig markiert",
                veryLong.Quote is { Limited: true } longQuote && longQuote.OriginalText.EndsWith("😀", StringComparison.Ordinal) &&
                Review(veryLong).Body.Contains(ComposeQuote.LimitNotice));

            var selected = Path.Combine(root.FullName, "anlage.txt");
            await File.WriteAllTextAsync(selected, "Synthetischer Anhang", limit.Token);
            var file = OutgoingReviewer.SelectFile(selected);
            var changed = Draft() with { Attachments = [file] };
            await File.WriteAllTextAsync(selected, "Nachträglich getauscht", limit.Token);
            var changedReview = Review(changed);
            Check("Der Versand-Wächter blockiert veränderte Dateien und doppelte Empfänger und warnt bei gefährlichen Endungen",
                !changedReview.CanSend && !Review(Draft() with { Cc = Draft().To }).CanSend && DangerousRejected(root.FullName));
            await File.WriteAllTextAsync(selected, "Synthetischer Anhang", limit.Token);

            var draft = saved with { Attachments = [file] };
            var review = Review(draft, business);
            Check("Bestätigte Nachricht erzeugt MIME mit Nurtext, HTML, eingebettetem Bild und Dateianhang",
                review.CanSend && MimeIsCorrect(review));

            OfflineNetwork.SetOffline(false);
            var outcome = await SmtpAsync(draft, review, store, limit.Token);
            Check("Synthetischer SMTP-Server mit TLS erhält alle Umschlagempfänger ohne BCC im MIME-Kopf",
                outcome.Accepted && outcome.Envelope.Count == 3 && outcome.Envelope.Any(item => item.Contains("verdeckt@example.invalid")) &&
                outcome.RawMime is { } raw && !raw.Contains("verdeckt@example.invalid") && !raw.Contains("Bcc:", StringComparison.OrdinalIgnoreCase));
            Check("Bestätigte SMTP-Annahme bleibt bei einem Fehler der Gesendet-Kopie erhalten",
                outcome.Result is { State: OutgoingState.Accepted, CopySaved: false } && outcome.SentBcc);
            var secondCalls = 0;
            try
            {
                await OutgoingDelivery.SubmitAsync(draft, review, reopened,
                    () => { secondCalls++; throw new InvalidOperationException(); }, _ => Task.CompletedTask);
            }
            catch (InvalidOperationException) { }
            Check("Eine zweite Übergabe desselben Entwurfs erreicht den Transport nicht", secondCalls == 0);

            var ambiguous = Draft();
            var failed = await OutgoingDelivery.SubmitAsync(ambiguous, Review(ambiguous), store,
                () => Task.FromResult<IOutgoingTransport>(new BrokenSubmission()), _ => throw new InvalidOperationException());
            Check("Abbruch während der Übergabe sperrt den Entwurf dauerhaft mit unklarem Status",
                failed.State == OutgoingState.Uncertain && reopened.List().Single(item => item.Id == ambiguous.Id).State == OutgoingState.Uncertain);
            var notSubmitted = Draft();
            var before = await OutgoingDelivery.SubmitAsync(notSubmitted, Review(notSubmitted), store,
                () => throw new IOException("Synthetischer Fehler vor SMTP"), _ => throw new InvalidOperationException());
            Check("Ein Verbindungsfehler vor SMTP lässt den Entwurf zur Überarbeitung offen",
                before.State == OutgoingState.Editable && reopened.List().Single(item => item.Id == notSubmitted.Id).State == OutgoingState.Editable);
            var modified = Draft();
            try
            {
                await OutgoingDelivery.SubmitAsync(modified with { Subject = "Geändert" }, Review(modified), store,
                    () => { secondCalls++; throw new IOException(); }, _ => Task.CompletedTask);
                throw new Exception("Veränderter Entwurf wurde akzeptiert.");
            }
            catch (InvalidOperationException) { }
            Check("Geänderte Prüfdaten können nach der Zustimmung nicht versendet werden", secondCalls == 0);
            return 0;
        }
        finally { OfflineNetwork.SetOffline(true); }
    }

    private static OutgoingDraft Draft() => new()
    {
        AccountId = Sender.Id, ExpectedAccountId = Sender.Id,
        To = "sichtbar@example.invalid", Cc = "kopie@example.invalid", Bcc = "verdeckt@example.invalid",
        Subject = "Synthetische Prüfung", Body = "Nachrichteninhalt für den lokalen Test."
    };

    private static OutgoingReview Review(OutgoingDraft draft, MailSignature? signature = null) =>
        OutgoingReviewer.Review(draft, Sender, ["sichtbar@example.invalid", "kopie@example.invalid", "verdeckt@example.invalid"], "", signature);

    private static bool Rejects(Action run)
    {
        try { run(); return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static bool DangerousRejected(string directory)
    {
        var path = Path.Combine(directory, "ausfuehrbar.txt.cmd");
        File.WriteAllText(path, "Ausschließlich synthetischer Text");
        var review = Review(Draft() with { Attachments = [OutgoingReviewer.SelectFile(path)] });
        return review.Findings.Any(item => item.Title.Contains("gefährliche Endung", StringComparison.OrdinalIgnoreCase));
    }

    private static bool MimeIsCorrect(OutgoingReview review)
    {
        using var message = OutgoingDelivery.BuildMessage(review);
        return message.Body is Multipart { ContentType.MediaSubtype: "mixed", Count: 2 } mixed &&
            mixed[0] is MultipartAlternative { Count: 2 } alternatives && alternatives[0] is TextPart { IsPlain: true } &&
            alternatives[1] is MultipartRelated { Count: 2 } && message.Bcc.Count == 0;
    }

    private static byte[] SmallPng()
    {
        // Ein RGB-Pixel mit transparentem Alphakanal und ohne Metadaten.
        return Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=");
    }

    private static async Task<(OutgoingResult Result, bool Accepted, List<string> Envelope, string? RawMime, bool SentBcc)> SmtpAsync(
        OutgoingDraft draft, OutgoingReview review, OutgoingDraftStore store, CancellationToken token)
    {
        const string host = "smtp.example.invalid";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var exchange = issued.Export(X509ContentType.Pfx);
        using var certificate = X509CertificateLoader.LoadPkcs12(exchange, null, OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        CryptographicOperations.ZeroMemory(exchange);
        var toServer = new Pipe();
        var toClient = new Pipe();
        using var clientStream = new Duplex(toClient.Reader.AsStream(), toServer.Writer.AsStream());
        using var serverStream = new Duplex(toServer.Reader.AsStream(), toClient.Writer.AsStream());
        var envelope = new List<string>();
        string? rawMime = null;
        var accepted = false;
        var sentBcc = false;
        var peer = PeerAsync();
        var result = await OutgoingDelivery.SubmitAsync(draft, review, store, async () =>
        {
            var smtp = new SmtpClient();
            try
            {
                // Dieses Testzertifikat gilt ausschließlich für beide Endpunkte dieses In-Memory-Prüfstands.
                smtp.ServerCertificateValidationCallback = (_, presented, _, errors) =>
                    presented?.GetCertHashString(HashAlgorithmName.SHA256) == certificate.GetCertHashString(HashAlgorithmName.SHA256) &&
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None;
                await smtp.ConnectAsync(clientStream, host, 465, SecureSocketOptions.SslOnConnect, token);
                await smtp.AuthenticateAsync("synthetisch", "isoliert", token);
                return new ComposeDelivery.SmtpSubmission(smtp, token);
            }
            catch { smtp.Dispose(); throw; }
        }, message =>
        {
            sentBcc = message.Bcc.Mailboxes.Any(item => item.Address == "verdeckt@example.invalid");
            throw new IOException("Synthetischer Fehler der Gesendet-Kopie");
        });
        await peer;
        return (result, accepted, envelope, rawMime, sentBcc);

        async Task PeerAsync()
        {
            using var tls = new SslStream(serverStream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, token);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(tls, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n" };
            await Answer("220 lokaler-pruefserver ESMTP");
            while (await reader.ReadLineAsync(token) is { } command)
            {
                if (command.StartsWith("EHLO ", StringComparison.Ordinal))
                    await Answer("250-lokaler-pruefserver\r\n250 AUTH PLAIN");
                else if (command == "AUTH PLAIN")
                {
                    await Answer("334 ");
                    await reader.ReadLineAsync(token);
                    await Answer("235 2.7.0 Synthetisch angemeldet");
                }
                else if (command.StartsWith("AUTH PLAIN ", StringComparison.Ordinal)) await Answer("235 2.7.0 Synthetisch angemeldet");
                else if (command.StartsWith("MAIL FROM:", StringComparison.Ordinal)) await Answer("250 2.1.0 Absender");
                else if (command.StartsWith("RCPT TO:", StringComparison.Ordinal))
                {
                    envelope.Add(command);
                    await Answer("250 2.1.5 Empfänger");
                }
                else if (command == "DATA")
                {
                    await Answer("354 Nachricht senden");
                    var message = new StringBuilder();
                    while (await reader.ReadLineAsync(token) is { } line && line != ".") message.AppendLine(line);
                    rawMime = message.ToString();
                    accepted = true;
                    await Answer("250 2.0.0 Synthetisch angenommen");
                }
                else if (command == "QUIT") { await Answer("221 2.0.0 Ende"); return; }
                else throw new InvalidDataException("Unerwarteter SMTP-Prüfbefehl.");
            }

            async Task Answer(string text)
            {
                await writer.WriteLineAsync(text.AsMemory(), token);
                await writer.FlushAsync(token);
            }
        }
    }

    private sealed class BrokenSubmission : IOutgoingTransport
    {
        public Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients) =>
            throw new IOException("Synthetischer Verbindungsabbruch während der Übergabe");
        public Task DisconnectAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private static void Check(string title, bool result)
    {
        Require(result, title);
        Console.WriteLine("BESTANDEN · " + title);
    }

    private sealed class Duplex(Stream input, Stream output) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => output.Write(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => input.ReadAsync(buffer, token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => output.WriteAsync(buffer, token);
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken token) => output.FlushAsync(token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { input.Dispose(); output.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
