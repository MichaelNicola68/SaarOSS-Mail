// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace SaarOSS.Mail.Services;

public sealed record DiagnosticEntry(DateTimeOffset Timestamp, string Level, string Category, string Message)
{
    public override string ToString() => $"{Timestamp.LocalDateTime:dd.MM.yyyy HH:mm:ss}  [{Level}]  {Category}: {Message}";
}

/// <summary>
/// Datensparsames Fehlerprotokoll. Es werden niemals Nachrichtenkörper, Kennwörter,
/// App-Passwörter oder vollständige Authentifizierungsdaten protokolliert.
/// </summary>
public sealed class DiagnosticLog
{
    private const int MaxEntries = 300;
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private readonly ConcurrentQueue<DiagnosticEntry> _entries = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _logDirectory = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail", "logs");
    private string LogPath => Path.Combine(_logDirectory, "saaross-mail.log");

    public DiagnosticLog()
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            if (File.Exists(LogPath))
            {
                foreach (var line in File.ReadLines(LogPath).TakeLast(MaxEntries))
                {
                    var parts = line.Split('\t', 4);
                    if (parts.Length == 4 && DateTimeOffset.TryParse(parts[0], out var timestamp))
                        _entries.Enqueue(new DiagnosticEntry(timestamp, parts[1], parts[2], parts[3]));
                }
            }
        }
        catch { /* Fehler beim Lesen des Protokolls dürfen den Programmstart nicht verhindern. */ }
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warning(string category, string message) => Write("WARNUNG", category, message);

    public void Error(string category, Exception exception)
    {
        // Keine Exception-Objekte, inneren Dumps oder Nachrichteninhalte speichern.
        var safeMessage = Sanitize(UserMessageFormatter.ToGerman(exception));
        Write("FEHLER", category, $"{exception.GetType().Name}: {safeMessage}");
    }

    public void Error(string category, string safeMessage) => Write("FEHLER", category, safeMessage);

    private void Write(string level, string category, string message)
    {
        var entry = new DiagnosticEntry(DateTimeOffset.Now, level, Sanitize(category), Sanitize(message));
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries) _entries.TryDequeue(out _);
        _ = PersistAsync(entry);
    }

    private async Task PersistAsync(DiagnosticEntry entry)
    {
        await _writeLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var info = new FileInfo(LogPath);
            if (info.Exists && info.Length > MaxFileBytes)
            {
                var previous = LogPath + ".old";
                if (File.Exists(previous)) File.Delete(previous);
                File.Move(LogPath, previous);
            }
            var line = string.Join('\t', entry.Timestamp.ToString("O"), entry.Level,
                entry.Category.Replace('\t', ' '), entry.Message.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '));
            await File.AppendAllTextAsync(LogPath, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { /* Protokollierung darf die eigentliche Anwendung nicht blockieren. */ }
        finally { _writeLock.Release(); }
    }

    public IReadOnlyList<DiagnosticEntry> GetRecentEntries(int maximum = MaxEntries) =>
        _entries.ToArray().TakeLast(Math.Clamp(maximum, 1, MaxEntries)).Reverse().ToArray();

    public string GetLogDirectory() => _logDirectory;

    public string CreateSafeTextExport()
    {
        var builder = new StringBuilder();
        builder.AppendLine("SaarOSS Mail – technische Fehlerdiagnose");
        builder.AppendLine($"Erstellt: {DateTimeOffset.Now:O}");
        builder.AppendLine("Dieses Protokoll enthält keine E-Mail-Nachrichtenkörper und keine Kennwörter.");
        builder.AppendLine();
        foreach (var entry in GetRecentEntries()) builder.AppendLine(entry.ToString());
        return builder.ToString();
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Keine Detailmeldung verfügbar.";
        var result = Regex.Replace(value, @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", "[E-Mail-Adresse]", RegexOptions.IgnoreCase);
        result = Regex.Replace(result, @"(?i)(password|passwd|passwort|app[- ]?passwort|token|authorization)\s*[:=]\s*[^\s,;]+", "$1=[geschwärzt]");
        result = Regex.Replace(result, @"[\r\n\t]+", " ");
        return result.Length > 1200 ? result[..1200] + " …" : result;
    }
}
