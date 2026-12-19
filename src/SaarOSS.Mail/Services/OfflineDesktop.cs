// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail.Services;

internal static class OfflineDesktop
{
    internal static readonly OfflineMailStore Store = new(Path.Combine(AppDataDirectory.Root, "SaarOSS Mail", "offline"), PlatformServices.Protection);
    internal static readonly OfflineSynchronizer Synchronizer = new(Store);

    internal static void Open(Window owner, OfflineFolder? scope = null, bool cleanup = false)
    {
        if (System.Windows.Application.Current.MainWindow is MainWindow { IsProgramLocked: false } main)
            main.OpenOfflineCenter(owner, scope, cleanup);
    }

    internal static string FormatBytes(long bytes) => bytes >= OfflineLimits.GiB
        ? $"{bytes / (double)OfflineLimits.GiB:N2} GiB" : bytes >= 1024 * 1024
            ? $"{bytes / (1024d * 1024d):N2} MiB" : $"{bytes:N0} Byte";
}
