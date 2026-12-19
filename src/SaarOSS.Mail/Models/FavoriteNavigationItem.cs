// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
namespace SaarOSS.Mail.Models;

public sealed record FavoriteNavigationItem(AccountNavigationItem Account, string FolderPath)
{
    public string FolderName => FolderPath;
    public string AccountName => Account.DisplayName;
    public string UnreadCountLabel => Account.Folders.FirstOrDefault(folder =>
        folder.Path.Equals(FolderPath, StringComparison.OrdinalIgnoreCase))?.UnreadCountLabel ?? "";
}
