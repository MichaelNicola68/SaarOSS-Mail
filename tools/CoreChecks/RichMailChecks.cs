// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class RichMailChecks
{
    internal static int Run()
    {
        var failures = 0;
        var png = Convert.FromHexString("89504E470D0A1A0A0000000D494844520000000200000002080600000072B60D240000001D494441547801011200EDFF00185AA0FFFFF064FF0050AAD2FF2D415AFF594809F6DBF8D89C0000000049454E44AE426082");
        var asset = new EmbeddedMailImage(Guid.NewGuid(), png);
        var safe = SafeMailHtml.Import("""
            <p onclick="probe()">Hallo <b>Welt</b> <em>kursiv</em><u>Linie</u><s>Strich</s></p>
            <script>Markierung-skript</script><style>Markierung-stil</style>
            <iframe src="https://example.invalid/"></iframe>
            <svg><text>Markierung-svg</text></svg><form><p>Markierung-form</p></form>
            <p style="color:#1769aa;background-image:url(https://example.invalid/t);font-weight:bold;position:absolute">Farbe</p>
            <a href="java&#115;cript:probe">Unsicher</a>
            <img src="https://example.invalid/pixel.png" width=1 height=1>
            <img src="file:///C:/Test/pixel.png">
            <a href="https://ziel.example.invalid">https://sichtbar.example.invalid</a>
            """);
        Check("Parser behält harmlose Formatierung und entfernt aktive Inhalte", safe.Document.Html.Contains("<strong>Welt</strong>") &&
            safe.Document.Html.Contains("color:#1769AA") && !safe.Document.Html.Contains("Markierung-") &&
            !safe.Document.Html.Contains("onclick") && !safe.Document.Html.Contains("background-image") &&
            !safe.Document.Html.Contains("position:"));
        Check("Entfernte externe, lokale und gefährliche URL-Quellen werden nicht ausgegeben", safe.RemovedItems >= 7 &&
            !safe.Document.Html.Contains("pixel.png") && !safe.Document.Html.Contains("javascript:"));
        Check("Anzeigetext und tatsächliches Linkziel erscheinen in Prüfdaten und Nurtextalternative", safe.Links is
            [{ VisibleText: "https://sichtbar.example.invalid", Target: "https://ziel.example.invalid" }] &&
            safe.PlainText.Contains("https://sichtbar.example.invalid <https://ziel.example.invalid>") &&
            LocalLinkWatcher.Inspect(safe.Links).Any(link => link.Risk != LinkRisk.None));
        Check("Verschleierte Stile und versteckte Links werden abgewiesen", SafeMailHtml.Import("""
            <span style="font-size:0px;opacity:0;position:fixed;backgro\75 nd:url(https://example.invalid/)">Text</span>
            <a href="https://vertrauen@example.invalid/">Abweichung</a>
            """).Document.Html is var escaped && !escaped.Contains("style=") && !escaped.Contains("href="));
        Check("Tabellen und Nummerierung erscheinen im HTML und in der Alternative", SafeMailHtml.Import(
            "<ol><li>Erste</li><li>Zweite</li></ol><table><tr><td>A</td><td>B</td></tr></table>") is var table &&
            table.Document.Html.Contains("<table>") && table.PlainText.Contains("2. Zweite") && table.PlainText.Contains("A | B"));
        Check("Größen- und Verschachtelungsgrenzen greifen", Throws<InvalidDataException>(() => SafeMailHtml.Import(new string('x', 300000))) &&
            Throws<InvalidDataException>(() => SafeMailHtml.Import(string.Concat(Enumerable.Repeat("<div>", 55)))));
        Check("Unverfügbare CID-Ressourcen aus fremdem HTML bleiben gesperrt",
            SafeMailHtml.Import($"<img src=\"cid:{SafeMailHtml.ContentId(asset.Id)}\">").Document.Images.Length == 0);
        Check("Normalisierte PNG-Pixel, Dimensionen und Prüfsumme werden überprüft", MailImageRules.Validate(png) is { Width: 2, Height: 2 } &&
            Throws<InvalidDataException>(() => MailImageRules.Validate(png.Select((value, index) => index == 50 ? (byte)(value ^ 1) : value).ToArray())) &&
            Throws<InvalidDataException>(() => MailImageRules.Validate(new byte[SafeMailHtml.MaximumImageBytes + 1])));

        var html = SafeMailHtml.Validate(new($"<p>Text</p><p><img src=\"cid:{SafeMailHtml.ContentId(asset.Id)}\" alt=\"Prüfzeichen\" width=\"156\" height=\"42\"></p>", [asset]));
        var signature = new MailSignature(Guid.NewGuid(), "Prüfsignatur", null, html.PlainText, html.Document);
        var combined = SafeMailHtml.Combine(new(SafeMailHtml.PlainMarkup("Nachricht"), []), signature, "");
        Check("Bildmaße, Alternativtext und gewählte Signatur werden einmalig übernommen",
            combined.Document.Images.Length == 1 && combined.Document.Html.Contains("width=\"156\"") &&
            combined.PlainText.Split("[Bild: Prüfzeichen]").Length == 2);
        Check("Erneute Validierung verändert die kanonische HTML-Fassung nicht",
            SafeMailHtml.Validate(combined.Document).Document.Html == combined.Document.Html);
        var draft = new OutgoingDraft { Subject = "Synthetische Prüfung", Body = combined.PlainText, Document = combined.Document };
        var sender = MailboxAddress.Parse("sender@example.invalid");
        var receiver = MailboxAddress.Parse("an@example.invalid");
        var bcc = MailboxAddress.Parse("verdeckt@example.invalid");
        using var mime = OutgoingMime.Build(sender, [receiver], [], draft.Subject, combined.PlainText, combined.Document, [new("probe.txt", [65, 66])]);
        using var frozen = new ApprovedMail(mime, [receiver, bcc], [bcc], OutgoingMime.DraftDigest(draft));
        using var reopened = frozen.OpenMessage();
        using var wire = new MemoryStream();
        reopened.WriteTo(wire);
        var sent = Encoding.UTF8.GetString(wire.ToArray());
        Check("MIME enthält Nurtext, formatiertes HTML, CID-Ressource und getrennte Anhänge",
            reopened.Body is Multipart { ContentType.MediaSubtype: "mixed" } mixed && mixed[0] is MultipartAlternative alternative &&
            alternative[0] is TextPart { IsPlain: true } && alternative[1] is MultipartRelated related &&
            related.Root is TextPart { IsHtml: true } && reopened.BodyParts.OfType<MimePart>().Any(part => part.ContentId == SafeMailHtml.ContentId(asset.Id)) &&
            reopened.Attachments.OfType<MimePart>().Single().FileName == "probe.txt");
        Check("Freigabe bindet Nachricht und BCC an getrennte unveränderliche Daten",
            frozen.Size > 0 && frozen.Matches(draft) && !frozen.Matches(draft with { Subject = "Danach geändert" }) &&
            !frozen.Matches(draft with { Bcc = "anders@example.invalid" }) &&
            frozen.Recipients().Any(mailbox => mailbox.Address == bcc.Address) &&
            !sent.Contains(bcc.Address) && !sent.Contains("\nBcc:", StringComparison.OrdinalIgnoreCase));
        Check("MIME-Sperre erkennt eine abweichend vorgegebene Alternative",
            Throws<InvalidDataException>(() => OutgoingMime.Build(sender, [receiver], [], "Probe", "Andere Fassung", combined.Document, [])));

        var privateOne = signature with { Id = Guid.NewGuid(), Name = "Privat", AccountId = "konto-a" };
        var signatures = new MailSignatureCatalog([signature, privateOne], new()
        {
            ["konto-a"] = new(signature.Id, privateOne.Id, null)
        });
        Check("Neue Nachricht, Antwort und Weiterleitung wählen getrennte Vorgaben",
            signatures.Resolve("konto-a", CompositionKind.New, null)?.Id == signature.Id &&
            signatures.Resolve("konto-a", CompositionKind.Reply, null)?.Id == privateOne.Id &&
            signatures.Resolve("konto-a", CompositionKind.Forward, null) is null && !signatures.UseLegacy("konto-a", null));
        var edited = signature with { Text = "Manuell für diesen Entwurf", Document = null };
        Check("Manuelle gemeinsame Signatur bleibt beim Kontowechsel, private Signatur bleibt gebunden",
            signatures.Resolve("konto-b", CompositionKind.New, new(signature.Id, edited, true))?.Text == edited.Text &&
            signatures.Resolve("konto-b", CompositionKind.New, new(privateOne.Id, privateOne, true)) is null);
        Check("Bei Profilzusammenführung bleiben vorhandene Signatur und Vorgaben erhalten",
            signatures.Merge(new([privateOne with { Name = "Überschreiben" }], new() { ["konto-a"] = new(null, null, null) }), id => id)
                .Resolve("konto-a", CompositionKind.Reply, null)?.Name == "Privat");

        using var backupPassword = new MemoryStream("editor-verschluesselt-pruefen"u8.ToArray());
        var folder = Directory.CreateTempSubdirectory("saaross-editor-");
        try
        {
            var path = Path.Combine(folder.FullName, "probe.saarsig");
            MailSignatureFiles.Export(path, signature);
            var imported = MailSignatureFiles.Import(path, "Import", "konto-b").Signature;
            Check("Versionierter Signaturimport erhält Bilder und weist ein bewusstes neues Konto zu",
                imported.Id != signature.Id && imported.AccountId == "konto-b" && imported.Document!.Images.Single().Png.SequenceEqual(png));
            Check("Signaturexport überschreibt keine vorhandene Datei", Throws<IOException>(() => MailSignatureFiles.Export(path, signature)));
            var htmlFile = Path.Combine(folder.FullName, "probe.html");
            MailSignatureFiles.Export(htmlFile, signature);
            Check("HTML-Dateiexport enthält Ersatztext ohne externe Bildquelle", File.ReadAllText(htmlFile) is var exported &&
                exported.Contains("[Bild: Prüfzeichen]") && !exported.Contains("<img"));
            var file = Path.Combine(folder.FullName, "probe.saarbak");
            var profile = new ProfileBackup(DateTimeOffset.UtcNow, Drafts: new([draft], [], [], new())) { SignatureCatalog = signatures };
            var password = backupPassword.ToArray();
            try
            {
                ProfileBackupFile.SaveNew(file, profile, password);
                var restored = ProfileBackupFile.Read(file, password);
                Check("AES-GCM-Profilsicherung bewahrt Signaturen und formatierte Entwurfsressourcen",
                    restored.Drafts?.Entries.Single().Document?.Images.Single().Png.SequenceEqual(png) == true &&
                    restored.SignatureCatalog?.Defaults["konto-a"].Reply == privateOne.Id &&
                    !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("Prüfsignatur"));
            }
            finally { CryptographicOperations.ZeroMemory(password); }
        }
        finally { folder.Delete(recursive: true); }
        return failures;

        void Check(string title, bool result)
        {
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: Formatierter Editor · {title}");
            if (!result) failures++;
        }
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }
}
