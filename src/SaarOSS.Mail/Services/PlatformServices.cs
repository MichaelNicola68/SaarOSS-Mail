// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

internal static class PlatformServices
{
    public static ICredentialStore Credentials { get; } = new WindowsCredentialStore();
    public static ILocalDataProtector Protection { get; } = new WindowsDraftProtection();
    public static AddressBookAccess AddressBook { get; } = new(new(PrivacyInventory.ProfileDirectory, Protection));
    public static IOAuthTokenStore OAuthTokens { get; } = new WindowsOAuthTokenStore(Protection);
    public static OAuthMailClient OAuth { get; } = new(new SystemOAuthBrowser(), OAuthTokens);
}
