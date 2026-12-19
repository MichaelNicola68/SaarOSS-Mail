// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Xml;
using System.Xml.Linq;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record DiscoveredMailServer(string Host, int Port, MailEncryption Security, string Login);
public sealed record DiscoveredMailSettings(DiscoveredMailServer Imap, DiscoveredMailServer Smtp);

public static class AccountDiscovery
{
    private const int MaximumSize = 64 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        CheckCertificateRevocationList = true
    }) { Timeout = TimeSpan.FromSeconds(12) };

    public static Uri[] Addresses(string email)
    {
        var domain = AccountManagement.Address(email).Split('@')[^1];
        return [new($"https://autoconfig.{domain}/mail/config-v1.1.xml"),
            new($"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml")];
    }

    public static async Task<DiscoveredMailSettings?> LookupAsync(string email, CancellationToken token)
    {
        foreach (var address in Addresses(email))
        {
            OfflineNetwork.RequireOnline();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                using var response = await Http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new InvalidDataException("Der Ermittlungsserver hat eine Weiterleitung angeboten. Gib die Server manuell an.");
                if (!response.IsSuccessStatusCode) continue;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream();
                var block = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(block, timeout.Token)) > 0)
                {
                    if (buffer.Length + read > MaximumSize) throw new InvalidDataException("Die Ermittlungsantwort ist zu groß.");
                    buffer.Write(block, 0, read);
                }
                buffer.Position = 0;
                var result = Parse(buffer, email);
                if (result is not null) return result;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    public static DiscoveredMailSettings? Parse(Stream input, string email)
    {
        var normalized = AccountManagement.Address(email);
        var domain = normalized.Split('@')[^1];
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumSize
        });
        XDocument data;
        try { data = XDocument.Load(reader); }
        catch (XmlException) { throw new InvalidDataException("Der Ermittlungsserver lieferte keine zulässige Konfiguration."); }
        if (data.Root?.Name != "clientConfig" || (string?)data.Root.Attribute("version") != "1.1")
            return null;
        var provider = data.Root.Elements("emailProvider").Where(item => item.Elements("domain")
            .Any(name => name.Value.Trim().Equals(domain, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (provider.Length != 1) return null;
        var imap = Read(provider[0].Elements("incomingServer"), "imap");
        var smtp = Read(provider[0].Elements("outgoingServer"), "smtp");
        return imap is null || smtp is null ? null : new(imap, smtp);

        DiscoveredMailServer? Read(IEnumerable<XElement> servers, string type)
        {
            var candidates = new List<DiscoveredMailServer>();
            foreach (var element in servers.Where(item => (string?)item.Attribute("type") == type))
            {
                string? Value(string name)
                {
                    var fields = element.Elements(name).ToArray();
                    return fields.Length == 1 ? fields[0].Value.Trim() : null;
                }
                var socket = Value("socketType");
                if (socket is not ("SSL" or "STARTTLS") || !int.TryParse(Value("port"), out var port) ||
                    port is < 1 or > 65535 ||
                    !element.Elements("authentication").Any(method => method.Value.Trim() == "password-cleartext")) continue;
                string host;
                try { host = AccountManagement.Host((Value("hostname") ?? "").Replace("%EMAILDOMAIN%", domain)); }
                catch (InvalidDataException) { continue; }
                if (host != domain && !host.EndsWith("." + domain, StringComparison.Ordinal)) continue;
                var login = Value("username") switch
                {
                    "%EMAILADDRESS%" => normalized,
                    "%EMAILLOCALPART%" => normalized[..normalized.LastIndexOf('@')],
                    _ => null
                };
                if (login is not null) candidates.Add(new(host, port, socket == "SSL" ? MailEncryption.Tls : MailEncryption.StartTls, login));
            }
            // Only choose automatically if the best configured mode leads to one unambiguous server.
            var implicitTls = candidates.Where(server => server.Security == MailEncryption.Tls).Distinct().ToArray();
            var preferred = implicitTls.Length > 0 ? implicitTls : candidates.Distinct().ToArray();
            return preferred.Length == 1 ? preferred[0] : null;
        }
    }
}

