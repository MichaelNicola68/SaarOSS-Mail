// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class OpenPgpWindowsChecks
{
    public static async Task<int> RunAsync()
    {
        var fixture = Environment.GetEnvironmentVariable("SAAROSS_TEST_PGP_PROFILE");
        var root = fixture ?? Path.Combine(Path.GetTempPath(), "SaarOSS-OpenPGP-Windows-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "SaarOSS Mail");
        var vault = new OpenPgpVault(profile, PlatformServices.Protection);
        var passphrase = "ausschliesslich-synthetische-openpgp-testpassphrase".ToCharArray();
        var sender = new AccountConfig { Id = "pgp-test", Email = "eigener-schluessel@example.invalid", DisplayName = "OpenPGP Test" };
        var recipient = "empfaenger@example.invalid";
        const string plaintext = "SYNTHETISCHER-INHALT-OPENPGP-KEIN-VERSAND";
        var failed = 0;
        try
        {
            var own = OpenPgpKeys.Create(sender.DisplayName, sender.Email, 365, passphrase);
            var foreign = OpenPgpKeys.Create("Synthetischer Empfänger", recipient, 365, passphrase);
            vault.Add(own, passphrase);
            vault.Add(foreign with { Private = null });
            vault.Confirm(foreign.Info.Fingerprint, recipient, foreign.Info.Fingerprint, true);
            var file = Path.Combine(profile, OpenPgpVault.FileName);
            var original = File.ReadAllBytes(file);
            Check("DPAPI-geschützte Schlüsseldatei enthält weder Fingerabdruck noch Kontoadresse im Klartext",
                !Encoding.UTF8.GetString(original).Contains(sender.Email) && !Encoding.UTF8.GetString(original).Contains(own.Info.Fingerprint) &&
                vault.List().Length == 2);
            var store = new OutgoingDraftStore(root);
            var draft = new OutgoingDraft { AccountId = sender.Id, To = recipient, Subject = "Synthetischer Betreff",
                Body = plaintext, OpenPgp = OpenPgpMode.EncryptAndSign };
            var review = Review(draft);
            using var approval = OutgoingDelivery.Prepare(review, passphrase);
            review = review with { Approved = approval };
            var transport = new Recorder();
            var ownReadable = false;
            var result = await OutgoingDelivery.SubmitAsync(draft, review, store, () => Task.FromResult<IOutgoingTransport>(transport), message =>
            {
                var reading = OpenPgpMime.Read(message.Body!, [new(own.Public, [sender.Email])], sender.Email, own, passphrase);
                using var content = reading.Content;
                ownReadable = reading.Encrypted && reading.Signature == OpenPgpSignatureStatus.Confirmed &&
                    content is TextPart text && text.Text.Contains(plaintext);
                return Task.CompletedTask;
            }, () => vault.Revision);
            Check("Simulierter SMTP-Versand und Gesendet-Kopie enthalten denselben entschlüsselbaren Geheimtext",
                transport.Messages == 1 && transport.ActualRecipient == recipient && !transport.Wire.Contains(plaintext) &&
                transport.Wire.Contains("multipart/encrypted") && !transport.Wire.Contains("\nBcc:", StringComparison.OrdinalIgnoreCase) &&
                ownReadable && result is { State: OutgoingState.Accepted, CopySaved: true });

            var fresh = draft with { Id = Guid.NewGuid() };
            var otherReview = Review(fresh);
            using var otherApproval = OutgoingDelivery.Prepare(otherReview, passphrase);
            var calls = 0;
            Task<IOutgoingTransport> Connect()
            {
                calls++;
                return Task.FromResult<IOutgoingTransport>(new Recorder());
            }
            Check("Angeforderter Schutz kann ohne vorbereitete Nachricht nicht auf Klartext zurückfallen",
                await Blocked(() => OutgoingDelivery.SubmitAsync(fresh, otherReview, store, Connect, _ => Task.CompletedTask, () => vault.Revision)) && calls == 0);
            Check("Nachträgliche Text- oder Modusänderung erfordert neue ausdrückliche Freigabe",
                await Blocked(() => OutgoingDelivery.SubmitAsync(fresh with { Body = "geänderter synthetischer Text" },
                    otherReview with { Approved = otherApproval }, store, Connect, _ => Task.CompletedTask, () => vault.Revision)) && calls == 0);
            vault.SetDisabled(foreign.Info.Fingerprint, true);
            Check("Geänderte Schlüsselzuordnung sperrt vor SMTP-Verbindung",
                await Blocked(() => OutgoingDelivery.SubmitAsync(fresh, otherReview with { Approved = otherApproval }, store, Connect,
                    _ => Task.CompletedTask, () => vault.Revision)) && calls == 0);
            vault.SetDisabled(foreign.Info.Fingerprint, false);
            var newReview = Review(fresh);
            using var newApproval = OutgoingDelivery.Prepare(newReview, passphrase);
            var opened = new Recorder();
            var changedDuringSmtp = await OutgoingDelivery.SubmitAsync(fresh, newReview with { Approved = newApproval }, store, () =>
            {
                vault.SetDisabled(foreign.Info.Fingerprint, true);
                return Task.FromResult<IOutgoingTransport>(opened);
            }, _ => throw new InvalidOperationException(), () => vault.Revision);
            Check("Schlüsseländerung während des Verbindungsaufbaus stoppt die Übergabe",
                changedDuringSmtp.State == OutgoingState.Editable && opened.Messages == 0);
            vault.SetDisabled(foreign.Info.Fingerprint, false);
            var backup = new ProfileBackupService(profile).Capture(BackupAreas.Drafts);
            Check("Normale Profilsicherung erhält OpenPGP-Entwurfsmodus und enthält keine Schlüsselablage",
                backup.Drafts?.Entries.All(entry => entry.OpenPgp == OpenPgpMode.EncryptAndSign) == true &&
                !System.Text.Json.JsonSerializer.Serialize(backup).Contains(own.Info.Fingerprint));
        }
        finally { Array.Clear(passphrase); }
        return failed;

        OutgoingReview Review(OutgoingDraft draft)
        {
            var review = OutgoingReviewer.Review(draft, sender, [], "");
            return review with { OpenPgp = draft.OpenPgp, KeyPlan = vault.Plan(draft.OpenPgp, sender.Email,
                review.Recipients.Select(address => address.Address), review.Bcc.Length > 0) };
        }

        void Check(string title, bool result)
        {
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: OpenPGP Windows · {title}");
        }
    }

    private static async Task<bool> Blocked(Func<Task> operation)
    {
        try { await operation(); return false; }
        catch (InvalidOperationException) { return true; }
        catch (InvalidDataException) { return true; }
    }

    private sealed class Recorder : IOutgoingTransport
    {
        public string Wire { get; private set; } = "";
        public string? ActualRecipient { get; private set; }
        public int Messages { get; private set; }
        public Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients)
        {
            using var buffer = new MemoryStream();
            message.WriteTo(buffer);
            Wire = Encoding.UTF8.GetString(buffer.ToArray());
            ActualRecipient = recipients.Single().Address;
            Messages++;
            return Task.CompletedTask;
        }
        public Task DisconnectAsync() => Task.CompletedTask;
        public void Dispose() { }
    }
}
