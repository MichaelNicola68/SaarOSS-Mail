// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Services;

public sealed record OAuthRegistration(string ClientId, string Authority)
{
    public const string CallbackPath = "/saaross-oauth";
    internal const string Scopes = "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access";

    public static OAuthRegistration For(AccountConfig account)
    {
        var authority = account.Provider switch { "Outlook.com" => "consumers", "Microsoft 365" => "organizations", _ => "" };
        var profile = MailProviderCatalog.Providers.FirstOrDefault(item => item.Name == account.Provider);
        if (authority.Length == 0 || profile is null)
            throw new OAuthMailException("OAuth 2.0 ist für diesen Anbieter in SaarOSS Mail noch nicht verfügbar.");
        if (!Guid.TryParseExact(account.OAuthClientId, "D", out var clientId) || clientId == Guid.Empty)
            throw new OAuthMailException("OAuth 2.0 benötigt eine eigene registrierte Microsoft-Anwendungs-ID. Die Voraussetzungen stehen in der Hilfe.");
        if (account.ImapHost != profile.Imap || account.SmtpHost != profile.Smtp ||
            account.ImapSecurity != MailEncryption.Tls || account.ImapPort != 993 ||
            account.SmtpSecurity != profile.SmtpTls || account.SmtpPort != profile.SmtpPort ||
            !string.IsNullOrEmpty(account.ImapLogin) || !string.IsNullOrEmpty(account.SmtpLogin))
            throw new OAuthMailException("OAuth 2.0 darf nur mit den festen Mailservern und Anmeldedaten des gewählten Microsoft-Profils verwendet werden.");
        return new(clientId.ToString("D"), authority);
    }

    internal Uri Endpoint(string action)
    {
        if (Authority is not ("consumers" or "organizations") || !Guid.TryParseExact(ClientId, "D", out _) ||
            action is not ("authorize" or "token"))
            throw new OAuthMailException("Die OAuth-Anbieterkonfiguration ist ungültig.");
        return new($"https://login.microsoftonline.com/{Authority}/oauth2/v2.0/{action}");
    }
}

public sealed class OAuthMailException(string message, bool reauthenticationRequired = false) : InvalidOperationException(message)
{
    public bool ReauthenticationRequired { get; } = reauthenticationRequired;
}

public sealed record OAuthMailToken(string AccessToken, string RefreshToken, DateTimeOffset Expires)
{
    public bool Usable(DateTimeOffset now) => Expires > now.AddMinutes(2) && AccessToken.Length > 0;
    public override string ToString() => "Geschütztes OAuth-Token";
}

public interface IOAuthTokenStore
{
    OAuthMailToken? Read(string key);
    void Save(string key, OAuthMailToken token);
    void Delete(string key);
}

public sealed record OAuthChallenge(string Verifier, string Challenge, string State)
{
    public override string ToString() => "OAuth-Sitzungsprüfung";

    public static OAuthChallenge Create()
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var verifier = Encode(RandomNumberGenerator.GetBytes(32));
        return new(verifier, Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), Encode(RandomNumberGenerator.GetBytes(32)));
    }

    public string? GetCode(Uri callback, Uri target)
    {
        if (callback.Scheme != "http" || callback.Host != "127.0.0.1" || callback.Port != target.Port ||
            callback.AbsolutePath != OAuthRegistration.CallbackPath || callback.UserInfo.Length != 0 || callback.Fragment.Length != 0)
            return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in callback.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length != 2 || !values.TryAdd(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]))) return null;
        }
        if (!values.TryGetValue("state", out var state) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.ASCII.GetBytes(State))) return null;
        if (values.ContainsKey("error"))
            throw new OAuthMailException("Die Freigabe wurde abgelehnt oder der Anbieter konnte die Anmeldung nicht abschließen.");
        return values.TryGetValue("code", out var code) && code.Length is > 0 and <= 4096 &&
            !code.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? code : null;
    }
}

public sealed class OAuthMailClient(IOAuthBrowser browser, IOAuthTokenStore tokens, HttpClient? transport = null, TimeProvider? time = null)
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, CheckCertificateRevocationList = true
    }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refresh = new();
    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    public async Task<OAuthMailToken> AuthorizeAsync(OAuthRegistration registration, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(8);
        var target = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{OAuthRegistration.CallbackPath}");
        var challenge = OAuthChallenge.Create();
        var query = new Dictionary<string, string>
        {
            ["client_id"] = registration.ClientId, ["response_type"] = "code", ["response_mode"] = "query",
            ["redirect_uri"] = target.AbsoluteUri, ["scope"] = OAuthRegistration.Scopes, ["state"] = challenge.State,
            ["code_challenge"] = challenge.Challenge, ["code_challenge_method"] = "S256", ["prompt"] = "select_account"
        };
        var signIn = new UriBuilder(registration.Endpoint("authorize"))
        {
            Query = string.Join("&", query.Select(pair => pair.Key + "=" + Uri.EscapeDataString(pair.Value)))
        }.Uri;
        browser.Open(signIn);
        var code = await ReceiveAsync(listener, target, challenge, timeout.Token);
        return await ExchangeAsync(registration, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code,
            ["redirect_uri"] = target.AbsoluteUri, ["code_verifier"] = challenge.Verifier
        }, "", timeout.Token);
    }

    public async Task<OAuthMailToken> GetTokenAsync(string key, OAuthRegistration registration, CancellationToken token)
    {
        var gate = _refresh.GetOrAdd(key, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            var current = tokens.Read(key);
            if (current is null)
                throw new OAuthMailException("Für dieses Konto ist eine erneute OAuth-Anmeldung erforderlich.", true);
            if (current.Usable(_clock.GetUtcNow())) return current;
            if (string.IsNullOrEmpty(current.RefreshToken))
                throw new OAuthMailException("Die OAuth-Anmeldung ist abgelaufen. Melde das Konto erneut an.", true);
            try
            {
                var updated = await ExchangeAsync(registration, new()
                {
                    ["grant_type"] = "refresh_token", ["refresh_token"] = current.RefreshToken, ["scope"] = OAuthRegistration.Scopes
                }, current.RefreshToken, token);
                tokens.Save(key, updated);
                return updated;
            }
            catch (OAuthMailException error) when (error.ReauthenticationRequired)
            {
                tokens.Delete(key);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task DeleteAsync(string key)
    {
        var gate = _refresh.GetOrAdd(key, _ => new(1, 1));
        await gate.WaitAsync();
        try { tokens.Delete(key); }
        finally { gate.Release(); }
    }

    private async Task<OAuthMailToken> ExchangeAsync(OAuthRegistration registration, Dictionary<string, string> fields,
        string previousRefresh, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        fields["client_id"] = registration.ClientId;
        using var body = new FormUrlEncodedContent(fields);
        using var request = new HttpRequestMessage(HttpMethod.Post, registration.Endpoint("token")) { Content = body };
        using var response = await (transport ?? Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new OAuthMailException("Die OAuth-Gegenstelle hat eine unerwartete Weiterleitung angeboten.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var bytes = new MemoryStream();
        var block = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(block, timeout.Token)) > 0)
        {
            if (bytes.Length + read > 65536) throw new OAuthMailException("Die OAuth-Antwort ist zu groß.");
            bytes.Write(block, 0, read);
            CryptographicOperations.ZeroMemory(block.AsSpan(0, read));
        }
        try
        {
            using var json = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
            string Field(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
            if (!response.IsSuccessStatusCode)
            {
                var revoked = Field("error") is "invalid_grant" or "interaction_required";
                throw new OAuthMailException(revoked ? "Die OAuth-Freigabe ist abgelaufen oder wurde widerrufen. Melde das Konto erneut an." :
                    "Der Anbieter konnte die OAuth-Anmeldung nicht abschließen. Prüfe Anwendungs-ID, Freigaben und Verbindung.", revoked);
            }
            var access = Field("access_token");
            var refresh = Field("refresh_token");
            if (!Field("token_type").Equals("Bearer", StringComparison.OrdinalIgnoreCase) || !TokenValue(access) ||
                !root.TryGetProperty("expires_in", out var expires) || !expires.TryGetInt32(out var seconds) ||
                seconds is < 1 or > 86400 || !TokenValue(refresh.Length > 0 ? refresh : previousRefresh))
                throw new OAuthMailException("Die OAuth-Antwort enthält keine verwendbare Anmelde- und Verlängerungsfreigabe.");
            return new(access, refresh.Length > 0 ? refresh : previousRefresh, _clock.GetUtcNow().AddSeconds(seconds));
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException and not OAuthMailException)
        { throw new OAuthMailException("Die OAuth-Antwort des Anbieters konnte nicht ausgewertet werden."); }
        finally { CryptographicOperations.ZeroMemory(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)); }
    }

    private static bool TokenValue(string value) =>
        value.Length is > 0 and <= 32768 && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static async Task<string> ReceiveAsync(TcpListener listener, Uri target, OAuthChallenge challenge, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var peer = CancellationTokenSource.CreateLinkedTokenSource(token);
            peer.CancelAfter(TimeSpan.FromSeconds(3));
            using var stream = client.GetStream();
            try
            {
                var callback = await ReadRequestAsync(stream, target, peer.Token);
                string? code;
                try { code = callback is null ? null : challenge.GetCode(callback, target); }
                catch (OAuthMailException)
                {
                    await ReplyAsync(stream, false, peer.Token);
                    throw;
                }
                try { await ReplyAsync(stream, code is not null, peer.Token); }
                catch (IOException) when (code is not null) { }
                if (code is not null) return code;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
    }

    private static async Task<Uri?> ReadRequestAsync(NetworkStream stream, Uri target, CancellationToken token)
    {
        var buffer = new byte[8192];
        var size = 0;
        var headerEnd = -1;
        while (size < buffer.Length && headerEnd < 0)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(size), token);
            if (count == 0) return null;
            size += count;
            headerEnd = buffer.AsSpan(0, size).IndexOf("\r\n\r\n"u8);
        }
        if (headerEnd < 0) return null;
        var lines = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || request[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
            !request[1].StartsWith(OAuthRegistration.CallbackPath + "?", StringComparison.Ordinal) ||
            request[1].Any(c => c <= 32 || c >= 127)) return null;
        var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length != 1 || hosts[0][5..].Trim() != target.Authority) return null;
        return Uri.TryCreate(target, request[1], out var callback) ? callback : null;
    }

    private static Task ReplyAsync(NetworkStream stream, bool success, CancellationToken token)
    {
        var body = success ? "Rueckmeldung empfangen. Kehre zu SaarOSS Mail zurueck." : "Die Anmeldung konnte hier nicht bestaetigt werden.";
        var status = success ? "200 OK" : "400 Bad Request";
        return stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}"), token).AsTask();
    }
}

