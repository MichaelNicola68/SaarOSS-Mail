// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SaarOSS.Mail.Updater;

internal static class Program
{
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int ShowMessageBox(IntPtr window, string text, string caption, uint type);

    private const long MaximumArchiveBytes = 600L * 1024 * 1024;
    private const long MaximumExpandedBytes = 900L * 1024 * 1024;
    private const int MaximumEntries = 3000;

    private static int Main(string[] args)
    {
        try
        {
            var options = ParseArgs(args);
            ApplyUpdate(options.PackagePath, options.ManifestPath, options.SignaturePath, options.ProcessId);
            return 0;
        }
        catch (Exception ex)
        {
            WriteLog("FEHLER: " + ex.GetType().Name + ": " + ex.Message);
            try
            {
                ShowMessageBox(IntPtr.Zero,
                    "Die Programmaktualisierung konnte nicht abgeschlossen werden. Der vorherige Programmstand wurde – soweit möglich – wiederhergestellt. Weitere technische Einzelheiten stehen in der lokalen Fehlerakte unter %LOCALAPPDATA%\\SaarOSS Mail\\logs\\updater.log.",
                    "SaarOSS Mail – Update fehlgeschlagen", 0x10);
            }
            catch { }
            return 1;
        }
    }

    private static (string PackagePath, string ManifestPath, string SignaturePath, int ProcessId) ParseArgs(string[] args)
    {
        if (args.Length != 8 || args[0] != "--install-update" || args[2] != "--manifest" ||
            args[4] != "--signature" || args[6] != "--pid")
            throw new ArgumentException("Ungültiger Aufruf des SaarOSS-Mail-Update-Helfers.");
        if (!File.Exists(args[1])) throw new FileNotFoundException("Das Update-Paket wurde nicht gefunden.", args[1]);
        if (!File.Exists(args[3])) throw new FileNotFoundException("Das signierte Update-Manifest wurde nicht gefunden.", args[3]);
        if (!File.Exists(args[5])) throw new FileNotFoundException("Die Update-Signatur wurde nicht gefunden.", args[5]);
        if (!int.TryParse(args[7], out var pid) || pid <= 0) throw new ArgumentException("Ungültige Prozess-ID.");
        return (Path.GetFullPath(args[1]), Path.GetFullPath(args[3]), Path.GetFullPath(args[5]), pid);
    }

    private sealed class SignedManifest
    {
        public string Version { get; set; } = "";
        public string PackageSha256 { get; set; } = "";
    }

    private static void ApplyUpdate(string packagePath, string manifestPath, string signaturePath, int processId)
    {
        var installRoot = Path.GetFullPath(AppContext.BaseDirectory);
        var mainExecutable = Path.Combine(installRoot, "SaarOSS.Mail.exe");
        if (!File.Exists(mainExecutable)) throw new FileNotFoundException("SaarOSS.Mail.exe wurde im Installationsordner nicht gefunden.", mainExecutable);

        var publicKeyPath = Path.Combine(installRoot, "UpdatePublicKey.pem");
        if (!File.Exists(publicKeyPath)) throw new FileNotFoundException("Der öffentliche Release-Schlüssel fehlt im Installationsordner.", publicKeyPath);
        var manifestBytes = File.ReadAllBytes(manifestPath);
        var signatureText = File.ReadAllText(signaturePath).Trim();
        var signature = Convert.FromBase64String(signatureText);
        using (var rsa = RSA.Create())
        {
            rsa.ImportFromPem(File.ReadAllText(publicKeyPath));
            if (!rsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new CryptographicException("Die RSA-PSS-Signatur ist ungültig. Der Update-Austausch wurde blockiert.");
        }
        var manifest = JsonSerializer.Deserialize<SignedManifest>(manifestBytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Das signierte Update-Manifest ist ungültig.");
        if (!Version.TryParse(manifest.Version, out _) || manifest.PackageSha256.Length != 64 || !manifest.PackageSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Versionsnummer oder SHA-256-Prüfsumme im signierten Manifest sind ungültig.");

        WaitForMainProcess(processId);
        using (var stream = File.OpenRead(packagePath))
        {
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(manifest.PackageSha256)))
                throw new CryptographicException("Die Paket-Prüfsumme stimmt im Update-Helfer nicht mit dem signierten Manifest überein.");
        }
        var archiveInfo = new FileInfo(packagePath);
        if (archiveInfo.Length > MaximumArchiveBytes) throw new InvalidDataException("Das Update-Paket ist zu groß.");

        var dataRoot = Environment.GetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(dataRoot)) dataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var localData = Path.Combine(Path.GetFullPath(dataRoot), "SaarOSS Mail", "updates");
        var staging = Path.Combine(localData, "stage-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(localData, "rollback", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(backup);
        var touched = new List<string>();

        try
        {
            ExtractSafely(packagePath, staging);
            var stagedExecutable = Path.Combine(staging, "SaarOSS.Mail.exe");
            if (!File.Exists(stagedExecutable)) throw new InvalidDataException("Das Update-Paket enthält keine SaarOSS.Mail.exe.");

            foreach (var source in Directory.EnumerateFiles(installRoot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(installRoot, source);
                if (relative.Equals("SaarOSS.Mail.Updater.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) continue;
                var destination = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, true);
            }

            foreach (var source in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(staging, source);
                if (relative.Equals("SaarOSS.Mail.Updater.exe", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = SafeCombine(installRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                touched.Add(destination);
                File.Copy(source, destination, true);
            }

            if (!File.Exists(mainExecutable)) throw new IOException("Die aktualisierte Programmdatei fehlt nach dem Austausch.");
            WriteLog($"Update erfolgreich eingespielt. Sicherung: {backup}");
            Process.Start(new ProcessStartInfo(mainExecutable) { UseShellExecute = true, WorkingDirectory = installRoot });
        }
        catch
        {
            foreach (var destination in touched.AsEnumerable().Reverse())
            {
                try
                {
                    var relative = Path.GetRelativePath(installRoot, destination);
                    var original = Path.Combine(backup, relative);
                    if (File.Exists(original)) File.Copy(original, destination, true);
                    else if (File.Exists(destination)) File.Delete(destination);
                }
                catch (Exception rollbackError) { WriteLog("Rollback-Fehler: " + rollbackError.Message); }
            }
            WriteLog("Update fehlgeschlagen. Vorherige Dateien wurden soweit möglich wiederhergestellt.");
            throw;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    private static void WaitForMainProcess(int processId)
    {
        if (processId == Environment.ProcessId) throw new InvalidOperationException("Der Update-Helfer kann nicht auf sich selbst warten.");
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(60_000)) throw new TimeoutException("SaarOSS Mail wurde nicht innerhalb von 60 Sekunden geschlossen. Das Update wurde nicht installiert.");
        }
        catch (ArgumentException) { /* Programmprozess wurde bereits beendet. */ }
    }

    private static void ExtractSafely(string archivePath, string staging)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count is 0 or > MaximumEntries) throw new InvalidDataException("Das Update-Paket enthält eine unzulässige Anzahl von Dateien.");
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000) throw new InvalidDataException("Symbolische Links sind in Update-Paketen nicht erlaubt.");
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(part => part == ".."))
                throw new InvalidDataException("Das Update-Paket enthält einen ungültigen Dateipfad.");
            expanded += entry.Length;
            if (expanded > MaximumExpandedBytes) throw new InvalidDataException("Das entpackte Update-Paket ist zu groß.");
            if (name.EndsWith('/')) continue;
            var destination = SafeCombine(staging, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    private static string SafeCombine(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Pfad verlässt den Zielordner.");
        return full;
    }

    private static void WriteLog(string message)
    {
        try
        {
            var dataRoot = Environment.GetEnvironmentVariable("SAAROSS_MAIL_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(dataRoot)) dataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var directory = Path.Combine(Path.GetFullPath(dataRoot), "SaarOSS Mail", "logs");
            Directory.CreateDirectory(directory);
            var timestamp = DateTimeOffset.Now;
            var oneLine = message.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            File.AppendAllText(Path.Combine(directory, "updater.log"), $"{timestamp:O}\t{oneLine}{Environment.NewLine}", new UTF8Encoding(false));

            // Auch der separate Helfer schreibt in das gemeinsame, von SaarOSS Mail
            // eingelesene Fehlerprotokoll. So erscheinen Updatefehler nach dem Neustart
            // im Fenster „Fehler & Updates“.
            var safe = Regex.Replace(oneLine, @"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", "[E-Mail-Adresse]", RegexOptions.IgnoreCase);
            safe = Regex.Replace(safe, @"(?i)(password|passwd|passwort|app[- ]?passwort|token|authorization)\s*[:=]\s*[^\s,;]+", "$1=[geschwärzt]");
            if (safe.Length > 1200) safe = safe[..1200] + " …";
            var isError = oneLine.StartsWith("FEHLER", StringComparison.OrdinalIgnoreCase) ||
                          oneLine.Contains("fehlgeschlagen", StringComparison.OrdinalIgnoreCase) ||
                          oneLine.Contains("Rollback-Fehler", StringComparison.OrdinalIgnoreCase);
            var level = isError ? "FEHLER" : "INFO";
            var sharedLine = string.Join('\t', timestamp.ToString("O"), level, "Update-Helfer", safe) + Environment.NewLine;
            File.AppendAllText(Path.Combine(directory, "saaross-mail.log"), sharedLine, new UTF8Encoding(false));
        }
        catch { }
    }
}
