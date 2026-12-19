// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;

namespace SaarOSS.Mail.Services;

public sealed record CleanupItem(string RelativePath, long Bytes, DateTime LastWriteUtc);

public sealed class ProfileCleanup(string profile)
{
    private static readonly string[] KnownTemps = ["accounts.json.tmp", "preferences.json.tmp", "ui-settings.json.tmp", "navigation-state.json.tmp",
        Path.Combine("updates", "update-settings.json.tmp"), Path.Combine("logs", "saaross-mail.log.old")];

    public CleanupItem[] Inspect()
    {
        var paths = KnownTemps.ToList();
        if (PrivacyInventory.InspectPath(profile, directory: true) != PrivacyPresence.Present) return [];
        foreach (var file in Directory.EnumerateFiles(profile, "compose.dat.*.tmp").Take(128))
        {
            var name = Path.GetFileName(file);
            if (name.Length == 48 && Guid.TryParseExact(name[12..^4], "N", out _)) paths.Add(name);
        }
        return paths.Select(ReadCandidate).OfType<CleanupItem>().ToArray();
    }

    private CleanupItem? ReadCandidate(string relative)
    {
        var path = Path.Combine(profile, relative);
        if (PrivacyInventory.InspectPath(path, directory: false) != PrivacyPresence.Present) return null;
        var info = new FileInfo(path);
        return info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1) ? new(relative, info.Length, info.LastWriteTimeUtc) : null;
    }

    public (int Moved, int Skipped) SetAside(IEnumerable<CleanupItem> selected)
    {
        var allowed = Inspect().ToHashSet();
        var folder = Path.Combine(profile, "bereinigung-ablage");
        if (PrivacyInventory.InspectPath(folder, directory: true) == PrivacyPresence.Unchecked)
            throw new IOException("Der Ablageordner kann nicht sicher verwendet werden.");
        Directory.CreateDirectory(folder);
        var moved = 0;
        var skipped = 0;
        foreach (var item in selected.Distinct())
        {
            if (!allowed.Contains(item) || ReadCandidate(item.RelativePath) != item) { skipped++; continue; }
            try
            {
                var target = Path.Combine(folder, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(item.RelativePath));
                File.Move(Path.Combine(profile, item.RelativePath), target, overwrite: false);
                moved++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { skipped++; }
        }
        return (moved, skipped);
    }
}
