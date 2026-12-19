using System.Text;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class OutgoingChecks
{
    public static async Task<int> RunAsync()
    {
        var failed = 0;
        void Check(string name, bool passed)
        {
            Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: Versand · {name}");
            if (!passed) failed++;
        }

        var owner = new AccountConfig { Id = "isolated-test", DisplayName = "Testabsender", Email = "sender@example.invalid" };
        var initial = new OutgoingDraft { AccountId = owner.Id, ExpectedAccountId = owner.Id,
            To = "first@example.invalid; second@example.invalid", Cc = "copy@example.invalid", Bcc = "blind@other.invalid",
            Subject = "Test ohne Mailserver", Body = "Synthetischer Nurtext" };
        OutgoingReview Review(OutgoingDraft draft, string[]? known = null, string signature = "") =>
            OutgoingReviewer.Review(draft, owner, known ?? [], signature);
        bool Has(OutgoingReview review, string title) => review.Findings.Any(finding => finding.Title.Contains(title, StringComparison.OrdinalIgnoreCase));

        var multi = Review(initial);
        Check("zwei Empfänger unter An sowie CC und BCC bleiben getrennt", multi.CanSend && multi.To.Length == 2 && multi.Cc.Length == 1 && multi.Bcc.Length == 1);
        Check("offener Empfängerkreis weist auf BCC hin", Has(multi, "CC sichtbar") && multi.Findings.Any(finding => finding.Advice.Contains("BCC")));
        Check("fehlende und ungültige Adressen sperren die Freigabe", !Review(initial with { To = "fehlerhaft", Cc = "", Bcc = "" }).CanSend);
        Check("Empfänger über mehrere Felder hinweg als Duplikat erkannt", !Review(initial with { Bcc = "FIRST@example.invalid" }).CanSend);
        Check("BCC ohne offene Empfänger ist möglich", Review(initial with { To = "", Cc = "" }).CanSend);
        Check("sich ähnelnde Empfängerdomains werden gemeldet", Has(Review(initial with { To = "name@beispie1.invalid" }, ["name@beispiel.invalid"]), "ungewöhnliche Empfängeradresse"));
        Check("unsichtbare Unicode-Steuerzeichen werden getrennt benannt", Has(Review(initial with { To = "n\u202Eame@example.invalid" }), "unsichtbare Steuerzeichen"));
        Check("gemischte Schriftsysteme der Empfängerdomain geben einen Hinweis", Has(Review(initial with { To = "name@exаmple.invalid" }), "ungewöhnliche Empfängeradresse"));
        Check("Wechsel gegenüber dem Ausgangskonto zeigt Hinweis", Has(Review(initial with { ExpectedAccountId = "anderes-konto" }), "Ausgangskonto"));
        Check("fehlender Betreff und leerer Text werden getrennt gemeldet", Review(initial with { Subject = "", Body = "" }) is var blank && Has(blank, "Betreff fehlt") && Has(blank, "Nachrichtentext ist leer"));
        Check("vergessene Anhänge in deutschen und englischen Formulierungen", Has(Review(initial with { Body = "Die Datei findest du im Anhang." }), "fehlt ein Anhang") &&
            Has(Review(initial with { Body = "Please find attached the report." }), "fehlt ein Anhang"));
        Check("zitierte Anhangserwähnung löst keinen neuen Hinweis aus", !Has(Review(initial with { Body = "Danke!\n> Anbei der Bericht." }), "fehlt ein Anhang"));
        Check("möglicherweise vertrauliche Angaben werden ohne Wiedergabe des Werts gemeldet",
            Review(initial with { Body = "Password: test-only-marker" }).Findings is var warnings &&
            warnings.Any(finding => finding.Title.Contains("vertrauliche")) &&
            warnings.All(finding => !(finding.Title + finding.Advice).Contains("test-only-marker")));
        Check("kontobezogene Signatur ist Teil der geprüften Nurtextfassung", Review(initial, signature: "Signaturkonto A").Body.EndsWith("-- \nSignaturkonto A", StringComparison.Ordinal));

        var root = Path.Combine(Path.GetTempPath(), "SaarOSS-VersandTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "bericht.pdf.exe");
        await File.WriteAllTextAsync(file, "Nur ungefährlicher synthetischer Inhalt");
        var selected = OutgoingReviewer.SelectFile(file);
        var outgoingWithFile = Review(initial with { Attachments = [selected] });
        Check("gefährliche Dateiendung und tatsächlich vorbereiteter Inhalt", outgoingWithFile.CanSend &&
            outgoingWithFile.Files.Single().Name == "bericht.pdf.exe" && Has(outgoingWithFile, "gefährliche Endung"));
        await File.WriteAllTextAsync(file, "Geänderter Testinhalt");
        Check("nach der Auswahl veränderter Anhang sperrt Versand", !Review(initial with { Attachments = [selected] }).CanSend);
        using (var stream = File.Create(file)) stream.SetLength(6 * 1024 * 1024);
        Check("große Anhänge innerhalb der Grenze werden gemeldet", Has(Review(initial with { Attachments = [OutgoingReviewer.SelectFile(file)] }), "große Anhänge"));
        using (var stream = File.Create(file)) stream.SetLength(OutgoingReviewer.MaxFileBytes + 1L);
        Check("zu große Dateien werden nicht übernommen", Throws<IOException>(() => OutgoingReviewer.SelectFile(file)));
        Check("relative Anhangspfade sind gesperrt", Throws<IOException>(() => OutgoingReviewer.SelectFile("relative.invalid")));
        File.Delete(file);

        var store = new OutgoingDraftStore(root);
        var saved = store.Save(initial);
        store.SaveSignature(owner.Id, "Signaturkonto A");
        store.SaveSignature("konto-b", "Signaturkonto B");
        var reopened = new OutgoingDraftStore(root);
        var recovered = reopened.List().Single();
        Check("gespeicherter Entwurf ist nach erneutem Öffnen editierbar", recovered.Revision == saved.Revision && recovered.Bcc == initial.Bcc && recovered.Body == initial.Body &&
            reopened.Save(recovered with { Subject = "Bearbeitet" }).Subject == "Bearbeitet");
        Check("Signaturen sind je Konto getrennt", reopened.Signature(owner.Id) == "Signaturkonto A" && reopened.Signature("konto-b") == "Signaturkonto B");
        var protectedPath = Path.Combine(root, "SaarOSS Mail", "compose.dat");
        Check("Windows-geschützte Datei enthält weder Klartext noch Mailadressen", !Encoding.UTF8.GetString(File.ReadAllBytes(protectedPath)).Contains(initial.Bcc));
        Check("veraltete Entwurfsrevision kann Versand nicht starten", Throws<InvalidOperationException>(() => store.Begin(saved, "veraltet")));

        var preflight = New(initial);
        var before = await OutgoingDelivery.SubmitAsync(preflight, Review(preflight), store,
            () => Task.FromException<IOutgoingTransport>(new IOException("Verbindung unterbrochen")), _ => throw new InvalidOperationException());
        Check("Abbruch vor Übergabe lässt Entwurf erneut bearbeiten", before.State == OutgoingState.Editable &&
            reopened.List().Single(draft => draft.Id == preflight.Id).State == OutgoingState.Editable);
        Check("vor der SMTP-Übergabe entstehen keine bekannten Empfänger", store.KnownRecipients(owner.Id).Length == 0);

        var ambiguous = New(initial);
        var failTransport = new SimulatedTransport { SubmitFails = true };
        var sentInvocations = 0;
        var during = await OutgoingDelivery.SubmitAsync(ambiguous, Review(ambiguous), store,
            () => Task.FromResult<IOutgoingTransport>(failTransport), _ => { sentInvocations++; return Task.CompletedTask; });
        Check("Abbruch während Übergabe bleibt unklar und dauerhaft gesperrt", during.State == OutgoingState.Uncertain &&
            new OutgoingDraftStore(root).List().Single(draft => draft.Id == ambiguous.Id).State == OutgoingState.Uncertain && failTransport.Calls == 1 && sentInvocations == 0);
        Check("unklarer Vorgang kann nicht erneut mit alter Revision begonnen werden", Throws<InvalidOperationException>(() => reopened.Begin(ambiguous, "erneut")));

        var accepted = New(initial);
        var transport = new SimulatedTransport { DisconnectFails = true };
        var copyContainsBcc = false;
        var after = await OutgoingDelivery.SubmitAsync(accepted, Review(accepted), store,
            () => Task.FromResult<IOutgoingTransport>(transport),
            async message =>
            {
                copyContainsBcc = message.Bcc.Mailboxes.Single().Address == "blind@other.invalid";
                await Task.Yield();
                throw new IOException("synthetischer Fehler im Gesendet-Ordner");
            });
        Check("BCC ist im SMTP-Umschlag und fehlt im serialisierten SMTP-Kopf",
            transport.Envelope.Length == 4 && transport.Envelope.Contains("blind@other.invalid") && !transport.Wire.Contains("blind@other.invalid") &&
            !transport.Wire.Contains("\nBcc:", StringComparison.OrdinalIgnoreCase));
        Check("Abbruch nach bestätigter Übergabe und Gesendet-Fehler führen nicht zum Wiederholen",
            after.State == OutgoingState.Accepted && after.CopySaved == false && transport.Calls == 1 && copyContainsBcc &&
            reopened.List().Single(draft => draft.Id == accepted.Id).SentCopySaved == false);
        Check("Empfängerhistorie enthält erst bestätigte SMTP-Übergaben", store.KnownRecipients(owner.Id).Length == 4 &&
            !Has(Review(initial, store.KnownRecipients(owner.Id)), "Versandverlauf"));

        var concurrently = New(initial);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTransport = new SimulatedTransport { Wait = proceed.Task };
        var firstCall = OutgoingDelivery.SubmitAsync(concurrently, Review(concurrently), store, () => Task.FromResult<IOutgoingTransport>(firstTransport), _ => Task.CompletedTask);
        var duplicateConnects = 0;
        bool blocked;
        try
        {
            await OutgoingDelivery.SubmitAsync(concurrently, Review(concurrently), reopened,
                () => { duplicateConnects++; return Task.FromResult<IOutgoingTransport>(new SimulatedTransport()); }, _ => Task.CompletedTask);
            blocked = false;
        }
        catch (InvalidOperationException) { blocked = true; }
        Check("zweiter Versandaufruf und Wiederanlauf während Übergabe sind gesperrt",
            blocked && duplicateConnects == 0 && reopened.List().Single(draft => draft.Id == concurrently.Id).State == OutgoingState.Submitting);
        proceed.SetResult();
        Check("genau eine Übergabe und erfolgreiche Gesendet-Kopie", (await firstCall).CopySaved == true && firstTransport.Calls == 1);

        var encryptedCopy = await File.ReadAllBytesAsync(protectedPath);
        await File.WriteAllBytesAsync(protectedPath, [1, 2, 3]);
        Check("beschädigte Ablage wird nicht überschrieben und lässt sich aus Sicherung wiederherstellen",
            Throws<System.Security.Cryptography.CryptographicException>(() => reopened.Save(New(initial))) && File.ReadAllBytes(protectedPath).SequenceEqual(new byte[] { 1, 2, 3 }));
        await File.WriteAllBytesAsync(protectedPath, encryptedCopy);
        Check("wiederhergestellte geschützte Ablage behält Annahmestatus", reopened.List().Single(draft => draft.Id == concurrently.Id).SentCopySaved == true);
        var sentEntry = reopened.List().Single(draft => draft.Id == accepted.Id);
        reopened.RemoveLocalEntry(sentEntry);
        Check("bewusst entfernter lokaler Verlauf kann nicht unter derselben Kennung erneut senden",
            reopened.List().All(draft => draft.Id != accepted.Id) &&
            Throws<InvalidOperationException>(() => reopened.Begin(accepted, "entfernt")));
        Check("unklarer Versand kann nicht aus der lokalen Prüfung entfernt werden",
            Throws<InvalidOperationException>(() => reopened.RemoveLocalEntry(during.Draft)));
        File.Delete(protectedPath);
        File.Delete(Path.Combine(root, "SaarOSS Mail", "compose.lock"));
        Directory.Delete(Path.Combine(root, "SaarOSS Mail"));
        Directory.Delete(root);
        return failed;
    }

    private static OutgoingDraft New(OutgoingDraft template) => template with { Id = Guid.NewGuid(), Revision = Guid.Empty };

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private sealed class SimulatedTransport : IOutgoingTransport
    {
        public bool SubmitFails { get; init; }
        public bool DisconnectFails { get; init; }
        public Task Wait { get; init; } = Task.CompletedTask;
        public int Calls { get; private set; }
        public string[] Envelope { get; private set; } = [];
        public string Wire { get; private set; } = "";
        public async Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients)
        {
            Calls++;
            Envelope = recipients.Select(mailbox => mailbox.Address).ToArray();
            using var wire = new MemoryStream();
            message.WriteTo(wire);
            Wire = Encoding.UTF8.GetString(wire.ToArray());
            await Wait;
            if (SubmitFails) throw new IOException("Testabbruch");
        }
        public Task DisconnectAsync() => DisconnectFails ? Task.FromException(new IOException("QUIT fehlgeschlagen")) : Task.CompletedTask;
        public void Dispose() { }
    }
}
