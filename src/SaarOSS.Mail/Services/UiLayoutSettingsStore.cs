// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed class UiLayoutSettingsStore
{
    private readonly string _directory = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
    private static readonly SemaphoreSlim FileAccessLock = new(1, 1);
    private string FilePath => Path.Combine(_directory, "ui-settings.json");

    public async Task<UiLayoutSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await FileAccessLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(FilePath)) return new UiLayoutSettings();
            await using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return (await JsonSerializer.DeserializeAsync<UiLayoutSettings>(stream, cancellationToken: cancellationToken)
                ?? new UiLayoutSettings()).Normalize();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return new UiLayoutSettings(); }
        finally { FileAccessLock.Release(); }
    }

    public async Task SaveAsync(UiLayoutSettings settings, CancellationToken cancellationToken = default)
    {
        await FileAccessLock.WaitAsync(cancellationToken);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, settings.Normalize(), new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, FilePath, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { FileAccessLock.Release(); }
        }
    }
}
