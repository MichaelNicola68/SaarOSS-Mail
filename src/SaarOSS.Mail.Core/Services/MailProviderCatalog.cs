// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record MailProvider(string Name, string[] Domains, string Imap, string Smtp, int SmtpPort,
    MailEncryption SmtpTls, AccountAuthentication Authentication, string Source)
{
    public void Apply(AccountConfig account)
    {
        account.Provider = Name;
        account.ImapHost = Imap;
        account.ImapPort = 993;
        account.ImapSecurity = MailEncryption.Tls;
        account.SmtpHost = Smtp;
        account.SmtpPort = SmtpPort;
        account.SmtpSecurity = SmtpTls;
        account.Authentication = Authentication;
        var separator = account.Email.LastIndexOf('@');
        account.ImapLogin = Name == "iCloud Mail" && separator > 0 ? account.Email[..separator] : "";
        account.SmtpLogin = "";
    }
}

public static class MailProviderCatalog
{
    public const string DataVersion = "2026-12-09";
    private const MailEncryption StartTls = MailEncryption.StartTls;
    private const MailEncryption Tls = MailEncryption.Tls;
    private const AccountAuthentication Password = AccountAuthentication.Password;
    private const AccountAuthentication AppPassword = AccountAuthentication.AppPassword;
    private const AccountAuthentication OAuth = AccountAuthentication.OAuth;
    public static IReadOnlyList<MailProvider> Providers { get; } =
    [
        new("WEB.DE", ["web.de"], "imap.web.de", "smtp.web.de", 587, StartTls, AppPassword, "https://hilfe.web.de/pop-imap/imap/imap-serverdaten.html"),
        new("GMX", ["gmx.de", "gmx.net", "gmx.at", "gmx.ch"], "imap.gmx.net", "mail.gmx.net", 587, StartTls, AppPassword, "https://hilfe.gmx.net/pop-imap/imap/imap-serverdaten.html"),
        new("GMX International", ["gmx.com"], "imap.gmx.com", "mail.gmx.com", 587, StartTls, Password, "https://support.gmx.com/pop-imap/imap/server.html"),
        new("Gmail", ["gmail.com", "googlemail.com"], "imap.gmail.com", "smtp.gmail.com", 587, StartTls, AppPassword, "https://support.google.com/mail/answer/7126229"),
        new("Outlook.com", ["outlook.com", "outlook.de", "hotmail.com", "hotmail.de", "live.com", "live.de", "msn.com"], "outlook.office365.com", "smtp-mail.outlook.com", 587, StartTls, OAuth, "https://support.microsoft.com/en-us/outlook/pop-imap-and-smtp-settings-for-outlook-com"),
        new("Microsoft 365", [], "outlook.office365.com", "smtp.office365.com", 587, StartTls, OAuth, "https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/pop3-and-imap4/pop3-and-imap4"),
        new("Yahoo Mail", ["yahoo.com", "yahoo.de", "ymail.com"], "imap.mail.yahoo.com", "smtp.mail.yahoo.com", 465, Tls, AppPassword, "https://de.hilfe.yahoo.com/kb/mail-app-for-ios/Sonstige-Ger%C3%A4te-sln3697.html"),
        new("iCloud Mail", ["icloud.com", "me.com", "mac.com"], "imap.mail.me.com", "smtp.mail.me.com", 587, StartTls, AppPassword, "https://support.apple.com/de-de/102525"),
        new("IONOS", [], "imap.ionos.de", "smtp.ionos.de", 465, Tls, Password, "https://www.ionos.de/hilfe/e-mail/allgemeine-themen/serverinformationen-fuer-imap-pop3-und-smtp/"),
        new("STRATO", [], "imap.strato.de", "smtp.strato.de", 465, Tls, Password, "https://strato.de/faq/files/de/E-Mail_Schnellstart.pdf")
    ];

    public static MailProvider? Detect(string email) => Providers.FirstOrDefault(profile =>
        profile.Domains.Contains(AccountManagement.Address(email).Split('@')[^1], StringComparer.OrdinalIgnoreCase));
}

