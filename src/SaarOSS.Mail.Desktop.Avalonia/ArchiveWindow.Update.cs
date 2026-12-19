// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Platform;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private async Task CheckLocalUpdateAsync()
    {
        const string title = "Lokale Aktualisierung";
        var keyFile = Path.Combine(AppContext.BaseDirectory, "Avalonia-UpdatePublicKey.pem");
        if (!OperatingSystem.IsWindows() || !File.Exists(keyFile))
        {
            var reason = OperatingSystem.IsWindows() ? "Für diese Testausgabe wurde kein öffentlicher Updateschlüssel ausgeliefert." :
                "Verwende unter Linux das geprüfte Paket für deine Installation.";
            await ComposeMessageAsync(this, title, $"Installiert ist {Program.Version}. {reason}");
            return;
        }
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new() { Title = "Signierte lokale Updatebeschreibung wählen",
                FileTypeFilter = [new("Updatebeschreibung") { Patterns = ["*.json"] }] });
            if (files.SingleOrDefault()?.TryGetLocalPath() is not { } path) return;
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(directory)!).DriveType != DriveType.Fixed)
                throw new InvalidDataException("Wähle Dateien auf einem lokalen Festlaufwerk.");
            for (var item = new DirectoryInfo(directory); item is not null; item = item.Parent)
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Umgeleitete Updateordner sind gesperrt.");
            void CheckFile(string file)
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Umgeleitete Updatedateien sind gesperrt.");
            }
            CheckFile(path);
            CheckFile(path + ".sig");
            var key = await File.ReadAllTextAsync(keyFile);
            var update = await Task.Run(() => LocalAvaloniaUpdate.Inspect(path, key, Program.Version));
            CheckFile(Path.Combine(directory, $"SaarOSS-Mail-{update.Version}-Avalonia-Setup.exe"));
            using var installer = await Task.Run(() => LocalAvaloniaUpdate.OpenVerifiedInstaller(directory, update));
            if (!await ComposeConfirmAsync(this, title, $"Installiert: {Program.Version}\nVerfügbar: {update.Version}\n\n{update.Changes}\n\nDer geprüfte Installationsassistent wird geöffnet. SaarOSS Mail wird beendet.", "Installer öffnen")) return;
            var stage = Path.Combine(_profile.Cache, "aktualisierungen", Guid.NewGuid().ToString("N"));
            DesktopProfile.EnsurePrivateDirectory(stage);
            var target = Path.Combine(stage, Path.GetFileName(installer.Name));
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                installer.Position = 0;
                await installer.CopyToAsync(output);
            }
            using var checkedCopy = await Task.Run(() => LocalAvaloniaUpdate.OpenVerifiedInstaller(stage, update));
            Process.Start(new ProcessStartInfo(checkedCopy.Name) { UseShellExecute = false, WorkingDirectory = stage })?.Dispose();
            Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException or ArgumentException or System.ComponentModel.Win32Exception or InvalidDataException)
        {
            await ComposeMessageAsync(this, title, error is InvalidDataException ? error.Message :
                "Die lokalen Updatedateien konnten nicht geprüft oder der Installer konnte nicht gestartet werden.");
        }
    }
}
