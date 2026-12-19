// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Platform;
using Windows.Security.Credentials.UI;

namespace SaarOSS.Mail.Services;

public sealed class WindowsHelloVerification : IUserVerification
{
    public async Task<bool> IsAvailableAsync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return false;
        try { return await UserConsentVerifier.CheckAvailabilityAsync() == UserConsentVerifierAvailability.Available; }
        catch (Exception) { return false; }
    }

    public async Task<bool> VerifyAsync(nint ownerWindow, string message)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || ownerWindow == 0) return false;
        try
        {
            return await UserConsentVerifierInterop.RequestVerificationForWindowAsync(ownerWindow, message)
                == UserConsentVerificationResult.Verified;
        }
        catch (Exception) { return false; }
    }
}
