// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using MimeKit;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record OutgoingReview(AccountConfig? Account, MailboxAddress[] To, MailboxAddress[] Cc,
    MailboxAddress[] Bcc, string Subject, string Body, OutgoingFile[] Files, OutgoingFinding[] Findings)
{
    public bool CanSend => Account is not null && !Findings.Any(finding => finding.Blocking);
    public IEnumerable<MailboxAddress> Recipients => To.Concat(Cc).Concat(Bcc);
    public long AttachmentBytes => Files.Sum(file => (long)file.Bytes.Length);
    public RichMailDocument? Formatted { get; init; }
    public UrlInspectionResult[] LinkChecks { get; init; } = [];
    public byte[] DraftDigest { get; init; } = [];
    public ApprovedMail? Approved { get; init; }
    public OpenPgpMode OpenPgp { get; init; }
    public OpenPgpPlan? KeyPlan { get; init; }
}

public static partial class OutgoingReviewer
{
    public const int MaxFileBytes = 12 * 1024 * 1024;
    public const int MaxTotalBytes = 20 * 1024 * 1024;
    public const int MaxFiles = 10;
    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true };

    public static OutgoingAttachment SelectFile(string path)
    {
        var (fullPath, bytes) = ReadFile(path, MaxFileBytes);
        try { return new(fullPath, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static byte[] ReadLocalContent(string path, int limit) => ReadFile(path, limit).Bytes;

    public static OutgoingReview Review(OutgoingDraft draft, AccountConfig? account, IEnumerable<string> known, string signature,
        MailSignature? formattedSignature = null)
    {
        var findings = new List<OutgoingFinding>();
        void Add(string title, string advice, bool blocking = false, SecurityFindingLevel level = SecurityFindingLevel.Suspicion) =>
            findings.Add(new(title, advice, blocking) { Level = level });
        if (draft.AttachmentsToReselect > 0)
            Add("Anhänge nach Wiederherstellung prüfen", "Wähle die Dateien erneut aus und bestätige die Anhangsliste im Editor.", true);
        if (account is null || account.Id != draft.AccountId || !TryMailbox(account.Email, out _))
            Add("Kein gültiges Absenderkonto", "Wähle ein eingerichtetes Konto mit gültiger Absenderadresse.", true);
        else if (draft.ExpectedAccountId.Length != 0 && draft.ExpectedAccountId != draft.AccountId)
            Add("Absenderkonto weicht vom Ausgangskonto ab", "Prüfe, ob du diese Nachricht ausdrücklich vom ausgewählten Konto senden willst.");
        if (account is not null && HasUnusualCharacters(account.Email + account.DisplayName))
            Add("Ungewöhnliche Zeichen beim Absender", "Prüfe den Namen und die vollständige Adresse des Kontos.");

        var to = ParseField(draft.To, "An", findings);
        var cc = ParseField(draft.Cc, "CC", findings);
        var bcc = ParseField(draft.Bcc, "BCC", findings);
        var recipients = to.Concat(cc).Concat(bcc).ToArray();
        var quote = draft.Quote;
        if (quote is not null && !ComposeQuote.IsValid(quote))
        {
            Add("Ursprüngliche Nachricht konnte nicht geprüft werden", "Öffne die ursprüngliche Nachricht und erstelle einen neuen Entwurf.", true);
            quote = null;
        }
        if (quote?.ReplyAddressNotice is { Length: > 0 } addressNotice)
            Add("Antwortadresse prüfen", addressNotice, quote.RequiresManualReplyAddress && to.Length == 0);
        if (quote?.Limited == true)
            Add("Zitat möglicherweise unvollständig", ComposeQuote.LimitNotice + " Prüfe den übernommenen Inhalt vor dem Versand.");
        if (draft.PrivateContactScopes is { } scopes && recipients.Any(mailbox => scopes.Any(binding =>
            binding.Key.Equals(AddressBookRules.CanonicalEmail(mailbox.Address), StringComparison.OrdinalIgnoreCase) && (binding.Value.Length == 0 || binding.Value != account?.Id))))
            Add("Kontobezogener Empfänger aus einem anderen Absenderkonto", "Wähle das ursprüngliche Absenderkonto oder entferne die betroffene Adresse aus den Empfängerfeldern.", true);
        var knownAddresses = known.Take(400).Select(Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (recipients.Length == 0) Add("Empfänger fehlt", "Gib mindestens eine Adresse unter An, CC oder BCC ein.", true);
        if (recipients.Length > 50) Add("Zu viele Empfänger", "Begrenze die Nachricht auf höchstens 50 Adressen.", true);
        if (recipients.Select(mailbox => Canonical(mailbox.Address)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != recipients.Length)
            Add("Doppelte Empfängeradresse", "Entferne Wiederholungen aus An, CC und BCC. Die Felder bleiben unverändert.", true);
        if (recipients.Any(address => !knownAddresses.Contains(Canonical(address.Address))))
            Add("Empfänger ohne bestätigten lokalen Versandverlauf", "Prüfe neue Adressen über einen bekannten Kontaktweg.", level: SecurityFindingLevel.Information);
        var knownDomains = knownAddresses.Select(Domain).Where(domain => domain.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (recipients.Any(mailbox =>
        {
            var domain = Domain(mailbox.Address);
            var canonical = Domain(Canonical(mailbox.Address));
            return HasUnusualCharacters(mailbox.Address) || LocalLinkWatcher.HasMixedScripts(domain) ||
                LocalLinkWatcher.HasMixedScripts(mailbox.Address[..mailbox.Address.IndexOf('@')]) ||
                LocalLinkWatcher.LooksSimilarToKnownBrand(canonical) ||
                (!knownDomains.Contains(canonical, StringComparer.OrdinalIgnoreCase) &&
                 knownDomains.Any(knownDomain => canonical.Length >= 5 && LocalLinkWatcher.LevenshteinAtMostOne(canonical, knownDomain)));
        }))
            Add("Ähnlich aussehende oder ungewöhnliche Empfängeradresse", "Vergleiche die Schreibweise und die vollständige Domain.");
        if (to.Length + cc.Length > 1)
            Add(cc.Length > 0 ? "Empfängeradressen sind durch An und CC sichtbar" : "Mehrere Empfängeradressen sind unter An sichtbar",
                "Nutze BCC, wenn Empfänger die anderen Adressen nicht sehen sollen.");

        var subject = draft.Subject.Trim();
        var body = draft.Body;
        RichMailContent? formatted = null;
        if (draft.Document is { } document)
        {
            try
            {
                var original = SafeMailHtml.Validate(document);
                if (!StringComparer.Ordinal.Equals(original.PlainText.ReplaceLineEndings("\n"), draft.Body.ReplaceLineEndings("\n")))
                    Add("HTML und Nurtextalternative weichen ab", "Öffne den Entwurf zur erneuten Aufbereitung und Prüfung.", true);
                if (original.RemovedItems != 0)
                    Add("Formatierung enthält entfernte Bestandteile", "Öffne den Entwurf und prüfe die bereinigte Fassung erneut.", true);
                var existingSignature = draft.IncludeSignature && formattedSignature?.Document is null &&
                    HasTrailingSignature(original.PlainText, formattedSignature?.Text ?? signature);
                formatted = SafeMailHtml.Combine(original.Document, draft.IncludeSignature && !existingSignature ? formattedSignature : null,
                    draft.IncludeSignature && !existingSignature ? signature : "");
                body = formatted.PlainText;
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException)
            { Add("Formatierte Nachricht konnte nicht geprüft werden", "Prüfe die Vorlage, eingebettete Bilder und die Größenbegrenzung.", true); }
        }
        else
        {
            var plainSignature = formattedSignature?.Text ?? signature;
            if (draft.IncludeSignature && !string.IsNullOrWhiteSpace(plainSignature) && !HasTrailingSignature(body, plainSignature))
                body += "\n\n-- \n" + plainSignature;
        }
        if (quote is not null)
        {
            body += "\n\n" + ComposeQuote.PlainText(quote);
            if (formatted is not null)
            {
                try
                {
                    formatted = ComposeQuote.Append(formatted, quote);
                    body = formatted.PlainText;
                }
                catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException or System.Xml.XmlException)
                { Add("Zitat überschreitet die Grenzen für formatierten Text", "Wechsle zu Nurtext oder kürze deinen neu verfassten Text.", true); }
            }
        }
        var linkChecks = LocalLinkWatcher.Inspect((quote?.Links ?? []).Concat(formatted?.Links ?? []).Concat(
            LocalMessageSecurityAnalyzer.VisibleAddresses(body).Select(address => new PreservedMessageLink(address, address)))).ToArray();
        if (linkChecks.Any(result => result.Risk != LinkRisk.None))
            Add("Link-Wächter meldet Auffälligkeiten", "Vergleiche den sichtbaren Linktext vor dem Versand mit der vollständigen Zieladresse.");
        if (formatted?.LowContrast == true)
            Add("Nachrichtentext mit sehr geringem Kontrast", "Prüfe Text- und Hintergrundfarben. Teile der Nachricht können schwer zu erkennen sein.");
        if (string.IsNullOrWhiteSpace(subject)) Add("Betreff fehlt", "Ergänze bei Bedarf einen aussagekräftigen Betreff.", level: SecurityFindingLevel.Information);
        if (string.IsNullOrWhiteSpace(draft.Body)) Add("Nachrichtentext ist leer", "Prüfe, ob du die Nachricht ohne Text senden willst.", level: SecurityFindingLevel.Information);
        if (draft.Subject.Length > 512 || draft.Subject.Any(char.IsControl) || body.Contains('\0') ||
            Encoding.UTF8.GetByteCount(body) > 256 * 1024)
            Add("Text oder Betreff überschreitet die erlaubten Grenzen", "Begrenze Text, Signatur und Zitat zusammen auf 256 KiB und entferne Steuerzeichen im Betreff.", true);
        else
        {
            try
            {
                var text = subject + "\n" + body;
                var authored = string.Join('\n', (subject + "\n" + draft.Body).Split('\n').TakeWhile(line =>
                    !line.StartsWith("--- Ursprüngliche Nachricht", StringComparison.Ordinal) &&
                    !line.StartsWith("--- Weitergeleitete Nachricht", StringComparison.Ordinal))
                    .Where(line => !line.AsSpan().TrimStart().StartsWith(">", StringComparison.Ordinal)));
                if (draft.Attachments.Length == 0 && AttachmentMention().IsMatch(authored))
                    Add("Möglicherweise fehlt ein Anhang", "Die Nachricht erwähnt eine beigefügte Datei. Prüfe die Anhangsliste.");
                if (SensitiveText().IsMatch(text))
                    Add("Möglicherweise vertrauliche Angaben", "Prüfe Kennwörter, Schlüssel, Zahlungs- oder Identitätsdaten und den Empfängerkreis.");
            }
            catch (RegexMatchTimeoutException)
            {
                Add("Textprüfung unvollständig", "Prüfe Nachrichtentext, vertrauliche Angaben und Anhänge selbst.");
            }
        }

        var files = new List<OutgoingFile>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        if (draft.Attachments.Length > MaxFiles)
            Add("Zu viele Anhänge", $"Es sind höchstens {MaxFiles} Anhänge zulässig.", true);
        foreach (var selected in draft.Attachments.Take(MaxFiles))
        {
            try
            {
                if (!seenFiles.Add(selected.Path)) throw new InvalidDataException("Datei ist mehrfach ausgewählt.");
                var (_, data) = ReadFile(selected.Path, Math.Min(MaxFileBytes, MaxTotalBytes - total));
                if (data.Length != selected.Size || !Convert.ToHexString(SHA256.HashData(data)).Equals(selected.Sha256, StringComparison.Ordinal))
                {
                    CryptographicOperations.ZeroMemory(data);
                    throw new InvalidDataException("Datei wurde geändert.");
                }
                total += data.Length;
                var name = Path.GetFileName(selected.Path);
                var inspection = AttachmentSafetyAnalyzer.Inspect(name, MimeTypes.GetMimeType(name), data);
                if (inspection.IsHighRisk)
                    Add($"Ausführbarer Inhalt oder gefährliche Endung · {inspection.SuggestedFileName}", "Prüfe Herkunft und Empfänger, bevor du die Datei mitschickst.");
                else if (inspection.Findings.Any(note => note.Contains("verschleier", StringComparison.OrdinalIgnoreCase) ||
                        note.Contains("Dateiendung", StringComparison.OrdinalIgnoreCase) || note.Contains("Makro", StringComparison.OrdinalIgnoreCase) ||
                        note.Contains("Schreibrichtung", StringComparison.OrdinalIgnoreCase)))
                    Add($"Auffälliger Dateityp oder Dateiname · {inspection.SuggestedFileName}", "Prüfe, ob die Datei diesem Empfänger zugänglich sein soll.");
                files.Add(new(inspection.SuggestedFileName, data));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                Add("Anhang konnte nicht unverändert übernommen werden", "Prüfe Pfad, Zugriff und Größenlimits. Entferne die Datei aus dem Entwurf und wähle sie erneut.", true);
            }
        }
        if (total > 5 * 1024 * 1024) Add("Ungewöhnlich große Anhänge", "Prüfe, ob der Mailanbieter die Größe akzeptiert. MIME-Kodierung vergrößert die Nachricht zusätzlich.");
        return new(account?.Copy(), to, cc, bcc, subject, body, files.ToArray(), findings.ToArray())
        {
            Formatted = formatted?.Document, LinkChecks = linkChecks, DraftDigest = OutgoingMime.DraftDigest(draft)
        };
    }

    private static bool HasTrailingSignature(string body, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return false;
        var text = body.ReplaceLineEndings("\n").TrimEnd();
        var ending = "-- \n" + signature.ReplaceLineEndings("\n").TrimEnd();
        return text.Equals(ending, StringComparison.Ordinal) || text.EndsWith("\n" + ending, StringComparison.Ordinal);
    }

    private static MailboxAddress[] ParseField(string text, string label, List<OutgoingFinding> findings)
    {
        if (text.Length > 8192)
        {
            findings.Add(new($"{label}: Feld zu lang", "Kürze die Empfängerliste.", true));
            return [];
        }
        var parsed = new List<MailboxAddress>();
        var entries = text.Split([',', ';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Min(entries.Length, 51); i++)
        {
            if (TryMailbox(entries[i], out var mailbox)) parsed.Add(mailbox);
            else findings.Add(HasUnusualCharacters(entries[i])
                ? new($"{label}: unsichtbare Steuerzeichen an Position {i + 1}", "Prüfe die vollständige Adresse und entferne unsichtbare Zeichen selbst.", true)
                : new($"{label}: ungültige Adresse an Position {i + 1}", "Verwende eine vollständige E-Mail-Adresse ohne Anzeigename.", true));
        }
        if (entries.Length > 50)
            findings.Add(new($"{label}: zu viele Einträge", "Verwende insgesamt höchstens 50 Empfänger.", true));
        return parsed.ToArray();
    }

    internal static bool TryMailbox(string address, out MailboxAddress mailbox)
    {
        mailbox = null!;
        if (address.Length is 0 or > 254 || address.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            address.Count(character => character == '@') != 1 || !AddressShape().IsMatch(address))
            return false;
        var local = address[..address.IndexOf('@')];
        if (Encoding.UTF8.GetByteCount(local) > 64 || local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
            return false;
        try
        {
            var domain = Idn.GetAscii(Domain(address));
            if (domain.Length > 253 || !domain.Contains('.') || domain.EndsWith('.') || domain.Split('.').Any(label => label.Length is 0 or > 63))
                return false;
            return MailboxAddress.TryParse(address, out mailbox!) && mailbox.Address == address;
        }
        catch (ArgumentException) { return false; }
    }

    private static string Canonical(string address)
    {
        var at = address.LastIndexOf('@');
        if (at < 0) return address;
        try { return address[..(at + 1)] + Idn.GetAscii(address[(at + 1)..]); }
        catch (ArgumentException) { return address; }
    }

    private static string Domain(string address) => address[(address.LastIndexOf('@') + 1)..];
    internal static bool HasUnusualCharacters(string text) => text.EnumerateRunes().Any(rune =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control);

    private static (string Path, byte[] Bytes) ReadFile(string path, long limit)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Nur vollständige lokale Pfade sind zulässig.");
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsLinux()) return (full, ReadLinuxFile(full, limit));
        if (!OperatingSystem.IsWindows()) throw new IOException("Lokale Dateien werden auf dieser Plattform nicht unterstützt.");
        var root = Path.GetPathRoot(full)!;
        if (root.Length != 3 || root[1] != ':' || full.AsSpan(root.Length).Contains(':') ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Dieser Speicherort ist nicht lokal.");
        for (var current = full; current != root; current = Path.GetDirectoryName(current) ?? root)
            if ((File.GetAttributes(current) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                throw new IOException("Verknüpfte oder nur online gespeicherte Dateien sind nicht zulässig.");
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(stream.SafeFileHandle, actual, (uint)actual.Capacity, 0);
        if (length == 0 || length >= actual.Capacity || !actual.ToString().Equals(@"\\?\" + full, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Die Datei konnte keinem eindeutigen lokalen Pfad zugeordnet werden.");
        return (full, ReadBounded(stream, limit));
    }

    private static byte[] ReadBounded(FileStream stream, long limit)
    {
        if (stream.Length > limit) throw new IOException("Die Dateigröße überschreitet das erlaubte Limit.");
        var bytes = new byte[(int)stream.Length];
        try
        {
            stream.ReadExactly(bytes);
            if (stream.ReadByte() >= 0) throw new IOException("Die Datei wurde beim Lesen vergrößert.");
            return bytes;
        }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    private static byte[] ReadLinuxFile(string full, long limit)
    {
        for (string? segment = full; segment is not null; segment = Path.GetDirectoryName(segment))
            SaarOSS.Mail.Platform.DesktopProfile.RefuseLink(segment);
        var drive = DriveInfo.GetDrives().OrderByDescending(item => item.Name.Length).FirstOrDefault(item =>
            full.StartsWith(Path.TrimEndingDirectorySeparator(item.Name) + (item.Name == "/" ? "" : "/"), StringComparison.Ordinal));
        if (drive is null || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new IOException("Dieser Speicherort ist nicht lokal.");
        const int closeOnExec = 0x80000;
        const int pathOnlyNoFollow = 0x200000 | 0x20000;
        var fd = OpenFile(full, pathOnlyNoFollow | closeOnExec);
        if (fd < 0) throw new IOException("Die lokale Datei konnte nicht sicher geöffnet werden.");
        using var descriptor = new SafeFileHandle(fd, ownsHandle: true);
        var reference = "/proc/self/fd/" + fd;
        if (StatFile(fd, "", 0x1000, 0x0001, out var info) != 0 ||
            (info.Mask & 0x0001) == 0 || (info.Mode & 0xF000) != 0x8000 ||
            !StringComparer.Ordinal.Equals(File.ResolveLinkTarget(reference, false)?.FullName, full))
            throw new IOException("Als Anhang ist nur eine eindeutige reguläre lokale Datei zulässig.");
        var readFd = OpenFile(reference, closeOnExec);
        if (readFd < 0) throw new IOException("Die geprüfte lokale Datei konnte nicht gelesen werden.");
        using var handle = new SafeFileHandle(readFd, ownsHandle: true);
        using var stream = new FileStream(handle, FileAccess.Read);
        return ReadBounded(stream, limit);
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileType
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatFile(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out LinuxFileType info);

    [GeneratedRegex(@"^[\p{L}\p{N}\p{M}.!#$%&'*+/=?^_`{|}~\-]+@[\p{L}\p{N}\p{M}.\-]+$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 100)]
    private static partial Regex AddressShape();
    [GeneratedRegex(@"\b(?:anbei|im anhang|als anlage|beigefügt|in der anlage|please find attached|attached (?:is|are|file|document)|attachment enclosed|enclosed (?:is|are|file|document))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 100)]
    private static partial Regex AttachmentMention();
    [GeneratedRegex(@"\b(?:passwort|kennwort|password|api[- ]?key|secret key|zugangscode|pin|iban|social security number|steuer[- ]?id|ausweisnummer|passport number|credit card number)\s*[:=]\s*\S{3}|-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----|\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]){11,30}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 100)]
    private static partial Regex SensitiveText();
}
