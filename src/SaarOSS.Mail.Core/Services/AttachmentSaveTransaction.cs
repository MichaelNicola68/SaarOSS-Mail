// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

using System.IO;

/// <summary>Writes to a same-directory temporary file and atomically installs only a completed result.</summary>
public static class AttachmentSaveTransaction
{
    public static async Task<T> WriteAsync<T>(string destinationPath, Func<Stream, CancellationToken, Task<T>> writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var fullDestination = Path.GetFullPath(destinationPath);
        if (File.Exists(fullDestination)) throw new IOException("Die Zieldatei ist bereits vorhanden. Sie wird nicht überschrieben.");
        var directory = Path.GetDirectoryName(fullDestination) ?? throw new InvalidDataException("Der Speicherort ist ungültig.");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("Der Speicherordner ist nicht verfügbar.");
        var temporaryPath = Path.Combine(directory, ".saaross-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            T result;
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                try { File.SetAttributes(temporaryPath, FileAttributes.Hidden); } catch { }
                result = await writer(stream, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullDestination, overwrite: false);
            return result;
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
    }
}
