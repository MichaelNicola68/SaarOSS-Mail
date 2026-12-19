// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only
// This program is distributed under the GNU GPL version 3. See the repository LICENSE file.

using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.IO;
using System.Collections.Concurrent;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

/// <summary>
/// Conservative IMAP/SMTP layer. Reads are READ-ONLY, TLS validation stays enabled,
/// HTML is never rendered, and MOVE is refused unless the server advertises atomic MOVE + UIDPLUS.
/// </summary>
public sealed partial class MailService : IMailboxReader, IMailboxActionTransport, IMailboxTrashTransport
{
    private readonly ICredentialStore _credentials;
    public MailService(ICredentialStore? credentials = null) => _credentials = credentials ?? PlatformServices.Credentials;
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(15);
    // Serializes every server-side mutation in this client instance.
    private readonly SemaphoreSlim _writeActionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SmtpCheck> _smtpChecks = new();
    private readonly ConcurrentDictionary<string, (OutgoingState State, bool? CopySaved)> _lastSubmissions = new();

    private async Task<ImapClient> ConnectImapAsync(AccountConfig account, CancellationToken cancellationToken,
        AccountLogin? attempt = null, ConnectionProgress? progress = null, bool remember = true, System.Net.Sockets.Socket? socket = null,
        bool authenticate = true)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused && progress is null) throw new InvalidOperationException("Dieses Konto ist pausiert.");
        progress ??= new ConnectionProgress();
        var client = new ImapClient { Timeout = (int)NetworkTimeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            await ConnectEncryptedAsync(client, account, smtp: false, progress, remember, socket, cancellationToken, authenticate);
            if (authenticate)
            {
                await AuthenticateAccountAsync(client, account, smtp: false, attempt, progress, cancellationToken);
                if (remember) RememberConnection(account, "IMAP", progress.Result(account, "IMAP-Anmeldung bestätigt."));
            }
            return client;
        }
        catch (Exception error)
        {
            if (remember && !cancellationToken.IsCancellationRequested)
                RememberConnection(account, "IMAP", progress.Result(account, progress.Failure(error)));
            client.Dispose();
            throw;
        }
    }

    public async Task TestConnectionAsync(AccountConfig account, CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetFolderNamesAsync(AccountConfig account, CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        if (client.PersonalNamespaces.Count == 0) return new[] { "INBOX" };
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], cancellationToken: cancellationToken);
        return folders.Select(f => f.FullName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f).ToList();
    }

    public async Task<IReadOnlyDictionary<string, int?>> GetUnreadCountsAsync(AccountConfig account, IEnumerable<string> folderPaths, CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        return await ImapReadSupport.GetUnreadCountsAsync(client, folderPaths, cancellationToken);
    }

    public async Task<int?> GetUnreadCountAsync(AccountConfig account, string folderPath, CancellationToken cancellationToken = default)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var folder = client.GetFolder(folderPath);
        await folder.StatusAsync(StatusItems.Unread, cancellationToken);
        return folder.Unread >= 0 ? folder.Unread : null;
    }

    public async Task<MailSummaryPage> LoadSummariesAsync(AccountConfig account, string folderPath, int skipNewest = 0, int limit = 20,
        CancellationToken cancellationToken = default, uint retainedValidity = 0, IReadOnlyList<uint>? retainedUids = null)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var folder = await client.GetFolderAsync(folderPath, cancellationToken);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        var validity = folder.UidValidity;
        if (validity == 0) throw new MailboxRequestException("Der Server hat die Nachrichtenkennungen des Ordners nicht bestätigt.");
        var actualRole = Describe(client, folder).Role;
        var support = skipNewest == 0 ? await InspectActionSupportAsync(client, folder, cancellationToken) : null;
        EnsureMessageValidity(folder, validity);
        if (folder.Count == 0) return new MailSummaryPage([], false, validity, ActionSupport: support, ActualRole: actualRole);

        var end = folder.Count - Math.Clamp(skipNewest, 0, folder.Count) - 1;
        if (end < 0) return new MailSummaryPage([], false, validity, folder.Count, support, actualRole);
        var start = Math.Max(0, end - Math.Clamp(limit, 1, 20) + 1);
        const MessageSummaryItems fields = OverviewFields;
        var summaries = (await folder.FetchAsync(start, end, fields, cancellationToken))
            .Where(item => item.UniqueId.IsValid).DistinctBy(item => item.UniqueId.Id).ToDictionary(item => item.UniqueId.Id);
        if (retainedValidity == validity && retainedUids is not null && skipNewest == 0)
        {
            foreach (var group in retainedUids.Take(MailboxSnapshot.Limit).Distinct().Where(uid => uid != 0 && !summaries.ContainsKey(uid)).Chunk(256))
            {
                EnsureMessageValidity(folder, validity);
                var ids = group.Select(uid => new UniqueId(validity, uid)).ToArray();
                var received = await folder.FetchAsync(ids, fields, cancellationToken);
                var requested = group.ToHashSet();
                foreach (var item in received.Where(item => requested.Contains(item.UniqueId.Id)))
                    summaries.TryAdd(item.UniqueId.Id, item);
            }
        }
        EnsureMessageValidity(folder, validity);

        var messages = summaries.Values.OrderByDescending(s => s.InternalDate ?? s.Envelope?.Date ?? DateTimeOffset.MinValue)
            .Select(summary => ToMailSummary(account, folder.FullName, validity, summary)).ToArray();
        // Nach einer Auffrischung können bestätigte ältere UIDs hinter einer noch ungeladenen Lücke liegen.
        // Der Seitenversatz folgt dem abgerufenen Abschnitt. UIDs bleiben die Identität für Auswahl und Serveraktionen.
        var next = skipNewest == 0
            ? MailSummaryPage.CountConsecutiveNewest(folder.Count - 1, summaries.Values.Select(item => item.Index))
            : skipNewest + end - start + 1;
        return new MailSummaryPage(messages, folder.Count > next, validity, next, support, actualRole);
    }

    public async Task<AttachmentDownloadResult> SaveAttachmentAsync(
        AccountConfig account, string folderPath, uint uidValue, MailAttachmentInfo requested,
        string destinationPath, IProgress<AttachmentDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default, uint uidValidity = 0)
    {
        if (requested is null) throw new ArgumentNullException(nameof(requested));
        if (string.IsNullOrWhiteSpace(requested.PartSpecifier) || requested.PartSpecifier.Length > 80 || requested.PartSpecifier.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or ' ')))
            throw new InvalidDataException("Die Anhangkennung ist ungültig. Bitte die Nachrichtenliste neu laden.");
        if (requested.EncodedSize > AttachmentSafetyAnalyzer.MaximumAttachmentBytes)
            throw new InvalidDataException("Der Anhang überschreitet die festgelegte Grenze von 20 MiB und wurde nicht heruntergeladen.");

        var fullDestination = Path.GetFullPath(destinationPath);
        var destinationName = Path.GetFileName(fullDestination);
        if (string.IsNullOrWhiteSpace(destinationName) || destinationName != AttachmentSafetyAnalyzer.SanitizeFileName(destinationName))
            throw new InvalidDataException("Der gewählte Dateiname ist ungültig oder enthält unzulässige Pfadbestandteile.");
        var bytes = await AttachmentSaveTransaction.WriteAsync(fullDestination, async (file, saveToken) =>
        {
            using (var client = await ConnectImapAsync(account, saveToken))
            {
                var folder = client.GetFolder(folderPath);
                await folder.OpenAsync(FolderAccess.ReadOnly, saveToken);
                EnsureMessageValidity(folder, uidValidity);
                var uid = new UniqueId(uidValue);
                var summaries = await folder.FetchAsync([uid], MessageSummaryItems.BodyStructure, saveToken);
                var part = summaries.FirstOrDefault()?.BodyParts?.OfType<BodyPartBasic>()
                    .FirstOrDefault(candidate => string.Equals(candidate.PartSpecifier, requested.PartSpecifier, StringComparison.Ordinal));
                if (part is null || !(part.IsAttachment || !string.IsNullOrWhiteSpace(part.FileName)))
                    throw new InvalidDataException("Der Anhang ist auf dem Server nicht mehr eindeutig vorhanden. Bitte die Nachrichtenliste neu laden.");
                if (part.Octets > AttachmentSafetyAnalyzer.MaximumAttachmentBytes)
                    throw new InvalidDataException("Der Server meldet eine Anhanggröße über 20 MiB. Der Download wurde blockiert.");

                using var boundedProgress = new BoundedTransferProgress(progress, AttachmentSafetyAnalyzer.MaximumAttachmentBytes, saveToken);
                MimeEntity entity;
                try { entity = await folder.GetBodyPartAsync(uid, part, boundedProgress.Token, boundedProgress); }
                catch (OperationCanceledException) when (boundedProgress.SizeLimitExceeded)
                { throw new InvalidDataException("Der übertragene Anhang hat die Grenze von 20 MiB überschritten und wurde verworfen."); }
                if (entity is not MimePart { Content: not null } && entity is not MessagePart)
                    throw new InvalidDataException("Dieser MIME-Anhangstyp wird derzeit nicht unterstützt und wurde nicht gespeichert.");

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, boundedProgress.Token);
                var capped = new AttachmentLimitedWriteStream(file, AttachmentSafetyAnalyzer.MaximumAttachmentBytes, progress, part.Octets);
                try
                {
                    if (entity is MimePart { Content: { } content })
                        await content.DecodeToAsync(capped, linked.Token);
                    else if (entity is MessagePart messagePart && messagePart.Message is not null)
                        await messagePart.Message.WriteToAsync(capped, linked.Token);
                }
                finally { await capped.FlushAsync(CancellationToken.None); }
                if (capped.LimitExceeded) throw new InvalidDataException("Der entpackte Anhang hat die Grenze von 20 MiB überschritten und wurde verworfen.");
                await file.FlushAsync(saveToken);
            }
            file.Position = 0;
            using var memory = new MemoryStream();
            await file.CopyToAsync(memory, 64 * 1024, saveToken);
            return memory.ToArray();
        }, cancellationToken);

        if (bytes.LongLength > AttachmentSafetyAnalyzer.MaximumAttachmentBytes)
            throw new InvalidDataException("Der fertige Anhang überschreitet die Grenze von 20 MiB und wurde verworfen.");
        var inspection = AttachmentSafetyAnalyzer.Inspect(requested.OriginalFileName, requested.MimeType, bytes);
            var systemHandling = WindowsAttachmentManager.MarkAndRequestWindowsHandling(fullDestination);
            if (!File.Exists(fullDestination))
                throw new IOException("Windows hat die Datei während der lokalen Sicherheitsübergabe entfernt. Es wurde kein Scanergebnis bestätigt.");
            var afterSystemHash = await ComputeSha256Async(fullDestination, cancellationToken);
            if (!string.Equals(afterSystemHash, inspection.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Windows hat die gespeicherte Datei verändert. Die Integrität stimmt nicht mehr überein; bitte die Datei nicht öffnen.");
            return new AttachmentDownloadResult(inspection, systemHandling);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<SafeMessageContent> LoadSafePlainTextAsync(AccountConfig account, string folderPath, uint uidValue,
        CancellationToken cancellationToken = default, uint uidValidity = 0)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var folder = client.GetFolder(folderPath);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureMessageValidity(folder, uidValidity);
        var uid = new UniqueId(uidValue);
        var summaries = await folder.FetchAsync(new[] { uid }, MessageSummaryItems.BodyStructure | MessageSummaryItems.Size, cancellationToken);
        var summary = summaries.FirstOrDefault();
        if (summary is null) throw new InvalidOperationException("Die Nachricht ist nicht mehr in diesem Ordner vorhanden. Bitte neu abrufen.");
        if (OpenPgpMime.IsEncrypted(summary.Body?.ContentType))
            return new SafeMessageContent("Diese OpenPGP-Nachricht ist verschlüsselt. Wähle „Entschlüsseln“, um sie lokal im sicheren Lesebereich zu öffnen.", false)
            { OpenPgp = new(true, false, OpenPgpSignatureStatus.None), OpenPgpAttachments = [] };
        if (OpenPgpMime.IsSigned(summary.Body?.ContentType))
        {
            using var protectedMessage = await LoadOpenPgpMessageAsync(folder, uid, summary.Size, cancellationToken);
            return ReadOpenPgpContent(protectedMessage, null, null, cancellationToken);
        }
        return await ReadOrdinaryTextAsync(folder, uid, summary, cancellationToken);
    }

    public async Task<MessageSafetyReport> AnalyzeHeadersAsync(AccountConfig account, string folderPath, uint uidValue,
        CancellationToken cancellationToken = default, uint uidValidity = 0)
    {
        using var client = await ConnectImapAsync(account, cancellationToken);
        var folder = client.GetFolder(folderPath);
        await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken);
        EnsureMessageValidity(folder, uidValidity);
        return await ReadSafetyHeadersAsync(folder, new UniqueId(uidValue), cancellationToken);
    }

    public SmtpCheck? LastSmtpCheck(string accountId) => _smtpChecks.GetValueOrDefault(accountId);
    public (OutgoingState State, bool? CopySaved)? LastSubmission(string accountId) =>
        _lastSubmissions.TryGetValue(accountId, out var result) ? result : null;

    public async Task<SmtpCheck> TestSmtpConnectionAsync(AccountConfig account)
    {
        try
        {
            using var smtp = await OpenAuthenticatedSmtpAsync(account);
            try { await smtp.DisconnectAsync(true); }
            catch (Exception) { }
        }
        catch (Exception) { /* The connection and authentication outcomes have already been recorded. */ }
        return LastSmtpCheck(account.Id) ?? new SmtpCheck(null, null, DateTimeOffset.Now, "SMTP-Prüfung konnte nicht abgeschlossen werden.");
    }

    public async Task<OutgoingResult> SubmitReviewedAsync(OutgoingDraft draft, OutgoingReview review, OutgoingDraftStore store)
    {
        OfflineNetwork.RequireOnline();
        var account = review.Account ?? throw new InvalidOperationException("Absenderkonto fehlt.");
        await _writeActionGate.WaitAsync();
        try
        {
            OfflineNetwork.RequireOnline();
            var result = await OutgoingDelivery.SubmitAsync(draft, review, store,
                async () => new SmtpOutgoingTransport(await OpenAuthenticatedSmtpAsync(account)),
                async message =>
                {
                    using var imap = await ConnectImapAsync(account, CancellationToken.None);
                    var sent = imap.GetFolder(SpecialFolder.Sent)
                        ?? throw new InvalidOperationException("Der Server hat keinen als Gesendet erkannten Ordner bereitgestellt.");
                    await sent.AppendAsync(message, MessageFlags.Seen);
                }, () => OpenPgpDesktop.Vault.Revision);
            _lastSubmissions[account.Id] = (result.State, result.CopySaved);
            return result;
        }
        finally { _writeActionGate.Release(); }
    }

    private async Task<SmtpClient> OpenAuthenticatedSmtpAsync(AccountConfig account, CancellationToken token = default,
        AccountLogin? attempt = null, ConnectionProgress? progress = null, bool remember = true, System.Net.Sockets.Socket? socket = null,
        bool authenticate = true)
    {
        OfflineNetwork.RequireOnline();
        if (account.Paused && progress is null) throw new InvalidOperationException("Dieses Konto ist pausiert.");
        progress ??= new ConnectionProgress();
        var smtp = new SmtpClient { Timeout = (int)NetworkTimeout.TotalMilliseconds, CheckCertificateRevocation = true };
        try
        {
            await ConnectEncryptedAsync(smtp, account, smtp: true, progress, remember, socket, token, authenticate);
            if (authenticate)
            {
                await AuthenticateAccountAsync(smtp, account, smtp: true, attempt, progress, token);
                if (remember)
                {
                    RememberConnection(account, "SMTP", progress.Result(account, "SMTP-Anmeldung bestätigt."));
                    _smtpChecks[account.Id] = new(true, true, DateTimeOffset.Now, "Verschlüsselte SMTP-Verbindung und Anmeldung bestätigt.");
                }
            }
            return smtp;
        }
        catch (Exception error)
        {
            if (remember && !token.IsCancellationRequested)
            {
                var detail = progress.Failure(error);
                RememberConnection(account, "SMTP", progress.Result(account, detail));
                _smtpChecks[account.Id] = new(progress.Tls, progress.Authenticated, DateTimeOffset.Now, detail);
            }
            smtp.Dispose();
            throw;
        }
    }

    private sealed class SmtpOutgoingTransport(SmtpClient client) : IOutgoingTransport
    {
        public async Task SubmitAsync(MimeMessage message, MailboxAddress sender, IReadOnlyList<MailboxAddress> recipients) =>
            await client.SendAsync(FormatOptions.Default, message, sender, recipients);

        public Task DisconnectAsync() => client.DisconnectAsync(true);
        public void Dispose() => client.Dispose();
    }
}
