// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal static class AccountSetupPolicy
{
    internal static AccountConfig Defaults(MailProvider? provider, string email)
    {
        var account = new AccountConfig { Email = email };
        if (provider is null) return account;
        provider.Apply(account);
        if (string.IsNullOrEmpty(account.ImapLogin)) account.ImapLogin = email;
        if (string.IsNullOrEmpty(account.SmtpLogin)) account.SmtpLogin = email;
        return account;
    }

    internal static bool SameImapLogin(AccountConfig first, AccountConfig second) =>
        first.Id == second.Id && StringComparer.OrdinalIgnoreCase.Equals(first.Email, second.Email) &&
        StringComparer.OrdinalIgnoreCase.Equals(first.ImapHost, second.ImapHost) &&
        first.ImapPort == second.ImapPort && first.ImapSecurity == second.ImapSecurity &&
        first.ImapLogin == second.ImapLogin && first.Authentication == second.Authentication &&
        first.Provider == second.Provider && first.OAuthClientId == second.OAuthClientId;

    internal static string? AppPasswordHelp(MailProvider? provider) => provider?.Name switch
    {
        "WEB.DE" => "https://hilfe.web.de/account/logindaten/app-passwort.html",
        "GMX" => "https://hilfe.gmx.net/account/logindaten/app-passwort.html",
        _ => null
    };

    internal static (int Port, MailEncryption Encryption)? Alternative(MailProvider? provider, AccountConfig account,
        bool smtp, ConnectionCheck result)
    {
        if (provider is null || result.Dns != true || result.Certificate is not null ||
            result.CertificateDetails is not null || result.Tls == true || result.Authenticated is not null ||
            (result.Reached != false && !result.ProtocolUnsupported)) return null;

        var host = smtp ? account.SmtpHost : account.ImapHost;
        var port = smtp ? account.SmtpPort : account.ImapPort;
        var encryption = smtp ? account.SmtpSecurity : account.ImapSecurity;
        if (!StringComparer.Ordinal.Equals(host, smtp ? provider.Smtp : provider.Imap)) return null;

        return (provider.Name, smtp, port, encryption) switch
        {
            ("WEB.DE" or "GMX" or "GMX International", true, 587, MailEncryption.StartTls) => (465, MailEncryption.Tls),
            (_, false, _, _) => DocumentedImapAlternative(provider, account),
            ("IONOS", true, 465, MailEncryption.Tls) => (587, MailEncryption.StartTls),
            _ => null
        };
    }

    internal static (int Port, MailEncryption Encryption)? DocumentedImapAlternative(MailProvider? provider, AccountConfig account) =>
        provider is { Name: "WEB.DE" or "GMX" or "GMX International" } &&
        string.Equals(provider.Imap, account.ImapHost.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase) &&
        account.ImapPort == 993 && account.ImapSecurity == MailEncryption.Tls
            ? (143, MailEncryption.StartTls) : null;

    internal static void RequireSecureImapPort(AccountConfig account)
    {
        if (account.ImapPort == 143 && account.ImapSecurity != MailEncryption.StartTls)
            throw new InvalidDataException("IMAP auf Port 143 erfordert die Einstellung „STARTTLS erforderlich“.");
    }
}
