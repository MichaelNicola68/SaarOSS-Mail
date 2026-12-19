// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

internal static class DesktopPrivacy
{
    internal sealed record Entry(string Title, string Description, string Status, long? Bytes = null);

    internal static Entry[] Inspect(DesktopProfile profile)
    {
        var protector = OperatingSystem.IsWindows() ? "Windows DPAPI, an das Windows-Benutzerkonto gebunden." : "Lokaler Verschlüsselungsschlüssel im Secret Service.";
        return
        [
            InspectPath("Kontokonfiguration", "Lokale Kontonamen, E-Mail-Adressen und Servereinstellungen. Zugangsdaten liegen separat.",
                Path.Combine(profile.Data, "konten.json")),
            new("Kennwörter und OAuth-Zugänge", OperatingSystem.IsWindows()
                ? "Passwörter liegen im Windows-Anmeldeinformationsspeicher, OAuth-Daten in einer benutzergeschützten Ablage. Einzelne Zugänge werden hier nicht gelesen."
                : "Kontozugänge und verfügbare OAuth-Daten liegen im Secret Service. Einzelne Zugänge werden hier nicht gelesen.", "Ungeprüft"),
            InspectPath("Entwürfe, Versandzustände und Signaturen", protector, Path.Combine(profile.Data, "nachrichteneditor", "compose.dat")),
            InspectPath("Kontakte, Gruppen und Fotos", protector, Path.Combine(profile.Data, "adressbuch", ProtectedContactStore.FileName)),
            InspectPath("Fenster und Ansicht", "Layout und Nachrichtenspalten werden lokal gespeichert.", Path.Combine(profile.Configuration, "ansicht.json")),
            InspectPath("Kontenansicht, Favoriten und Abrufzeiten", "Lokale Navigations-, Abruf- und Verbindungseinstellungen.", Path.Combine(profile.Data, "mailansicht.json")),
            InspectPath("Lokale Diagnosen", "Der Absturzbericht enthält Fehlerklasse, Fehlercode und Programmfunktionen. Nachrichten und Kennwörter werden nicht erfasst.", profile.Diagnostics),
            InspectPath("Verwaltete Sicherungen", "Enthält lokale Sicherungsdateien und den Bereich für in Quarantäne verschobene temporäre Dateien.", profile.Backups),
            InspectPath("Lokaler Zwischenspeicher", "Nur die bekannten Dateien in diesem Profil werden gezählt. Offline-Nachrichten werden getrennt über verschlüsselte Archive geöffnet.", profile.Cache),
            InspectPath("Lokale Sitzungsdateien", "Geöffnete Offline-Archive nutzen eine vorübergehende geschützte Sitzung.", profile.Runtime),
            InspectPath("OpenPGP-Schlüssel", "Persönliche Schlüssel bleiben passphrasengeschützt. Die lokale Ablage nutzt zusätzlich " + protector +
                " Private Schlüssel brauchen eine eigene verschlüsselte Schlüsselsicherung.", Path.Combine(profile.Data, "openpgp", OpenPgpVault.FileName)),
            InspectPath("Nachrichten und Anhänge offline", "SQLite speichert Nachrichtendaten verschlüsselt. Bestand, Anhänge und letzter bestätigter Abgleich stehen im Offline-Zentrum.",
                Path.Combine(profile.Data, "offline")),
            InspectPath("Regeldefinitionen und Regelprotokoll", "Die lokale Ablage nutzt " + protector + " Das Protokoll speichert keinen Nachrichteninhalt.",
                Path.Combine(profile.Data, "regeln", MailRuleStore.FileName)),
            new("Speicherorte außerhalb des Profils", "Selbst gewählte Sicherungs- und Exportdateien sowie Mailserver werden von der Speicherübersicht nicht durchsucht.", "Nicht erfasst")
        ];
    }

    private static Entry InspectPath(string title, string description, string path)
    {
        try
        {
            CheckLocal(path);
            var attributes = File.GetAttributes(path);
            if (!attributes.HasFlag(FileAttributes.Directory)) return new(title, description, "", new FileInfo(path).Length);
            long total = 0;
            var count = 0;
            var queue = new Queue<string>();
            queue.Enqueue(path);
            while (queue.TryDequeue(out var directory))
            {
                CheckLocal(directory);
                foreach (var item in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > 3000) return new(title, description, $"Teilweise erfasst · mindestens {total:N0} Byte");
                    var state = File.GetAttributes(item);
                    if ((state & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) continue;
                    if (state.HasFlag(FileAttributes.Directory)) queue.Enqueue(item);
                    else total += new FileInfo(item).Length;
                }
            }
            return new(title, description, "", total);
        }
        catch (FileNotFoundException) { return new(title, description, "Noch nicht vorhanden"); }
        catch (DirectoryNotFoundException) { return new(title, description, "Noch nicht vorhanden"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        { return new(title, description, "Ungeprüft"); }
    }

    internal sealed record TemporaryFile(string Path, long Bytes, DateTime WriteTime);

    internal static TemporaryFile[] TemporaryFiles(DesktopProfile profile)
    {
        var stale = DateTime.UtcNow.AddDays(-14);
        return new[] { profile.Data, profile.Configuration, profile.Diagnostics, Path.Combine(profile.Data, "nachrichteneditor"),
                Path.Combine(profile.Data, "adressbuch") }.Distinct().SelectMany(directory =>
        {
            CheckLocal(directory);
            if (!Directory.Exists(directory)) return Array.Empty<TemporaryFile>();
            return Directory.EnumerateFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly).Take(1000)
                .Where(path => KnownTemp(Path.GetFileName(path)))
                .Select(path => new FileInfo(path))
                .Where(info => (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) == 0 &&
                    info.LastWriteTimeUtc < stale)
                .Select(info => new TemporaryFile(info.FullName, info.Length, info.LastWriteTimeUtc)).ToArray();
        }).Take(300).ToArray();
    }

    internal static int Quarantine(DesktopProfile profile, TemporaryFile[] preview)
    {
        var permitted = TemporaryFiles(profile).ToHashSet();
        var destination = Path.Combine(profile.Backups, "temporaere-dateien");
        DesktopProfile.EnsurePrivateDirectory(destination);
        var moved = 0;
        foreach (var entry in preview.Distinct())
        {
            if (!permitted.Contains(entry)) continue;
            CheckLocal(entry.Path);
            var target = Path.Combine(destination, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(entry.Path));
            try { File.Move(entry.Path, target, overwrite: false); moved++; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return moved;
    }

    internal static string Diagnostics(DesktopProfile profile)
    {
        var path = Path.Combine(profile.Diagnostics, "letzter-absturz.json");
        CheckLocal(path);
        if (!File.Exists(path)) return "In diesem Profil ist kein lokaler Absturzbericht vorhanden.";
        using var file = File.OpenRead(path);
        if (file.Length > 32 * 1024) throw new InvalidDataException("Der Diagnosebericht überschreitet die lokale Größenbegrenzung.");
        using var parsed = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 5 });
        var record = parsed.RootElement;
        var time = record.GetProperty("ZeitpunktUtc").GetDateTimeOffset().ToLocalTime();
        var type = record.GetProperty("Fehlerklasse").GetString() ?? "";
        var code = record.GetProperty("Fehlercode").GetInt32();
        var frames = record.GetProperty("Programmfunktionen").EnumerateArray().Take(32).Select(item => item.GetString() ?? "")
            .Where(item => item.StartsWith("SaarOSS.Mail.", StringComparison.Ordinal) && IsIdentifier(item));
        return $"Letzter lokaler Absturz · {time:g}\nFehlerklasse · {(IsIdentifier(type) ? type : "Unbekannt")}\nFehlercode · {code}\n\n" + string.Join("\n", frames);
    }

    private static bool IsIdentifier(string text) => text is { Length: > 0 and <= 400 } && text.All(character =>
        char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+' or '<' or '>');

    private static bool KnownTemp(string name)
    {
        if (!name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = name.Split('.');
        if (parts.Length == 2) return Guid.TryParseExact(parts[0], "N", out _);
        return parts.Length == 4 && parts[0] is "compose" or "contacts" && parts[1] == "dat" &&
            Guid.TryParseExact(parts[2], "N", out _);
    }

    private static void CheckLocal(string path)
    {
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
        {
            DesktopProfile.RefuseLink(item);
            try
            {
                if (File.GetAttributes(item).HasFlag(FileAttributes.Offline))
                    throw new IOException("Der Pfad verweist auf nicht lokal verfügbare Inhalte.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
