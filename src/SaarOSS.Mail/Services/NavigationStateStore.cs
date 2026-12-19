// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;

namespace SaarOSS.Mail.Services;

public sealed class NavigationStateStore
{
    private readonly string _directory = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
    private string FilePath => Path.Combine(_directory, "navigation-state.json");

    public async Task<HashSet<string>> LoadExpandedAccountsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(FilePath)) return new HashSet<string>(StringComparer.Ordinal);
            await using var stream = File.OpenRead(FilePath);
            var ids = await JsonSerializer.DeserializeAsync<List<string>>(stream, cancellationToken: cancellationToken);
            return new HashSet<string>(ids ?? [], StringComparer.Ordinal);
        }
        catch { return new HashSet<string>(StringComparer.Ordinal); }
    }

    public async Task SaveExpandedAccountsAsync(IEnumerable<string> accountIds, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_directory);
        var temp = FilePath + ".tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, accountIds.Distinct(StringComparer.Ordinal).ToList(),
                new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temp, FilePath, true);
    }
}
