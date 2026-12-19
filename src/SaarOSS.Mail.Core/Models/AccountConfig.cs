// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only
// This program is distributed under the GNU GPL version 3. See the repository LICENSE file.

namespace SaarOSS.Mail.Models;

public enum AccountAuthentication { Password, AppPassword, OAuth }
public enum MailEncryption { Tls, StartTls }

public sealed class AccountConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Provider { get; set; } = "Andere";
    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public MailEncryption ImapSecurity { get; set; } = MailEncryption.Tls;
    public MailEncryption SmtpSecurity { get; set; } = MailEncryption.StartTls;
    public AccountAuthentication Authentication { get; set; }
    public string ImapLogin { get; set; } = "";
    public string SmtpLogin { get; set; } = "";
    public string OAuthClientId { get; set; } = "";
    public string CredentialRevision { get; set; } = "";
    public string Color { get; set; } = "";
    public bool Paused { get; set; }
    public bool DefaultSender { get; set; }
    public int RefreshMinutes { get; set; } = -1;
    public bool NotifyOnNewMail { get; set; } = true;

    public AccountConfig Copy() => (AccountConfig)MemberwiseClone();
}
