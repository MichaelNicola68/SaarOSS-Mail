// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace SaarOSS.Mail.Services;

public enum PrivacyPresence { Present, Missing, Unchecked }

public sealed record PrivacyStorageItem(string Title, string Location, string Description, PrivacyPresence Presence);

/// <summary>Erfasst die Existenz bekannter Profilpfade über Dateimetadaten, ohne deren Inhalte zu öffnen.</summary>
public static class PrivacyInventory
{
    public static string ProfileDirectory => Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");

    public static IReadOnlyList<PrivacyStorageItem> Inspect(string profileDirectory)
    {
        PrivacyStorageItem Item(string title, string relative, string description, bool directory = false) =>
            new(title, relative, description, InspectPath(Path.Combine(profileDirectory, relative), directory));

        return
        [
            Item("Kontokonfiguration", "accounts.json", "Kontonamen, E-Mail-Adressen und Servereinstellungen in einer lokalen JSON-Datei."),
            new("Kennwörter", "Windows-Anmeldeinformationsverwaltung", "Kontokennwörter werden separat von Windows verwaltet. Dieses Fenster prüft keine einzelnen Zugangsdaten.", PrivacyPresence.Unchecked),
            Item("OAuth-Zugangsdaten", "private-oauth", "Windows DPAPI schützt OAuth-Token. Sie gehören nicht zu portablen Profilsicherungen.", directory: true),
            Item("Abrufzeiten", "account-fetch-times.json", "Zeit des letzten erfolgreichen Nachrichtenabrufs je lokaler Kontokennung."),
            Item("Adressbuch", ProtectedContactStore.FileName, "Windows DPAPI schützt Kontakte, Gruppen, Fotos und Adressbuchansicht für dieses Windows-Benutzerprofil."),
            Item("Entwürfe und Versandverlauf", "compose.dat", "Windows DPAPI schützt Entwürfe, Signaturen, Empfängerhistorie, Versandstatus und Editor-Einstellungen für das Windows-Benutzerprofil."),
            Item("OpenPGP-Schlüssel", OpenPgpVault.FileName, "Windows DPAPI schützt die lokale Ablage. Private Schlüssel haben einen zusätzlichen Passphrasenschutz und erfordern eine gesonderte Schlüsselsicherung."),
            Item("Offline-Nachrichtenspeicher", "offline", "AES-GCM-geschützte Nachrichten und Anhänge in SQLite. Der Datenbankschlüssel ist Windows-benutzergebunden geschützt. Den tatsächlichen Speicherverbrauch zeigt das Offline-Zentrum.", directory: true),
            Item("Nachrichtenregeln und Regelprotokoll", MailRuleStore.FileName, "Windows DPAPI schützt Regelwerte und Aktionsbelege. Das Protokoll speichert keinen Nachrichteninhalt."),
            Item("Abruf- und Lesestatusoptionen", "preferences.json", "Abrufintervall, Lesestatusoption und Favoriten."),
            Item("Fenster und Ansicht", "ui-settings.json", "Fensterposition, Ansichten, Spalten und Schutzakte."),
            Item("Kontennavigation", "navigation-state.json", "Eingeklappte und ausgeklappte Konten."),
            Item("Lokale Diagnose", "logs", "Bereinigte Laufzeitmeldungen. Vor einer Weitergabe dennoch auf persönliche Angaben prüfen.", directory: true),
            Item("Aktualisierungsdaten", "updates", "Lokale Serverkonfiguration und Dateien aus ausdrücklich gestarteten Aktualisierungen. Ein Ordner allein bestätigt keine eingerichtete Verbindung.", directory: true),
            Item("Installationssicherungen", "installer-backups", "Sicherungen können Kopien der Programmeinstellungen und der verschlüsselten Entwurfsdatei enthalten.", directory: true)
        ];
    }

    public static PrivacyPresence InspectPath(string path, bool directory)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return PrivacyPresence.Unchecked;
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (root is null || root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
                return PrivacyPresence.Unchecked;
            if (fullPath.Equals(root, StringComparison.OrdinalIgnoreCase))
                return directory ? PrivacyPresence.Present : PrivacyPresence.Unchecked;

            // Prüfe Eltern zuerst. Verlinkte oder nur online verfügbare Ordner werden nicht verfolgt.
            var parts = fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                var attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) return PrivacyPresence.Unchecked;
                var expectedDirectory = i < parts.Length - 1 || directory;
                if (((attributes & FileAttributes.Directory) != 0) != expectedDirectory) return PrivacyPresence.Unchecked;
            }
            return PrivacyPresence.Present;
        }
        catch (FileNotFoundException) { return PrivacyPresence.Missing; }
        catch (DirectoryNotFoundException) { return PrivacyPresence.Missing; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return PrivacyPresence.Unchecked;
        }
    }
}
