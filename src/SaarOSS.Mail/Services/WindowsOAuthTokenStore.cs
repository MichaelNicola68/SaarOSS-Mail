// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

internal sealed class SystemOAuthBrowser : IOAuthBrowser
{
    public void Open(Uri address)
    {
        if (address.Scheme != "https" || address.Host != "login.microsoftonline.com" || !address.IsDefaultPort ||
            address.UserInfo.Length != 0 || !address.AbsolutePath.EndsWith("/oauth2/v2.0/authorize", StringComparison.Ordinal))
            throw new OAuthMailException("Die Browseradresse für die Anmeldung ist nicht zulässig.");
        using var process = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
    }
}

internal sealed class WindowsOAuthTokenStore(ILocalDataProtector protector) : ProtectedOAuthTokenStore(protector,
    Path.Combine(AppDataDirectory.Root, "SaarOSS Mail", "private-oauth"));
