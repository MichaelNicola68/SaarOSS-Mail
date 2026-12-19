// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text.Json;

namespace SaarOSS.Mail.Services;

public sealed class MailPreferencesStore
{
    private readonly string _directory = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
    private readonly SemaphoreSlim _write = new(1, 1);
    private string FilePath => Path.Combine(_directory, "preferences.json");

    public async Task<MailPreferences> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            await using var stream = File.OpenRead(FilePath);
            var result = await JsonSerializer.DeserializeAsync<MailPreferences>(stream, cancellationToken: cancellationToken) ?? new();
            return result with { OfflineStorage = (result.OfflineStorage ?? new()).Normalize(), SmartFolders = (result.SmartFolders ?? []).Where(item => item is not null && item.IsValid())
                .DistinctBy(item => item.Id).Take(SmartFolderDefinition.Limit).ToArray() };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return new(); }
    }

    public async Task SaveAsync(MailPreferences preferences, CancellationToken cancellationToken = default)
    {
        await _write.WaitAsync(cancellationToken);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(preferences), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, FilePath, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _write.Release(); }
        }
    }
}

