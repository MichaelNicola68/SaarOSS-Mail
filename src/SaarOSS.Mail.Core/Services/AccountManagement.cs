// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Net.Mail;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public static class AccountManagement
{
    public const int Limit = 100;
    public static readonly int[] RefreshChoices = [-1, 0, 1, 5, 10, 15, 30, 60];
    public static readonly IReadOnlyDictionary<string, string> Colors = new Dictionary<string, string>
    {
        [""] = "Standard", ["#1769AA"] = "Blau", ["#267451"] = "Grün",
        ["#7A437E"] = "Violett", ["#96501B"] = "Orange", ["#AA3947"] = "Rot"
    };

    public static string Address(string value)
    {
        value = value.Trim();
        if (value.Length > 254 || !MailAddress.TryCreate(value, out var address) ||
            address.Address != value || address.User.Length == 0)
            throw new InvalidDataException("Gib eine vollständige E-Mail-Adresse ohne Anzeigenamen ein.");
        return address.User + "@" + Host(address.Host);
    }

    public static string Host(string value)
    {
        value = value.Trim().TrimEnd('.');
        if (value.Length == 0 || value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidDataException("Gib einen gültigen Servernamen ohne URL oder Port ein.");
        string host;
        try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value).ToLowerInvariant(); }
        catch (ArgumentException) { throw new InvalidDataException("Der Server- oder Domainname ist ungültig."); }
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.') || host.Length > 253)
            throw new InvalidDataException("Gib einen vollständigen DNS-Servernamen ein.");
        return host;
    }

    public static void Validate(AccountConfig account)
    {
        if (string.IsNullOrWhiteSpace(account.DisplayName) || account.DisplayName.Length > 120 || account.DisplayName.Any(char.IsControl))
            throw new InvalidDataException("Gib einen Anzeigenamen mit höchstens 120 Zeichen ein.");
        account.Email = Address(account.Email);
        account.ImapHost = Host(account.ImapHost);
        account.SmtpHost = Host(account.SmtpHost);
        if (account.ImapPort is < 1 or > 65535 || account.SmtpPort is < 1 or > 65535 ||
            !Enum.IsDefined(account.ImapSecurity) || !Enum.IsDefined(account.SmtpSecurity) ||
            !Enum.IsDefined(account.Authentication) || !RefreshChoices.Contains(account.RefreshMinutes) ||
            !Colors.ContainsKey(account.Color ?? "") ||
            !ValidLogin(account.ImapLogin) || !ValidLogin(account.SmtpLogin))
            throw new InvalidDataException("Prüfe Ports, Verschlüsselung, Anmeldung, Kontenfarbe und Abrufintervall.");
        if (account.Authentication == AccountAuthentication.OAuth)
            _ = OAuthRegistration.For(account);
    }

    private static bool ValidLogin(string value) => value is not null && value.Length <= 254 &&
        !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    public static bool Duplicate(AccountConfig candidate, IEnumerable<AccountConfig> accounts) =>
        accounts.Any(item => item.Id != candidate.Id && item.Email.Equals(candidate.Email, StringComparison.OrdinalIgnoreCase));

    public static bool SameLogin(AccountConfig first, AccountConfig second) =>
        StringComparer.OrdinalIgnoreCase.Equals(first.Email, second.Email) &&
        StringComparer.OrdinalIgnoreCase.Equals(first.ImapHost, second.ImapHost) &&
        StringComparer.OrdinalIgnoreCase.Equals(first.SmtpHost, second.SmtpHost) &&
        first.ImapPort == second.ImapPort && first.SmtpPort == second.SmtpPort &&
        first.ImapSecurity == second.ImapSecurity && first.SmtpSecurity == second.SmtpSecurity &&
        first.Authentication == second.Authentication && first.ImapLogin == second.ImapLogin &&
        first.SmtpLogin == second.SmtpLogin && first.OAuthClientId == second.OAuthClientId && first.Provider == second.Provider;

    public static AccountConfig? DefaultSender(IEnumerable<AccountConfig> accounts) =>
        accounts.FirstOrDefault(account => !account.Paused && account.DefaultSender);

    public static int RefreshPeriod(AccountConfig account, int global) =>
        account.Paused ? 0 : account.RefreshMinutes < 0 ? global : account.RefreshMinutes;

    public static bool Due(AccountConfig account, int global, DateTimeOffset previousAttempt, DateTimeOffset now)
    {
        var minutes = RefreshPeriod(account, global);
        return minutes > 0 && now - previousAttempt >= TimeSpan.FromMinutes(minutes);
    }

    public static AccountConfig Portable(AccountConfig account)
    {
        var copy = account.Copy();
        copy.CredentialRevision = "";
        return copy;
    }
}

