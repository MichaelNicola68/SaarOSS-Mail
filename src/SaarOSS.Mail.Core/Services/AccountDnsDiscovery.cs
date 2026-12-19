// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using DnsClient;
using DnsClient.Protocol;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public sealed record MailServiceRecord(string Host, int Port, int Priority);

public static class AccountDnsDiscovery
{
    private static readonly LookupClient Resolver = new(new LookupClientOptions
    {
        Retries = 0, Timeout = TimeSpan.FromSeconds(4), UseCache = false
    });

    public static async Task<DiscoveredMailSettings?> LookupAsync(string email, CancellationToken token)
    {
        var address = AccountManagement.Address(email);
        var domain = address.Split('@')[^1];
        var imap = LookupProtocolAsync("_imaps._tcp", "_imap._tcp");
        var smtp = LookupProtocolAsync("_submissions._tcp", "_submission._tcp");
        await Task.WhenAll(imap, smtp);
        return imap.Result is { } incoming && smtp.Result is { } outgoing ? new(incoming, outgoing) : null;

        async Task<DiscoveredMailServer?> LookupProtocolAsync(string encrypted, string upgrade)
        {
            foreach (var (service, mode) in new[] { (encrypted, MailEncryption.Tls), (upgrade, MailEncryption.StartTls) })
            {
                OfflineNetwork.RequireOnline();
                var name = service + "." + domain + ".";
                IDnsQueryResponse answer;
                try { answer = await Resolver.QueryAsync(name, QueryType.SRV, cancellationToken: token); }
                catch (DnsResponseException) { return null; }
                var records = answer.Answers.SrvRecords().Where(record => record.DomainName.Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(record => new MailServiceRecord(record.Target.Value, record.Port, record.Priority)).ToArray();
                if (records.Length > 0) return Select(address, records, mode);
            }
            return null;
        }
    }

    public static DiscoveredMailServer? Select(string email, IReadOnlyList<MailServiceRecord> records, MailEncryption mode)
    {
        if (records.Count == 0) return null;
        var address = AccountManagement.Address(email);
        var domain = address.Split('@')[^1];
        var priority = records.Min(record => record.Priority);
        var best = records.Where(record => record.Priority == priority).Distinct().ToArray();
        if (best.Length != 1 || best[0].Port is < 1 or > 65535) return null;
        // The resolver supplies routing hints, not authenticated delegation. External targets need manual review.
        string host;
        try { host = AccountManagement.Host(best[0].Host); }
        catch (InvalidDataException) { return null; }
        return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal)
            ? new(host, best[0].Port, mode, address) : null;
    }
}

