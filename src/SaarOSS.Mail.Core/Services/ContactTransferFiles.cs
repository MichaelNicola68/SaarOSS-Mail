// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record ContactImportRow(MailContact Contact, byte[]? ImportedPhoto = null);
public sealed record ContactImportResult(ContactImportRow[] Rows, int Rejected, int IgnoredImages = 0);
public sealed record ContactCsvTable(string[] Headers, string[][] Rows);

public enum ContactCsvField
{
    Ignore, GivenName, Surname, DisplayName, Title, Company, Department, JobTitle, Email, PreferredEmail,
    PrivatePhone, BusinessPhone, Mobile, PrivateStreet, PrivatePostalCode, PrivateCity, PrivateCountry,
    BusinessStreet, BusinessPostalCode, BusinessCity, BusinessCountry, Website, Birthday, Notes, Categories, Favorite
}

public static partial class ContactTransferFiles
{
    public const int MaximumInput = 16 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] ReadLocalFile(string path, int maximum = MaximumInput)
    {
        path = CheckedLocalPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > maximum) throw new InvalidDataException("Dateigröße außerhalb der zulässigen Grenzen.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Die Datei wurde während des Lesens verändert.");
        return bytes;
    }

    public static void WriteNew(string path, string content, bool bom = false) => WriteNew(path, content, bom, direct: false);

    public static void WriteNewExport(string path, string content, bool bom = false) => WriteNew(path, content, bom, direct: true);

    private static void WriteNew(string path, string content, bool bom, bool direct)
    {
        path = CheckedLocalPath(path);
        var bytes = StrictUtf8.GetBytes(content);
        if (bytes.Length > MaximumInput) throw new InvalidDataException("Der Export überschreitet das Dateilimit.");
        void WriteToNewFile(string destination)
        {
            using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (bom) stream.Write(Encoding.UTF8.Preamble);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (direct)
        {
            WriteToNewFile(path);
            return;
        }
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        ProfileRestoreTransaction.RejectLink(pending);
        try
        {
            WriteToNewFile(pending);
            ProfileRestoreTransaction.RejectLink(path);
            File.Move(pending, path, overwrite: false);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    public static string CheckedLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Wähle eine lokale Datei mit vollständigem Pfad.");
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        if (OperatingSystem.IsWindows() && (full[root.Length..].Contains(':') ||
            !new DriveInfo(root).IsReady || new DriveInfo(root).DriveType == DriveType.Network))
            throw new InvalidDataException("Netzwerkpfade und alternative Datenströme sind nicht zulässig.");
        ProfileRestoreTransaction.RejectLink(full);
        return full;
    }

    public static string DecodeText(byte[] input)
    {
        if (input.Length is < 1 or > MaximumInput) throw new InvalidDataException("Die Importdatei ist leer oder zu groß.");
        string result;
        try
        {
            var span = input.AsSpan();
            if (span.StartsWith(Encoding.Unicode.Preamble)) result = new UnicodeEncoding(false, false, true).GetString(span[2..]);
            else if (span.StartsWith(Encoding.BigEndianUnicode.Preamble)) result = new UnicodeEncoding(true, false, true).GetString(span[2..]);
            else if (span.StartsWith(Encoding.UTF8.Preamble)) result = StrictUtf8.GetString(span[3..]);
            else result = DecodeLegacyCompatible(span);
        }
        catch (DecoderFallbackException) { throw new InvalidDataException("Die Zeichencodierung der Importdatei ist ungültig."); }
        if (result.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new InvalidDataException("Die Importdatei enthält unzulässige Steuerzeichen.");
        return result;
    }

    private static string DecodeLegacyCompatible(ReadOnlySpan<byte> span)
    {
        try { return StrictUtf8.GetString(span); }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(span);
        }
    }

    public static IReadOnlyDictionary<ContactCsvField, string> Headers { get; } = new Dictionary<ContactCsvField, string>
    {
        [ContactCsvField.GivenName] = "Vorname", [ContactCsvField.Surname] = "Nachname", [ContactCsvField.DisplayName] = "Anzeigename",
        [ContactCsvField.Title] = "Titel", [ContactCsvField.Company] = "Firma", [ContactCsvField.Department] = "Abteilung",
        [ContactCsvField.JobTitle] = "Berufsbezeichnung", [ContactCsvField.Email] = "E-Mail", [ContactCsvField.PreferredEmail] = "Bevorzugte E-Mail",
        [ContactCsvField.PrivatePhone] = "Telefon privat", [ContactCsvField.BusinessPhone] = "Telefon geschäftlich", [ContactCsvField.Mobile] = "Mobiltelefon",
        [ContactCsvField.PrivateStreet] = "Straße privat", [ContactCsvField.PrivatePostalCode] = "Postleitzahl privat",
        [ContactCsvField.PrivateCity] = "Wohnort privat", [ContactCsvField.PrivateCountry] = "Land privat",
        [ContactCsvField.BusinessStreet] = "Straße geschäftlich", [ContactCsvField.BusinessPostalCode] = "Postleitzahl geschäftlich",
        [ContactCsvField.BusinessCity] = "Ort geschäftlich", [ContactCsvField.BusinessCountry] = "Land geschäftlich",
        [ContactCsvField.Website] = "Internetseite", [ContactCsvField.Birthday] = "Geburtstag", [ContactCsvField.Notes] = "Notizen",
        [ContactCsvField.Categories] = "Kategorien", [ContactCsvField.Favorite] = "Favorit"
    };

    public static ContactCsvField GuessColumn(string name)
    {
        var known = Headers.FirstOrDefault(pair => pair.Value.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (known.Key != ContactCsvField.Ignore) return known.Key;
        var normalized = name.Trim().ToLowerInvariant();
        if (normalized.Contains("email") || normalized.Contains("e-mail") || normalized == "mail") return ContactCsvField.Email;
        return normalized switch
        {
            "first name" or "firstname" => ContactCsvField.GivenName,
            "last name" or "lastname" => ContactCsvField.Surname,
            "name" or "display name" or "full name" => ContactCsvField.DisplayName,
            "organization" or "company" => ContactCsvField.Company,
            "mobile" or "mobile phone" => ContactCsvField.Mobile,
            "notes" => ContactCsvField.Notes,
            "website" => ContactCsvField.Website,
            _ => ContactCsvField.Ignore
        };
    }

    public static ContactCsvTable ReadCsv(byte[] bytes)
    {
        var text = DecodeText(bytes);
        var header = text.Split('\n', 2)[0];
        var delimiters = new[] { ';', ',', '\t' };
        var delimiter = delimiters.OrderByDescending(candidate => CountSeparators(header, candidate)).First();
        var rows = new List<string[]>();
        var fields = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var afterQuote = false;
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (quoted)
            {
                if (value != '"') cell.Append(value);
                else if (index + 1 < text.Length && text[index + 1] == '"') { cell.Append('"'); index++; }
                else { quoted = false; afterQuote = true; }
            }
            else if (value == delimiter) EndField();
            else if (value is '\r' or '\n')
            {
                if (value == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                EndRow();
            }
            else if (value == '"' && cell.Length == 0 && !afterQuote) quoted = true;
            else if (value == '"' || afterQuote) throw new InvalidDataException("CSV enthält ein ungültiges Anführungszeichen.");
            else cell.Append(value);
            if (cell.Length > 20_000) throw new InvalidDataException("Ein CSV-Feld überschreitet das Größenlimit.");
        }
        if (quoted) throw new InvalidDataException("CSV endet innerhalb eines Anführungszeichens.");
        if (cell.Length > 0 || fields.Count > 0 || afterQuote) EndRow();
        if (rows.Count == 0 || rows[0].Any(string.IsNullOrWhiteSpace) || rows.Skip(1).Any(row => row.Length != rows[0].Length))
            throw new InvalidDataException("Die CSV-Kopfzeile fehlt oder die Spaltenanzahl ist uneinheitlich.");
        return new(rows[0], rows.Skip(1).ToArray());

        void EndField()
        {
            if (fields.Count >= 64) throw new InvalidDataException("CSV enthält zu viele Spalten.");
            fields.Add(cell.ToString()); cell.Clear(); afterQuote = false;
        }
        void EndRow()
        {
            EndField();
            if (fields.Count > 1 || fields[0].Length > 0) rows.Add(fields.ToArray());
            fields.Clear();
            if (rows.Count > AddressBookRules.MaximumContacts + 1) throw new InvalidDataException("CSV enthält zu viele Kontakte.");
        }
    }

    private static int CountSeparators(string header, char delimiter)
    {
        var quoted = false;
        var count = 0;
        foreach (var value in header) { if (value == '"') quoted = !quoted; else if (!quoted && value == delimiter) count++; }
        return count;
    }

    public static ContactImportResult MapCsv(ContactCsvTable table, ContactCsvField[] mapping)
    {
        if (mapping.Length != table.Headers.Length || mapping.All(field => field == ContactCsvField.Ignore))
            throw new InvalidDataException("Ordne mindestens eine CSV-Spalte zu.");
        var result = new List<ContactImportRow>();
        var rejected = 0;
        foreach (var row in table.Rows)
        {
            var mapped = mapping.Select((field, index) => (field, value: row[index].Trim())).Where(cell => cell.field != ContactCsvField.Ignore && cell.value.Length > 0)
                .ToLookup(cell => cell.field, cell => cell.value);
            string Get(ContactCsvField field) => mapped[field].FirstOrDefault() ?? "";
            var addresses = new[] { Street(ContactAddressKind.Private, ContactCsvField.PrivateStreet, ContactCsvField.PrivatePostalCode,
                    ContactCsvField.PrivateCity, ContactCsvField.PrivateCountry),
                Street(ContactAddressKind.Business, ContactCsvField.BusinessStreet, ContactCsvField.BusinessPostalCode,
                    ContactCsvField.BusinessCity, ContactCsvField.BusinessCountry) }.Where(address => address.ToString().Length > 0).ToArray();
            try
            {
                if (mapped.Count == 0) continue;
                var emails = mapped[ContactCsvField.Email].SelectMany(value => value.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
                var preferred = Get(ContactCsvField.PreferredEmail);
                if (preferred.Length > 0) emails = emails.Append(preferred).ToArray();
                result.Add(new(AddressBookRules.Prepare(new()
                {
                    GivenName = Get(ContactCsvField.GivenName), Surname = Get(ContactCsvField.Surname), DisplayName = Get(ContactCsvField.DisplayName),
                    Title = Get(ContactCsvField.Title), Company = Get(ContactCsvField.Company), Department = Get(ContactCsvField.Department),
                    JobTitle = Get(ContactCsvField.JobTitle), Emails = emails, PreferredEmail = preferred,
                    PrivatePhone = Get(ContactCsvField.PrivatePhone), BusinessPhone = Get(ContactCsvField.BusinessPhone), Mobile = Get(ContactCsvField.Mobile),
                    PostalAddresses = addresses, Website = Get(ContactCsvField.Website), Birthday = Birthday(Get(ContactCsvField.Birthday)), Notes = Get(ContactCsvField.Notes),
                    Categories = Get(ContactCsvField.Categories).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    Favorite = Get(ContactCsvField.Favorite) is "Ja" or "1" or "true"
                })));
            }
            catch (InvalidDataException) { rejected++; }
            PostalContactAddress Street(ContactAddressKind kind, ContactCsvField street, ContactCsvField zip, ContactCsvField city, ContactCsvField country) =>
                new(kind, Get(street), Get(zip), Get(city), Get(country));
        }
        return new(result.ToArray(), rejected);
    }

    public static string ExportCsv(IEnumerable<MailContact> contacts)
    {
        var output = new StringBuilder();
        Row(Headers.Values);
        foreach (var contact in contacts)
        {
            var personal = contact.PostalAddresses.FirstOrDefault(address => address.Kind == ContactAddressKind.Private);
            var business = contact.PostalAddresses.FirstOrDefault(address => address.Kind == ContactAddressKind.Business);
            Row([contact.GivenName, contact.Surname, contact.DisplayName, contact.Title, contact.Company, contact.Department, contact.JobTitle,
                string.Join("; ", contact.Emails), contact.PreferredEmail, contact.PrivatePhone, contact.BusinessPhone, contact.Mobile,
                personal?.Street ?? "", personal?.PostalCode ?? "", personal?.City ?? "", personal?.Country ?? "",
                business?.Street ?? "", business?.PostalCode ?? "", business?.City ?? "", business?.Country ?? "",
                contact.Website, contact.Birthday?.ToString("yyyy-MM-dd") ?? "", contact.Notes, string.Join("; ", contact.Categories), contact.Favorite ? "Ja" : ""]);
        }
        return output.ToString();
        void Row(IEnumerable<string> cells)
        {
            output.Append(string.Join(";", cells.Select(value => "\"" + FormulaSafe(value).Replace("\"", "\"\"") + "\""))).Append("\r\n");
            if (output.Length > MaximumInput) throw new InvalidDataException("Der Export überschreitet das Dateilimit.");
        }
    }

    private static string FormulaSafe(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC).TrimStart();
        normalized = new string(normalized.SkipWhile(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format).ToArray()).TrimStart();
        return value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n') ||
            normalized.Length > 0 && normalized[0] is '=' or '+' or '-' or '@' ? "'" + value : value;
    }

    private static DateOnly? Birthday(string value)
    {
        if (value.Length == 0) return null;
        if (DateOnly.TryParseExact(value, ["yyyy-MM-dd", "yyyyMMdd", "dd.MM.yyyy"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)) return date;
        throw new InvalidDataException("Das Geburtstagsdatum hat kein unterstütztes Format.");
    }
}

