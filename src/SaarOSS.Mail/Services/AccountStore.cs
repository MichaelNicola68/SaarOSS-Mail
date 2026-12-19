// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Text.Json;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed class AccountStore
{
    private readonly string _directory = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
    private readonly SemaphoreSlim _write = new(1, 1);
    private const string Accounts = "accounts.json", FetchTimes = "account-fetch-times.json";

    public async Task<List<AccountConfig>> LoadAsync(CancellationToken cancellationToken = default) =>
        await LoadAsync<List<AccountConfig>>(Accounts, cancellationToken) ?? [];

    public Task SaveAsync(IEnumerable<AccountConfig> accounts, CancellationToken cancellationToken = default) =>
        SaveAsync(Accounts, accounts.ToArray(), cancellationToken);

    public async Task<Dictionary<string, DateTimeOffset>> LoadFetchTimesAsync() =>
        await LoadAsync<Dictionary<string, DateTimeOffset>>(FetchTimes, CancellationToken.None) ?? [];

    public Task SaveFetchTimesAsync(Dictionary<string, DateTimeOffset> times) => SaveAsync(FetchTimes, times, CancellationToken.None);

    private async Task<T?> LoadAsync<T>(string name, CancellationToken token)
    {
        var path = Path.Combine(_directory, name);
        if (!File.Exists(path)) return default;
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: token);
    }

    private async Task SaveAsync<T>(string name, T snapshot, CancellationToken cancellationToken)
    {
        await _write.WaitAsync(cancellationToken);
        var path = Path.Combine(_directory, name);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            await using (var stream = File.Create(temporary))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            finally { _write.Release(); }
        }
    }
}

