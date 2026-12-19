// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using System.IO;

namespace SaarOSS.Mail.Services;

/// <summary>Local, conservative attachment checks. This is not a malware scanner.</summary>
public static class AttachmentSafetyAnalyzer
{
    public const long MaximumAttachmentBytes = 20L * 1024 * 1024;
    public static bool IsSizeWithinLimit(long size) => size >= 0 && size <= MaximumAttachmentBytes;
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".msi", ".msp", ".dll", ".cpl", ".ocx", ".sys", ".lnk", ".url",
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".reg", ".jar", ".sh", ".appx", ".msix"
    };
    private static readonly HashSet<string> KnownDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".zip", ".gz", ".rar", ".7z", ".doc", ".docx",
        ".docm", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".pptm", ".txt", ".rtf"
    };

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Anhang.dat";
        var leaf = name.Replace('\\', '/').Split('/').LastOrDefault() ?? "Anhang.dat";
        const string invalid = "<>:\"/\\|?*";
        var builder = new StringBuilder(Math.Min(leaf.Length, 180));
        foreach (var rune in leaf.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || rune.Value is 0x202A or 0x202B or 0x202D or 0x202E or 0x2066 or 0x2067 or 0x2068 or 0x2069 or 0x200B or 0x200E or 0x200F)
                continue;
            if (rune.IsAscii && invalid.Contains((char)rune.Value)) { builder.Append('_'); continue; }
            if (builder.Length + rune.Utf16SequenceLength > 180) break;
            builder.Append(rune.ToString());
        }
        var result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(result) || result is "." or "..") return "Anhang.dat";
        var deviceName = result.Split('.')[0];
        if (deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) || deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) || deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (deviceName.Length == 4 && (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && deviceName[3] is >= '1' and <= '9'))
            result = "_" + result;
        return result;
    }

    public static (string Name, bool Executable, bool Concealed, bool Macro, string[] Findings) InspectMetadata(string suggestedName, string mimeType)
    {
        var name = SanitizeFileName(suggestedName);
        var findings = new List<string>();
        var extension = Path.GetExtension(name);
        var extensions = name.Split('.', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        var nameRunes = suggestedName.EnumerateRunes().ToArray();
        var hasLatin = nameRunes.Any(r => r.Value is >= 0x0041 and <= 0x024F);
        var hasGreekOrCyrillic = nameRunes.Any(r => r.Value is >= 0x0370 and <= 0x052F);
        var suspiciousUnicode = nameRunes.Any(r => Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Control || r.Value is 0x2024 or 0xFF0E or 0xFF61) || (hasLatin && hasGreekOrCyrillic);
        if (suggestedName.Contains('/') || suggestedName.Contains('\\') || suggestedName.Contains(':'))
            findings.Add("Der ursprüngliche Dateiname enthält Pfadbestandteile.");
        if (suspiciousUnicode) findings.Add("Der ursprüngliche Dateiname enthielt unsichtbare Steuer- oder Schreibrichtungszeichen.");
        var dangerousExtension = extensions.Any(e => ExecutableExtensions.Contains("." + e));
        if (dangerousExtension) findings.Add("Ausführbare Datei oder Skript: nur speichern, niemals direkt aus SaarOSS Mail starten.");
        var knownExtensionBeforeFinal = extensions.Length > 1 &&
            (extensions.Take(extensions.Length - 1).Any(e => KnownDocumentExtensions.Contains("." + e)) ||
             KnownDocumentExtensions.Any(known => name[..Math.Max(0, name.Length - extension.Length)].EndsWith(known, StringComparison.OrdinalIgnoreCase)));
        if (knownExtensionBeforeFinal && dangerousExtension)
            findings.Add("Verschleierte doppelte Dateiendung erkannt.");
        else if (extensions.Length > 1 && extensions.Take(extensions.Length - 1).Any(e => KnownDocumentExtensions.Contains("." + e)))
            findings.Add("Mehrere Dateiendungen können den Dateityp verschleiern.");
        var macro = extension.Equals(".docm", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".xlsm", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".pptm", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase);
        if (macro) findings.Add("Office-Datei mit möglicher Makrofunktion. Der Dokumentinhalt und Makros wurden nicht untersucht.");
        var executableMime = mimeType.Equals("application/x-msdownload", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Equals("application/x-msdos-program", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Equals("application/x-dosexec", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Equals("application/x-sh", StringComparison.OrdinalIgnoreCase);
        if (executableMime) findings.Add("Der angegebene MIME-Typ bezeichnet ein Programm oder Skript.");
        return (name, dangerousExtension || executableMime, suspiciousUnicode || knownExtensionBeforeFinal ||
            suggestedName.Contains('/') || suggestedName.Contains('\\') || suggestedName.Contains(':'), macro, findings.ToArray());
    }

    public static AttachmentInspection Inspect(string suggestedName, string mimeType, ReadOnlySpan<byte> content)
    {
        var (name, dangerousExtension, _, _, metadataFindings) = InspectMetadata(suggestedName, mimeType);
        var findings = new List<string>(metadataFindings);
        var extension = Path.GetExtension(name);
        var detected = DetectFormat(content);
        var detectedExtension = detected switch
        {
            "PDF-Dokument" => ".pdf", "PNG-Bild" => ".png", "JPEG-Bild" => ".jpg", "GIF-Bild" => ".gif",
            "ZIP-Archiv" => ".zip", "GZIP-Archiv" => ".gz", "RAR-Archiv" => ".rar", "7z-Archiv" => ".7z",
            "Windows-Programm (PE)" => ".exe", "ELF-Programm" => ".bin", "OLE/Compound-Datei" => ".doc",
            _ => ""
        };
        if (detectedExtension.Length > 0 && !string.Equals(extension, detectedExtension, StringComparison.OrdinalIgnoreCase) &&
            !(detected == "JPEG-Bild" && extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))
            findings.Add($"Dateiendung und erkannte Dateisignatur passen nicht zusammen (Endung {extension}; erkannt: {detected}).");

        if (detected is "Windows-Programm (PE)" or "ELF-Programm" or "Skriptdatei" || dangerousExtension)
            findings.Add("Datei kann Code ausführen. SaarOSS Mail öffnet oder startet sie nicht.");
        if (detected is "ZIP-Archiv" or "GZIP-Archiv" or "RAR-Archiv" or "7z-Archiv")
            findings.Add("Archiv erkannt. Es wird nicht automatisch entpackt; Kennwortschutz und enthaltene Dateien wurden nicht geprüft.");
        if (detected == "ZIP-Archiv" && IsZipMarkedEncrypted(content))
            findings.Add("Das ZIP-Verzeichnis kennzeichnet mindestens einen Eintrag als verschlüsselt. Ein Kennwortschutz ist möglich; Inhalt und Kennwort wurden nicht geprüft.");
        if (detected == "OLE/Compound-Datei")
            findings.Add("OLE/Compound-Datei erkannt. Dokumenttyp und mögliche Makros sind anhand dieser Signatur nicht bestimmbar.");
        if (detected == "Dateiformat nicht eindeutig erkannt")
            findings.Add("Dateiformat nicht eindeutig erkannt; die Datei wurde nicht als vertrauenswürdig eingestuft.");
        if (content.Length == 0) findings.Add("Leere Datei; eine Dateiformatprüfung war nicht möglich.");
        findings.Add("Lokale Signatur- und Namensprüfung ist kein Virenscan und keine Sicherheitsgarantie.");

        return new AttachmentInspection(name, detected, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), content.Length,
            findings.ToArray(), detected is "Windows-Programm (PE)" or "ELF-Programm" or "Skriptdatei" || dangerousExtension);
    }

    public static string DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 5 && bytes[..5].SequenceEqual("%PDF-"u8)) return "PDF-Dokument";
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "PNG-Bild";
        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return "JPEG-Bild";
        if (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8))) return "GIF-Bild";
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual("PK\x03\x04"u8)) return "ZIP-Archiv";
        if (bytes.Length >= 2 && bytes[0] == 0x1f && bytes[1] == 0x8b) return "GZIP-Archiv";
        if (bytes.Length >= 7 && (bytes[..7].SequenceEqual("Rar!\x1a\x07\x00"u8) || bytes[..7].SequenceEqual("Rar!\x1a\x07\x01"u8))) return "RAR-Archiv";
        if (bytes.Length >= 6 && bytes[..6].SequenceEqual("7z\xbc\xaf\x27\x1c"u8)) return "7z-Archiv";
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 })) return "OLE/Compound-Datei";
        if (bytes.Length >= 64 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z')
        {
            var offset = BitConverter.ToInt32(bytes.Slice(0x3c, 4));
            if (offset >= 0 && offset <= bytes.Length - 4 && bytes.Slice(offset, 4).SequenceEqual("PE\0\0"u8)) return "Windows-Programm (PE)";
        }
        if (bytes.Length >= 4 && bytes[..4].SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' })) return "ELF-Programm";
        if (bytes.Length >= 2 && bytes[0] == (byte)'#' && bytes[1] == (byte)'!') return "Skriptdatei";
        return "Dateiformat nicht eindeutig erkannt";
    }

    private static bool IsZipMarkedEncrypted(ReadOnlySpan<byte> bytes)
    {
        for (var offset = 0; offset + 10 <= bytes.Length; offset++)
        {
            if (bytes[offset] != (byte)'P' || bytes[offset + 1] != (byte)'K') continue;
            var localHeader = bytes[offset + 2] == 3 && bytes[offset + 3] == 4;
            var centralHeader = bytes[offset + 2] == 1 && bytes[offset + 3] == 2;
            if (!localHeader && !centralHeader) continue;
            var flags = (ushort)(bytes[offset + (centralHeader ? 8 : 6)] | bytes[offset + (centralHeader ? 9 : 7)] << 8);
            if ((flags & 1) != 0) return true;
        }
        return false;
    }
}
