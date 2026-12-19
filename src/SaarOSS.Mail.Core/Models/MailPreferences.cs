// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record MailPreferences(int AutoRefreshMinutes = 0, bool MarkReadAfterDisplay = false)
{
    public FavoriteFolderReference[] FavoriteFolders { get; init; } = [];
    public int IdleLockMinutes { get; init; }
    public SmartFolderDefinition[] SmartFolders { get; init; } = [];
    public bool ShowSmartFolders { get; init; } = true;
    public bool SmartFoldersExpanded { get; init; } = true;
    public bool AccountsExpanded { get; init; } = true;
    public bool FavoritesExpanded { get; init; } = true;
    public bool ManuallyOffline { get; init; }
    public OfflineLimits OfflineStorage { get; init; } = new();
}
