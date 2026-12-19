// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using System.Text.Json;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public enum ProfileFile { Accounts, Preferences, Layout, Navigation, Drafts, Contacts, Rules }
public sealed record ProfileChange(ProfileFile File, byte[]? Before, byte[] After);
public enum RestoreResult { None, Applied, Recovered, ProfileChanged }

public sealed class ProfileRestoreTransaction(string directory, ILocalDataProtector protector, Func<ProfileFile, string>? scopedPath = null)
{
    private const int MaxFile = 24 * 1024 * 1024;
    private const int MaxJournal = 80 * 1024 * 1024;
    private string JournalPath => Path.Combine(directory, "restore-pending.dat");
    public bool HasPending => File.Exists(JournalPath);
    private sealed record Journal(bool Applying, ProfileChange[] Changes);

    private static string FileName(ProfileFile file) => file switch
    {
        ProfileFile.Accounts => "accounts.json",
        ProfileFile.Preferences => "preferences.json",
        ProfileFile.Layout => "ui-settings.json",
        ProfileFile.Navigation => "navigation-state.json",
        ProfileFile.Drafts => "compose.dat",
        ProfileFile.Contacts => ProtectedContactStore.FileName,
        ProfileFile.Rules => MailRuleStore.FileName,
        _ => throw new InvalidDataException("Unbekannter Profilbereich.")
    };

    private string PathFor(ProfileFile file) => scopedPath is null ? Path.Combine(directory, FileName(file)) : scopedPath(file);

    public byte[]? Read(ProfileFile file) => ReadPath(PathFor(file), Limit(file));
    private static int Limit(ProfileFile file) => file switch
    {
        ProfileFile.Drafts => MaxFile,
        ProfileFile.Contacts => ProtectedContactStore.MaximumBytes,
        ProfileFile.Rules => MailRuleFormat.FileLimit,
        _ => 1024 * 1024
    };

    public void Queue(ProfileChange[] changes)
    {
        Validate(changes);
        if (File.Exists(JournalPath)) throw new IOException("Eine Wiederherstellung wartet bereits auf den Neustart.");
        if (changes.Any(change => !Equal(Read(change.File), change.Before)))
            throw new IOException("Die Profildaten haben sich seit der Vorschau geändert.");
        WriteJournal(new(false, changes), overwrite: false);
    }

    public RestoreResult ApplyQueued(CancellationToken cancel = default, Action<int>? checkpoint = null)
    {
        var encrypted = ReadPath(JournalPath, MaxJournal);
        if (encrypted is null) return RestoreResult.None;
        var plain = protector.Unprotect(encrypted);
        Journal journal;
        try { journal = JsonSerializer.Deserialize<Journal>(plain) ?? throw new InvalidDataException("Wiederherstellungsvorgang ist unlesbar."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        Validate(journal.Changes);
        if (journal.Applying)
        {
            Restore(journal);
            return RestoreResult.Recovered;
        }
        if (journal.Changes.Any(change => !Equal(Read(change.File), change.Before)))
        {
            File.Delete(JournalPath);
            return RestoreResult.ProfileChanged;
        }
        cancel.ThrowIfCancellationRequested();
        WriteJournal(journal with { Applying = true }, overwrite: true);
        try
        {
            for (var i = 0; i < journal.Changes.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var change = journal.Changes[i];
                WriteAtomic(PathFor(change.File), change.After);
                checkpoint?.Invoke(i + 1);
            }
            cancel.ThrowIfCancellationRequested();
            File.Delete(JournalPath);
            return RestoreResult.Applied;
        }
        catch
        {
            Restore(journal);
            throw;
        }
    }

    private void Restore(Journal journal)
    {
        foreach (var change in journal.Changes)
        {
            var path = PathFor(change.File);
            RejectLink(path);
            if (change.Before is { } previous) WriteAtomic(path, previous);
            else File.Delete(path);
        }
        File.Delete(JournalPath);
    }

    private void WriteJournal(Journal journal, bool overwrite)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(journal);
        try
        {
            var protectedData = protector.Protect(plain);
            if (protectedData.Length > MaxJournal) throw new InvalidDataException("Die Wiederherstellung überschreitet das lokale Limit.");
            WriteAtomic(JournalPath, protectedData, overwrite);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static void Validate(ProfileChange[] changes)
    {
        if (changes is null || changes.Length == 0 || changes.Length > Enum.GetValues<ProfileFile>().Length ||
            changes.Select(c => c.File).Distinct().Count() != changes.Length ||
            changes.Any(c => c.After is null || c.After.Length > Limit(c.File) || c.Before?.Length > Limit(c.File)))
            throw new InvalidDataException("Ungültiger Wiederherstellungsvorgang.");
        foreach (var change in changes) _ = FileName(change.File);
    }

    private static bool Equal(byte[]? first, byte[]? second) =>
        first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);

    private static byte[]? ReadPath(string path, int maximum)
    {
        try
        {
            RejectLink(path);
            using var stream = File.OpenRead(path);
            if (stream.Length is < 1 || stream.Length > maximum) throw new InvalidDataException("Eine lokale Profildatei überschreitet die Grenzen.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void RejectLink(string path)
    {
        var parents = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            parents.Push(current);
        foreach (var current in parents)
        {
            try
            {
                if ((File.GetAttributes(current) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    throw new IOException("Verlinkte oder nur online verfügbare Profilpfade sind nicht zulässig.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void WriteAtomic(string path, byte[] data, bool overwrite = true)
    {
        RejectLink(path);
        var partial = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(partial, path, overwrite);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
}
