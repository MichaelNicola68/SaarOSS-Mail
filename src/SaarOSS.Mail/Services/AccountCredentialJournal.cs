// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text.Json;

namespace SaarOSS.Mail.Services;

/// <summary>Enthält ausschließlich Kontokennungen und Revisionen eines vorbereiteten Zugangsdatenwechsels.</summary>
public sealed class AccountCredentialJournal : IAccountCredentialJournal
{
    private readonly string _profile = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
    private string JournalPath => Path.Combine(_profile, "pending-credential.json");
    private string StagedPath => JournalPath + ".tmp";

    public IDisposable Acquire()
    {
        Directory.CreateDirectory(_profile);
        // Fester Name ohne Löschen beim Schließen: Windows gibt die Exklusivsperre auch nach einem Prozessabbruch frei.
        return new FileStream(Path.Combine(_profile, "credential-change.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public AccountCredentialChange? Read()
    {
        if (!File.Exists(JournalPath)) return null;
        using var file = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 8192) throw new InvalidDataException("Das lokale Zugangsprotokoll überschreitet die gültige Größe.");
        var change = JsonSerializer.Deserialize<AccountCredentialChange>(file);
        if (change is null || !Valid(change))
            throw new InvalidDataException("Das lokale Zugangsprotokoll enthält ungültige Zuordnungen.");
        return change;
    }

    public void Stage(AccountCredentialChange change)
    {
        if (!Valid(change)) throw new InvalidDataException("Die Zugangsänderung hat keine gültige Kontokennung.");
        if (File.Exists(JournalPath)) throw new InvalidOperationException("Eine vorherige Zugangsänderung muss noch beim Neustart geprüft werden.");
        using (var file = new FileStream(StagedPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, change);
            file.Flush(flushToDisk: true);
        }
        File.Move(StagedPath, JournalPath);
    }

    public void Complete()
    {
        File.Delete(JournalPath);
        File.Delete(StagedPath);
    }

    private static bool Valid(AccountCredentialChange change) => change.New is { } next && ValidReference(next) &&
        next.Revision.Length == 32 && (change.Previous is not { } prior ||
            ValidReference(prior) && prior.AccountId == next.AccountId && prior.Revision != next.Revision);

    private static bool ValidReference(AccountCredentialReference reference) =>
        reference.AccountId is { Length: > 0 and <= 128 } && reference.AccountId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') &&
        (reference.Revision == "" || Guid.TryParseExact(reference.Revision, "N", out _)) &&
        Enum.IsDefined(reference.Authentication);
}

