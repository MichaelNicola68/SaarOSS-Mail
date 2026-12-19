// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Services;

public static class OfflineNetwork
{
    private static volatile bool _offline;
    public static bool IsOffline => _offline;
    public static void SetOffline(bool value) => _offline = value;

    public static void RequireOnline()
    {
        if (_offline) throw new InvalidOperationException("SaarOSS Mail ist manuell offline. Wechsle für diesen Vorgang in den Online-Modus.");
    }
}
