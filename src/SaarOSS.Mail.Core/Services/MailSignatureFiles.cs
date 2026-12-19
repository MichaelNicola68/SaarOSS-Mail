// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class MailSignatureFiles
{
    private const int MaximumSignatureBytes = SafeMailHtml.MaximumImageTotal * 2;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record FileSignature(int Version, string Name, string Text, RichMailDocument? Document, SignaturePurpose Purpose);

    public static MailSignature Validate(MailSignature signature)
    {
        if (signature.Id == Guid.Empty || !Enum.IsDefined(signature.Purpose) || signature.Name is not { Length: > 0 and <= 100 } ||
            signature.Name.Any(char.IsControl) || signature.AccountId is { Length: > 128 } ||
            signature.Text is null || signature.Text.Contains('\0') || signature.Text.Length > 16000)
            throw new InvalidDataException("Die Signatur enthält ungültige Daten oder überschreitet die Größenbegrenzung.");
        if (signature.Document is null) return signature;
        var content = SafeMailHtml.Validate(signature.Document);
        if (content.PlainText.Length > 16000) throw new InvalidDataException("Die formatierte Signatur ist zu lang.");
        return signature with { Document = content.Document, Text = content.PlainText };
    }

    public static (MailSignature Signature, int RemovedItems) Import(string path, string name, string? account)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var payload = ContactTransferFiles.ReadLocalFile(path, extension == ".saarsig" ? MaximumSignatureBytes : SafeMailHtml.MaximumMarkup);
        var text = Utf8.GetString(payload).TrimStart('\uFEFF');
        if (extension is ".html" or ".htm")
        {
            var safe = SafeMailHtml.Import(text);
            return (Validate(new(Guid.NewGuid(), name, account, safe.PlainText, safe.Document)), safe.RemovedItems);
        }
        if (extension == ".saarsig")
        {
            var source = JsonSerializer.Deserialize<FileSignature>(text, new JsonSerializerOptions { MaxDepth = 16 });
            if (source is not { Version: 1 }) throw new InvalidDataException("Die Version der SaarOSS-Signaturdatei wird nicht unterstützt.");
            return (Validate(new(Guid.NewGuid(), source.Name, account, source.Text, source.Document, source.Purpose)), 0);
        }
        if (extension == ".txt") return (Validate(new(Guid.NewGuid(), name, account, text)), 0);
        throw new InvalidDataException("Wähle eine TXT-, HTML- oder SaarOSS-Signaturdatei.");
    }

    public static void Export(string path, MailSignature signature)
    {
        var safe = Validate(signature);
        var content = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" => safe.Text,
            ".html" or ".htm" => "<!doctype html><meta charset=\"utf-8\">" + ExportHtml(safe),
            ".saarsig" => JsonSerializer.Serialize(new FileSignature(1, safe.Name, safe.Text, safe.Document, safe.Purpose)),
            _ => throw new InvalidDataException("Wähle eine TXT-, HTML- oder SaarOSS-Signaturdatei.")
        };
        ContactTransferFiles.WriteNew(path, content, bom: false);
    }

    private static string ExportHtml(MailSignature signature)
    {
        var markup = signature.Document?.Html ?? SafeMailHtml.PlainMarkup(signature.Text);
        var root = XElement.Parse(markup, LoadOptions.PreserveWhitespace);
        foreach (var image in root.Descendants("img").ToArray())
            image.ReplaceWith(new XText("[Bild: " + image.Attribute("alt")?.Value + "]"));
        return root.ToString(SaveOptions.DisableFormatting);
    }
}
