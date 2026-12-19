// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class ImapReadSupport
{
    public const int MaxBodyBytes = 256 * 1024;

    public static async Task<IReadOnlyDictionary<string, int?>> GetUnreadCountsAsync(ImapClient client,
        IEnumerable<string> folderPaths, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var path in folderPaths.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!client.IsConnected) break;
            try
            {
                var folder = await client.GetFolderAsync(path, cancellationToken);
                await folder.StatusAsync(StatusItems.Unread, cancellationToken);
                counts[path] = folder.Unread >= 0 ? folder.Unread : null;
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // Ohne bestätigten STATUS bleibt die Anzahl unbekannt.
                counts[path] = null;
            }
        }
        return counts;
    }

    public sealed class BoundedTransferProgress(IProgress<AttachmentDownloadProgress>? progress, long maximum, CancellationToken cancellationToken) : ITransferProgress, IDisposable
    {
        private readonly CancellationTokenSource _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        public CancellationToken Token => _cancel.Token;
        public bool SizeLimitExceeded { get; private set; }
        public void Report(long bytesTransferred) => Report(bytesTransferred, 0);
        public void Report(long bytesTransferred, long totalSize)
        {
            if (bytesTransferred > maximum) { SizeLimitExceeded = true; _cancel.Cancel(); return; }
            progress?.Report(new AttachmentDownloadProgress(bytesTransferred, totalSize));
        }
        public void Dispose() => _cancel.Dispose();
    }

    public static async Task<SafeMessageContent> ReadOrdinaryTextAsync(IMailFolder folder, UniqueId uid, IMessageSummary summary, CancellationToken cancellationToken)
    {
        var plainPart = summary.BodyParts?.OfType<BodyPartText>()
            .FirstOrDefault(p => string.Equals(p.ContentType.MimeType, "text/plain", StringComparison.OrdinalIgnoreCase));
        var htmlPart = summary.BodyParts?.OfType<BodyPartText>()
            .FirstOrDefault(p => string.Equals(p.ContentType.MimeType, "text/html", StringComparison.OrdinalIgnoreCase));
        var selectedPart = plainPart ?? htmlPart;
        if (selectedPart is null) return new SafeMessageContent("Die Nachricht enthält keinen unterstützten Textinhalt.", false);
        // BODYSTRUCTURE liefert die Größe vor dem Abruf. Bei unbekannter oder zu großer
        // Größe wird der Inhalt nicht heruntergeladen, damit keine unbegrenzte MIME-Nutzlast
        // in den Arbeitsspeicher gelangt.
        if (selectedPart.Octets <= 0)
            return new SafeMessageContent("Der Server meldet keine verlässliche Größe für den Textteil. Aus Sicherheitsgründen wurde der Inhalt nicht heruntergeladen.", false);
        if (selectedPart.Octets > MaxBodyBytes)
            return new SafeMessageContent($"Der Textteil ist mit {selectedPart.Octets:N0} Byte größer als die Grenze von 256 KiB. Er wurde nicht heruntergeladen.", false);

        using var transfer = new BoundedTransferProgress(null, MaxBodyBytes + 64 * 1024, cancellationToken);
        MimeEntity entity;
        try { entity = await folder.GetBodyPartAsync(uid, selectedPart, transfer.Token, transfer); }
        catch (OperationCanceledException) when (transfer.SizeLimitExceeded)
        {
            return new SafeMessageContent("Der Textabruf hat die Übertragungsgrenze überschritten und wurde abgebrochen.", false);
        }
        if (transfer.SizeLimitExceeded)
            return new SafeMessageContent("Der Textabruf hat die Übertragungsgrenze überschritten und wurde abgebrochen.", false);
        if (entity is not TextPart textPart) return new SafeMessageContent("Der Textinhalt konnte nicht sicher gelesen werden.", false);
        return SafeText(textPart, plainPart is null);
    }

    public static SafeMessageContent SafeText(TextPart textPart, bool isHtml)
    {
        PreservedMessageLink[]? preservedLinks = null;
        var limited = false;
        string text;
        if (isHtml)
        {
            try
            {
                var conversion = SafeHtmlTextConverter.ConvertWithLinks(textPart.Text ?? string.Empty);
                text = conversion.Text;
                preservedLinks = conversion.Links;
                limited = conversion.LinksLimited;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return new SafeMessageContent("Die lokale HTML-Umwandlung hat ihr Zeitlimit erreicht. Der Inhalt wurde nicht angezeigt.", false);
            }
        }
        else text = textPart.Text ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(text) <= MaxBodyBytes)
        {
            string? markup = null;
            if (isHtml && !limited)
            {
                try { markup = SafeMailHtml.Import(textPart.Text ?? "").Document.Html; }
                catch (InvalidDataException) { /* Die unabhängig erzeugte Nurtextansicht bleibt verfügbar. */ }
            }
            return new SafeMessageContent(text, true, isHtml, preservedLinks, limited) { FormattedMarkup = markup };
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        // Decode only the first 256 KiB; the decoder omits a partial trailing UTF-8 sequence.
        return new SafeMessageContent(new UTF8Encoding(false, false).GetString(bytes, 0, MaxBodyBytes) + "\n\n[Inhalt nach 256 KiB aus Sicherheitsgründen abgeschnitten.]", true, isHtml, preservedLinks, true);
    }

    public static async Task<MessageSafetyReport> ReadSafetyHeadersAsync(IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
    {
        using var transfer = new BoundedTransferProgress(null, 64 * 1024, cancellationToken);
        var headers = await folder.GetHeadersAsync(uid, transfer.Token, transfer);
        if (transfer.SizeLimitExceeded) throw new InvalidDataException("Der Nachrichtenkopf überschreitet die Übertragungsgrenze.");
        var fromHeaders = headers.Where(h => h.Id == HeaderId.From).Take(2).Select(h => h.Value).ToArray();
        var replyHeaders = headers.Where(h => h.Id == HeaderId.ReplyTo).Take(2).Select(h => h.Value).ToArray();
        var fromHeader = fromHeaders.FirstOrDefault() ?? "";
        var replyTo = replyHeaders.FirstOrDefault() ?? "";
        var fromAddress = LocalMessageSecurityAnalyzer.ParseFirstAddress(fromHeader);
        var differs = fromAddress.Contains('@') && InternetAddressList.TryParse(replyTo, out var replyAddresses) &&
            replyAddresses.Mailboxes.Any(address => !address.Address.Equals(fromAddress, StringComparison.OrdinalIgnoreCase));
        var authResults = headers.Where(h => string.Equals(h.Field, "Authentication-Results", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value).Take(4).ToArray();
        return new MessageSafetyReport(fromHeader, replyTo, differs,
            string.Join(" | ", authResults.Take(3)), authResults.Length > 3 || fromHeaders.Length > 1 || replyHeaders.Length > 1)
        {
            AmbiguousReplyTo = replyHeaders.Length > 1 || replyHeaders.Length == 1 && string.IsNullOrWhiteSpace(replyTo) ||
                replyHeaders.Length == 0 && fromHeaders.Length != 1
        };
    }

    public static void EnsureMessageValidity(IMailFolder folder, uint uidValidity)
    {
        if (uidValidity != 0 && folder.UidValidity != uidValidity) throw new MailboxChangedException();
    }

    private static readonly (SpecialFolder Special, MailboxRole Role, FolderAttributes Flag, NavigationFolderRole? Navigation)[] SpecialFolders =
    [
        (SpecialFolder.Junk, MailboxRole.Spam, FolderAttributes.Junk, NavigationFolderRole.Spam),
        (SpecialFolder.Trash, MailboxRole.Trash, FolderAttributes.Trash, NavigationFolderRole.Trash),
        (SpecialFolder.Archive, MailboxRole.Archive, FolderAttributes.Archive, NavigationFolderRole.Archive),
        (SpecialFolder.Sent, MailboxRole.Sent, FolderAttributes.Sent, NavigationFolderRole.Sent),
        (SpecialFolder.Drafts, MailboxRole.Drafts, FolderAttributes.Drafts, NavigationFolderRole.Drafts),
        (SpecialFolder.All, MailboxRole.Protected, FolderAttributes.All, null),
        (SpecialFolder.Flagged, MailboxRole.Protected, FolderAttributes.Flagged, null),
        (SpecialFolder.Important, MailboxRole.Protected, FolderAttributes.Important, NavigationFolderRole.Important)
    ];

    public static async Task<MailboxFolder[]> ListMailboxesAsync(ImapClient client, CancellationToken token)
    {
        if (client.PersonalNamespaces.Count == 0) return [Describe(client, client.Inbox)];
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], cancellationToken: token);
        return folders.Select(folder => Describe(client, folder)).DistinctBy(folder => folder.Path).ToArray();
    }

    public static MailboxFolder Describe(ImapClient client, IMailFolder folder)
    {
        var flags = folder.Attributes;
        var preferred = ReferenceEquals(folder, client.Inbox);
        var role = preferred || flags.HasFlag(FolderAttributes.Inbox) ? MailboxRole.Inbox : MailboxRole.Custom;
        NavigationFolderRole? navigation = role == MailboxRole.Inbox ? NavigationFolderRole.Inbox : null;
        if (role == MailboxRole.Custom)
            foreach (var (special, candidate, flag, navigationRole) in SpecialFolders)
            {
                var assigned = FindSpecialFolder(client, special)?.FullName == folder.FullName;
                if (flags.HasFlag(flag) || assigned)
                {
                    role = candidate;
                    navigation = navigationRole;
                    preferred = assigned;
                    break;
                }
            }
        // Gängige Rollenbezeichnungen ohne SPECIAL-USE werden vorsorglich vor Umbenennen und Leeren geschützt.
        if (role == MailboxRole.Custom && (flags.HasFlag(FolderAttributes.All) || ProtectedFolderNames.Contains(folder.Name))) role = MailboxRole.Protected;
        if (navigation is null && (flags.HasFlag(FolderAttributes.Important) || FindSpecialFolder(client, SpecialFolder.Important)?.FullName == folder.FullName))
        {
            navigation = NavigationFolderRole.Important;
            preferred = FindSpecialFolder(client, SpecialFolder.Important)?.FullName == folder.FullName;
        }
        return new(folder.FullName, role, (flags & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0,
            (flags & (FolderAttributes.NoInferiors | FolderAttributes.NonExistent)) == 0 && folder.DirectorySeparator != '\0')
        {
            NavigationRole = navigation,
            PreferredForNavigation = preferred
        };
    }

    private static readonly HashSet<string> ProtectedFolderNames = new(
        ["INBOX", "Posteingang", "Spam", "Junk", "Junk E-mail", "Bulk Mail", "Trash", "Papierkorb", "Deleted", "Deleted Items",
         "Gelöscht", "Gelöschte Elemente", "Sent", "Sent Items", "Sent Mail", "Gesendet", "Drafts", "Entwürfe", "Archive",
         "Archiv", "All Mail", "Alle Nachrichten", "Wichtig", "Important", "Flagged", "Starred", "[Gmail]", "[Google Mail]"],
        StringComparer.OrdinalIgnoreCase);

    public static IMailFolder? FindSpecialFolder(ImapClient client, SpecialFolder role)
    {
        try { return client.GetFolder(role); }
        catch (NotSupportedException) { return null; }
    }

    public static SpecialFolder SpecialForRole(MailboxRole role) => SpecialFolders.Single(entry => entry.Role == role).Special;

    public const MessageSummaryItems OverviewFields = MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
        MessageSummaryItems.InternalDate | MessageSummaryItems.Flags | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure;

    public static MailSummary ToMailSummary(AccountConfig account, string path, uint validity, IMessageSummary summary)
    {
        var envelope = summary.Envelope;
        var mailbox = envelope?.From?.Mailboxes.FirstOrDefault();
        var flags = summary.Flags.GetValueOrDefault();
        var to = envelope?.To?.Mailboxes.Select(address => address.Address).ToArray() ?? [];
        var cc = envelope?.Cc?.Mailboxes.Select(address => address.Address).ToArray() ?? [];
        var recipients = to.Concat(cc).Where(address => !string.IsNullOrWhiteSpace(address))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var attachments = summary.BodyParts?.OfType<BodyPartBasic>().Where(part => part.IsAttachment || !string.IsNullOrWhiteSpace(part.FileName))
            .Select(part => new MailAttachmentInfo(part.PartSpecifier,
                string.IsNullOrWhiteSpace(part.FileName) ? part is BodyPartMessage ? "Eingebettete-Nachricht.eml" : "Anhang ohne Dateinamen" : part.FileName,
                part.Octets, part.ContentType?.MimeType ?? "application/octet-stream",
                part.ContentTransferEncoding?.ToString() ?? "nicht angegeben", part is BodyPartMessage)).ToArray() ?? [];
        return new()
        {
            AccountId = account.Id, AccountName = account.DisplayName, AccountColor = account.Color, FolderPath = path,
            Uid = summary.UniqueId.Id, UidValidity = validity,
            Sender = mailbox?.Name is { Length: > 0 } name ? name : mailbox?.Address ?? "Unbekannter Absender",
            SenderAddress = mailbox?.Address ?? "",
            Recipients = recipients.Length == 0 ? "Keine Empfängerangabe" : string.Join("; ", recipients),
            LiveTo = to, LiveCc = cc,
            Subject = string.IsNullOrWhiteSpace(envelope?.Subject) ? "(Ohne Betreff)" : envelope.Subject,
            Date = summary.InternalDate ?? envelope?.Date ?? DateTimeOffset.MinValue,
            Size = summary.Size.GetValueOrDefault(), Attachments = attachments,
            AttachmentNames = attachments.Select(part => part.OriginalFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            OpenPgpMimeEncrypted = summary.Body?.ContentType is { } contentType ? OpenPgpMime.IsEncrypted(contentType) : null,
            OpenPgpMimeSigned = OpenPgpMime.IsSigned(summary.Body?.ContentType),
            OverviewConfirmed = summary.Flags.HasValue && summary.Body is not null,
            IsRead = flags.HasFlag(MessageFlags.Seen), IsFlagged = flags.HasFlag(MessageFlags.Flagged)
        };
    }
}
