// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class AccountChecks
{
    internal static async Task<int> RunAsync()
    {
        var failed = 0;
        var now = DateTimeOffset.UtcNow;
        var original = CreateAccount();
        Check("Kontoladen ohne neue Felder behält Kennwort, TLS, STARTTLS und globales Abrufintervall",
            original.Authentication == AccountAuthentication.Password && original.ImapSecurity == MailEncryption.Tls &&
            original.SmtpSecurity == MailEncryption.StartTls && original.RefreshMinutes == -1 && !original.Paused);
        Check("Kontoeinrichtung erkennt ungültige E-Mail-Adresse, Server-URL und Ports",
            Throws(() => AccountManagement.Address("Name <test@example.test>")) &&
            Throws(() => AccountManagement.Host("https://example.test/")) &&
            Throws(() => { var bad = original.Copy(); bad.ImapPort = 0; AccountManagement.Validate(bad); }));
        var duplicate = original.Copy();
        duplicate.Id = Guid.NewGuid().ToString("N"); duplicate.Email = original.Email.ToUpperInvariant();
        Check("Doppelte Konten werden unabhängig von Großschreibung erkannt und die Bearbeitung bleibt möglich",
            AccountManagement.Duplicate(duplicate, [original]) && !AccountManagement.Duplicate(original, [original]));
        Check("Anbieterprofile verwenden dokumentierte Ziele und deuten Unterdomains nicht als bekannte Anbieter",
            MailProviderCatalog.Detect("post@web.de")?.Smtp == "smtp.web.de" &&
            MailProviderCatalog.Detect("post@web.de.example") is null &&
            MailProviderCatalog.Providers.Count == 10);
        var scheduled = original.Copy(); scheduled.RefreshMinutes = 5; scheduled.DefaultSender = true;
        Check("Individueller Abrufrhythmus hat Vorrang und pausierte Konten sind vom Timer und Standardversand ausgeschlossen",
            !AccountManagement.Due(scheduled, 1, now.AddMinutes(-4), now) &&
            AccountManagement.Due(scheduled, 0, now.AddMinutes(-5), now) &&
            AccountManagement.DefaultSender([scheduled]) == scheduled);
        scheduled.Paused = true;
        Check("Pausierte Konten werden auch bei überfälligem Abruf übersprungen",
            !AccountManagement.Due(scheduled, 1, now.AddHours(-2), now) && AccountManagement.DefaultSender([scheduled]) is null);
        Check("Online-Ermittlung nimmt nur die Domain in zwei feste HTTPS-Adressen auf",
            AccountDiscovery.Addresses("intern@example.test").All(uri => uri.Scheme == "https" && uri.Query == "" &&
                !uri.AbsoluteUri.Contains("intern", StringComparison.Ordinal)));
        var validXml = Xml("imap.example.test", "SSL");
        Check("Sichere Autoconfig übernimmt feste Server, erwarteten Anmeldenamen und verpflichtende Verschlüsselung",
            Parse(validXml) is { Imap: { Host: "imap.example.test", Security: MailEncryption.Tls },
                Smtp: { Security: MailEncryption.StartTls, Login: "local@example.test" } });
        Check("Fremde Server, Klartext, DTD und mehrdeutige Autoconfig-Antworten werden verworfen",
            Parse(Xml("imap.example.test.invalid", "SSL")) is null &&
            Parse(Xml("imap.example.test", "plain")) is null &&
            Throws(() => Parse("<!DOCTYPE clientConfig [<!ENTITY x SYSTEM 'file:///nicht-lesen'>]>" + validXml)) &&
            Parse(validXml.Replace("</emailProvider>", validXml.Split("<incomingServer")[1].Split("</incomingServer>")[0]
                .Insert(0, "<incomingServer").Replace("imap.example.test", "zweiter.example.test") + "</incomingServer></emailProvider>")) is null);
        Check("Eingebettete Weiterleitung und fremde DNS-SRV-Ziele werden verworfen",
            Parse("<clientConfig version='1.1'><redirectURL>https://andre.example/</redirectURL></clientConfig>") is null &&
            AccountDnsDiscovery.Select("local@example.test", [new("example.test.invalid", 993, 0)], MailEncryption.Tls) is null);
        Check("DNS-SRV lässt ein eindeutiges verschlüsseltes Ziel zu und lehnt unsichere Mehrdeutigkeit ab",
            AccountDnsDiscovery.Select("local@example.test", [new("imap.example.test.", 993, 0), new("reserve.example.test.", 993, 1)], MailEncryption.Tls)?.Host == "imap.example.test" &&
            AccountDnsDiscovery.Select("local@example.test", [new("imap.example.test.", 993, 0), new("reserve.example.test.", 993, 0)], MailEncryption.Tls) is null);

        var secrets = new MemorySecrets();
        var changes = new AccountChanges(secrets, secrets);
        secrets.Save(original.Id, original.Email, "synthetisch-alt");
        var edited = original.Copy();
        edited.DisplayName = "Geändert"; edited.Color = "#267451"; edited.DefaultSender = true;
        var other = duplicate.Copy();
        other.Email = "andere@example.test"; other.DefaultSender = true;
        AccountConfig[] list = [other, original];
        Task Persist(AccountConfig[] value) { list = value; return Task.CompletedTask; }
        var result = await changes.SaveAsync(list, edited, null, Persist);
        Check("Umbenennen, Kontenfarbe und eindeutiger Standard-Absender erhalten gespeicherte Zugangsdaten",
            result[1].DisplayName == "Geändert" && result[1].Color == "#267451" && !result[0].DefaultSender &&
            result[1].DefaultSender && secrets.Read(original.Id) == "synthetisch-alt");
        AccountConfig[] oldList = list;
        Check("Fehlgeschlagene Profilspeicherung räumt den neuen Kennworteintrag auf",
            await ThrowsAsync(() => changes.SaveAsync(list, edited, new("synthetisch-neu"),
                _ => Task.FromException(new IOException("Synthetischer Schreibfehler")))) &&
            ReferenceEquals(list, oldList) && secrets.Passwords.Count == 1 && secrets.Read(original.Id) == "synthetisch-alt");
        var otherAddress = edited.Copy();
        otherAddress.Email = "andere-identitaet@example.test";
        Check("Die Bearbeitung kann eine bestehende Kontokennung nicht still einem anderen Postfach zuordnen",
            await ThrowsAsync(() => changes.SaveAsync(list, otherAddress, new("synthetisch-neu"), Persist)) &&
            list[1].Email == original.Email && secrets.Read(original.Id) == "synthetisch-alt");
        edited.ImapHost = "anderer.example.test";
        Check("Geänderte Server erhalten ohne neue Bestätigung keine vorhandenen Zugangsdaten",
            await ThrowsAsync(() => changes.SaveAsync(list, edited, null, Persist)) && list[1].ImapHost == original.ImapHost);
        await changes.SaveAsync(list, edited, new("synthetisch-neu"), Persist);
        Check("Bestätigte Kennwortänderung wechselt auf genau den neuen geschützten Eintrag",
            !secrets.Passwords.ContainsKey(original.Id) && secrets.Read(AccountChanges.CredentialKey(list[1])) == "synthetisch-neu" &&
            list[1].ImapHost == "anderer.example.test");
        var portable = AccountManagement.Portable(list[1]);
        Check("Portable Kontokonfiguration behält Farbe und Server und entfernt den Verweis auf den geschützten Eintrag",
            portable.CredentialRevision == "" && portable.Color == "#267451" && portable.ImapHost == "anderer.example.test");
        secrets.FailDelete = true;
        Check("Fehler beim Entfernen von Zugangsdaten stellt die bisherige Kontoliste wieder her",
            await ThrowsAsync(() => changes.RemoveAsync(list, edited.Id, Persist)) && list.Length == 2 && secrets.Passwords.Count == 1);
        secrets.FailDelete = false;
        await changes.RemoveAsync(list, edited.Id, Persist);
        Check("Bestätigte Entfernung löscht nur das gewählte lokale Konto und dessen Zugangsdaten",
            list.Length == 1 && list[0].Id == other.Id && secrets.Passwords.IsEmpty);

        var ms = original.Copy();
        MailProviderCatalog.Providers.Single(item => item.Name == "Microsoft 365").Apply(ms);
        Check("OAuth benötigt eine gültige eigene Client-ID und feste Anbieter-Mailserver",
            Throws(() => OAuthRegistration.For(ms)));
        ms.OAuthClientId = Guid.NewGuid().ToString("D");
        var registration = OAuthRegistration.For(ms);
        var external = ms.Copy(); external.SmtpHost = "fremd.example.test";
        Check("Ein OAuth-Token darf nicht an einen manuell ausgetauschten Server gelangen", Throws(() => OAuthRegistration.For(external)));
        var challenge = OAuthChallenge.Create();
        var callback = new Uri("http://127.0.0.1:8412/saaross-oauth");
        Check("PKCE-S256 nutzt getrennte Zufallswerte und prüft Ziel, Port, Pfad und State",
            challenge.Verifier.Length == 43 && challenge.State != challenge.Verifier && challenge.Challenge == Hash(challenge.Verifier) &&
            challenge.GetCode(new Uri(callback + "?state=" + challenge.State + "&code=probe"), callback) == "probe" &&
            challenge.GetCode(new Uri(callback + "?state=falsch&code=probe"), callback) is null &&
            challenge.GetCode(new Uri(callback + "?state=falsch&state=" + challenge.State + "&code=probe"), callback) is null &&
            challenge.GetCode(new Uri("http://127.0.0.1:8413/saaross-oauth?state=" + challenge.State + "&code=probe"), callback) is null &&
            challenge.GetCode(new Uri("http://127.0.0.1:8412/anderer-pfad?state=" + challenge.State + "&code=probe"), callback) is null);

        var browser = new Browser();
        var oauthRequests = 0;
        var responseMode = "ok";
        using var transport = new HttpClient(new FakeHttp(async (request, token) =>
        {
            Interlocked.Increment(ref oauthRequests);
            var form = Pairs(await request.Content!.ReadAsStringAsync(token));
            if (request.RequestUri?.Host != "login.microsoftonline.com" || form.ContainsKey("client_secret"))
                throw new InvalidOperationException("Unerwartete OAuth-Gegenstelle.");
            if (form["grant_type"] == "authorization_code" &&
                (form["code"] != "synthetischer-code" || Hash(form["code_verifier"]) != browser.Challenge || form["redirect_uri"] != browser.Redirect))
                throw new InvalidOperationException("OAuth-Rückgabe passt nicht zur Browseranforderung.");
            await Task.Delay(20, token);
            return responseMode switch
            {
                "revoked" => new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant","error_description":"vertraulich"}""") },
                "temporarily" => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"error":"temporarily_unavailable"}""") },
                "redirect" => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://fremd.example.test") } },
                _ => new(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"synthetisch-neu","refresh_token":"synthetisch-erneuern","token_type":"Bearer","expires_in":3600}""") }
            };
        }));
        var oauthClient = new OAuthMailClient(browser, secrets, transport);
        OAuthMailToken? authorization = null;
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var operation = oauthClient.AuthorizeAsync(registration, deadline.Token);
            try
            {
                await browser.Pending.WaitAsync(deadline.Token);
                authorization = await operation;
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                var suiteTimedOut = deadline.IsCancellationRequested;
                deadline.Cancel();
                try { await operation; }
                catch (OperationCanceledException) { }
                Console.WriteLine($"Lokaler OAuth-Rückruf unvollständig ({error.GetType().Name}, Phase {browser.Phase}, Zeitlimit der Suite {suiteTimedOut}). Eigenständige Tokenprüfungen folgen.");
            }
        }
        Check("Synthetischer OAuth-Browser-Rückruf lehnt fremden State ab und tauscht den gültigen Code mit PKCE ein",
            browser.InvalidRejected && oauthRequests == 1 && authorization is { AccessToken: "synthetisch-neu" } &&
            secrets.Tokens.IsEmpty && !authorization.ToString().Contains("synthetisch", StringComparison.Ordinal));
        var refreshSeed = new OAuthMailToken("synthetisch-alt", "synthetisch-erneuern", now);
        var initialRequests = oauthRequests;
        secrets.Save("gleichzeitig", refreshSeed with { Expires = now.AddMinutes(-1) });
        var parallel = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => oauthClient.GetTokenAsync("gleichzeitig", registration, CancellationToken.None)));
        Check("Zwölf parallele Zugriffe lösen nur eine Aktualisierung eines abgelaufenen Tokens aus",
            oauthRequests == initialRequests + 1 && parallel.All(token => token.AccessToken == "synthetisch-neu") && secrets.Tokens["gleichzeitig"].Usable(now));
        secrets.Save("widerrufen", refreshSeed with { Expires = now.AddMinutes(-1) });
        responseMode = "revoked";
        Check("Widerrufene Freigabe erfordert erneute Anmeldung, entfernt lokales Token und übernimmt keine Anbieterfehlertexte",
            await ThrowsAsync(() => oauthClient.GetTokenAsync("widerrufen", registration, CancellationToken.None),
                error => error is OAuthMailException { ReauthenticationRequired: true } && !error.Message.Contains("vertraulich")) &&
            !secrets.Tokens.ContainsKey("widerrufen"));
        secrets.Save("voruebergehend", refreshSeed with { Expires = now.AddMinutes(-1) });
        responseMode = "temporarily";
        Check("Vorübergehend fehlgeschlagene Token-Aktualisierung erhält die bestehende Freigabe",
            await ThrowsAsync(() => oauthClient.GetTokenAsync("voruebergehend", registration, CancellationToken.None),
                error => error is OAuthMailException { ReauthenticationRequired: false }) && secrets.Tokens.ContainsKey("voruebergehend"));
        responseMode = "redirect";
        Check("OAuth-Token-Endpunkt akzeptiert keine Weiterleitung auf fremde Anmeldeserver",
            await ThrowsAsync(() => oauthClient.GetTokenAsync("voruebergehend", registration, CancellationToken.None)) &&
            oauthRequests == initialRequests + 4 && secrets.Tokens.ContainsKey("voruebergehend"));
        await oauthClient.DeleteAsync("voruebergehend");
        Check("Kontolöschung entfernt die lokale Freigabe unter derselben Aktualisierungssperre",
            !secrets.Tokens.ContainsKey("voruebergehend"));
        return failed;

        void Check(string title, bool condition)
        {
            if (!condition) failed++;
            Console.WriteLine($"{(condition ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static AccountConfig CreateAccount() => new()
    {
        DisplayName = "Isoliertes Postfach", Email = "local@example.test", ImapHost = "imap.example.test", SmtpHost = "smtp.example.test"
    };

    private static string Xml(string host, string tls) =>
        $"<clientConfig version='1.1'><emailProvider><domain>example.test</domain>" +
        $"<incomingServer type='imap'><hostname>{host}</hostname><port>993</port><socketType>{tls}</socketType><authentication>password-cleartext</authentication><username>%EMAILADDRESS%</username></incomingServer>" +
        "<outgoingServer type='smtp'><hostname>smtp.example.test</hostname><port>587</port><socketType>STARTTLS</socketType><authentication>password-cleartext</authentication><username>%EMAILADDRESS%</username></outgoingServer></emailProvider></clientConfig>";

    private static DiscoveredMailSettings? Parse(string xml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return AccountDiscovery.Parse(stream, "local@example.test");
    }

    private static bool Throws(Action task)
    {
        try { task(); return false; }
        catch (Exception) { return true; }
    }

    private static async Task<bool> ThrowsAsync(Func<Task> task, Func<Exception, bool>? check = null)
    {
        try { await task(); return false; }
        catch (Exception error) { return check?.Invoke(error) ?? true; }
    }

    private static string Hash(string value) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(value))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> Pairs(string query) => query.TrimStart('?').Split('&')
        .Select(pair => pair.Split('=', 2)).ToDictionary(pair => WebUtility.UrlDecode(pair[0]), pair => WebUtility.UrlDecode(pair[1]));

    private sealed class Browser : IOAuthBrowser
    {
        public string Challenge { get; private set; } = "";
        public string Redirect { get; private set; } = "";
        public bool InvalidRejected { get; private set; }
        public string Phase { get; private set; } = "Start";
        public Task Pending { get; private set; } = Task.CompletedTask;

        public void Open(Uri address)
        {
            var parameters = Pairs(address.Query);
            Challenge = parameters["code_challenge"];
            Redirect = parameters["redirect_uri"];
            if (address.Host != "login.microsoftonline.com" || parameters["code_challenge_method"] != "S256")
                throw new InvalidOperationException("Falscher Anbieter oder fehlendes PKCE.");
            Pending = SendCallbacksAsync(parameters["state"]);
        }

        private async Task SendCallbacksAsync(string state)
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
            Phase = "Fremder State";
            using var wrong = await client.GetAsync(Redirect + "?state=fremd&code=erfunden");
            InvalidRejected = wrong.StatusCode == HttpStatusCode.BadRequest;
            Phase = "Gültiger State";
            using var correct = await client.GetAsync(Redirect + "?state=" + state + "&code=synthetischer-code");
            Phase = "Antwort eingegangen";
            if (correct.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("Korrekte Rückmeldung wurde nicht angenommen.");
        }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class MemorySecrets : ICredentialStore, IOAuthTokenStore
    {
        public ConcurrentDictionary<string, string> Passwords { get; } = new();
        public ConcurrentDictionary<string, OAuthMailToken> Tokens { get; } = new();
        public bool FailDelete { get; set; }
        public void Save(string key, string username, string password) => Passwords[key] = password;
        public string Read(string key) => Passwords[key];
        public void Delete(string key)
        {
            if (FailDelete) throw new IOException("Synthetischer Zugangsspeicherfehler.");
            Passwords.TryRemove(key, out _);
        }
        public void Save(string key, OAuthMailToken token) => Tokens[key] = token;
        OAuthMailToken? IOAuthTokenStore.Read(string key) => Tokens.GetValueOrDefault(key);
        void IOAuthTokenStore.Delete(string key) => Tokens.TryRemove(key, out _);
    }
}

