// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

internal static class DesktopAttachmentSave
{
    internal static string CheckedNewPath(string path)
    {
        path = ContactTransferFiles.CheckedLocalPath(path);
        var leaf = Path.GetFileName(path);
        if (leaf != AttachmentSafetyAnalyzer.SanitizeFileName(leaf) || File.Exists(path) || Directory.Exists(path))
            throw new InvalidDataException("Wähle einen gültigen neuen Dateinamen. Vorhandene Dateien werden nicht überschrieben.");
        return path;
    }

    internal static Task SaveAsync(string path, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        path = CheckedNewPath(path);
        if (!AttachmentSafetyAnalyzer.IsSizeWithinLimit(data.Length)) throw new InvalidDataException("Die Datei überschreitet 20 MiB.");
        return AttachmentSaveTransaction.WriteAsync(path, async (stream, cancellation) =>
        {
            await stream.WriteAsync(data, cancellation);
            if (OperatingSystem.IsWindows())
            {
                var pending = ((FileStream)stream).Name;
                await File.WriteAllTextAsync(pending + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", cancellation);
                File.SetAttributes(pending, File.GetAttributes(pending) & ~FileAttributes.Hidden);
            }
            return true;
        }, token);
    }

    internal static async Task SaveProtectedExportAsync(string path, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        path = CheckedNewPath(path);
        if (!AttachmentSafetyAnalyzer.IsSizeWithinLimit(data.Length)) throw new InvalidDataException("Die Datei überschreitet 20 MiB.");
        token.ThrowIfCancellationRequested();
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var output = new FileStream(path, options);
        try
        {
            await output.WriteAsync(data, token);
            if (OperatingSystem.IsWindows())
                await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token);
            await output.FlushAsync(token);
            output.Flush(flushToDisk: true);
        }
        catch
        {
            output.Dispose();
            File.Delete(path);
            throw;
        }
    }
}
