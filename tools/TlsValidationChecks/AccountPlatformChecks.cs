// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class AccountPlatformChecks
{
    internal static async Task<int> RunAsync()
    {
        const string dataRootKey = "SAAROSS_MAIL_DATA_ROOT";
        var previousRoot = Environment.GetEnvironmentVariable(dataRootKey);
        var isolated = Path.Combine(previousRoot ?? Path.GetTempPath(), "konten-plattform-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(dataRootKey, isolated);
        try { return await RunIsolatedAsync(); }
        finally { Environment.SetEnvironmentVariable(dataRootKey, previousRoot); }
    }

    private static async Task<int> RunIsolatedAsync()
    {
        var failed = 0;
        var id = "pruefung-" + Guid.NewGuid().ToString("N");
        var profile = Path.Combine(AppDataDirectory.Root, "SaarOSS Mail");
        var credential = new WindowsCredentialStore();
        credential.Save(id, "isoliert@example.invalid", "synthetisches-kennwort");
        try { Check("Windows-Zugangsspeicher speichert und liest nur den eindeutigen synthetischen Kontoeintrag",
            credential.Read(id) == "synthetisches-kennwort"); }
        finally { credential.Delete(id); }
        var removed = false;
        try { credential.Read(id); }
        catch (InvalidOperationException) { removed = true; }
        Check("Nur der synthetische Zugangseintrag wurde aus dem Windows-Speicher entfernt", removed);

        var appAssembly = typeof(MailService).Assembly;
        var protection = new WindowsDraftProtection();
        var tokenType = appAssembly.GetType("SaarOSS.Mail.Services.WindowsOAuthTokenStore")!;
        var oauth = (IOAuthTokenStore)Activator.CreateInstance(tokenType, protection)!;
        var grant = new OAuthMailToken("synthetische-freigabe", "synthetische-erneuerung", DateTimeOffset.UtcNow.AddHours(1));
        oauth.Save(id, grant);
        try
        {
            var path = Path.Combine(profile, "private-oauth", Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))) + ".dat");
            var encrypted = File.ReadAllBytes(path);
            Check("DPAPI-geschützte OAuth-Ablage ist lesbar und enthält keine Freigabe im Klartext",
                oauth.Read(id) == grant && !System.Text.Encoding.UTF8.GetString(encrypted).Contains("synthetische-"));
            var accountsPath = Path.Combine(profile, "accounts.json");
            var previous = File.Exists(accountsPath) ? File.ReadAllBytes(accountsPath) : null;
            var account = new AccountConfig { Id = id, DisplayName = "Isoliertes Konto", Email = "isoliert@example.invalid", Color = "#1769AA",
                CredentialRevision = Guid.NewGuid().ToString("N"), ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid" };
            try
            {
                await new AccountStore().SaveAsync([account]);
                var backup = new ProfileBackupService(profile).Capture(BackupAreas.Accounts);
                Check("Isolierter Profilexport enthält lokale Kontenfarbe und keine Kennwörter, OAuth-Token oder Referenzen",
                    backup.Accounts is [{ Color: "#1769AA", CredentialRevision: "" }] &&
                    !System.Text.Json.JsonSerializer.Serialize(backup).Contains("synthetische-"));
                var conflict = new ProfileBackupService(profile).Plan(backup, BackupAreas.Accounts);
                Check("Importkonfliktvorschau lässt das bereits vorhandene Konto und die Profildatei unangetastet",
                    conflict.Changes.Length == 0 && conflict.Warnings.Length == 1 &&
                    (await new AccountStore().LoadAsync()).Single().CredentialRevision == account.CredentialRevision);
            }
            finally
            {
                if (previous is null) File.Delete(accountsPath);
                else File.WriteAllBytes(accountsPath, previous);
            }
        }
        finally { oauth.Delete(id); }
        Check("Entfernen einer synthetischen OAuth-Freigabe entfernt nur diesen geschützten Eintrag", oauth.Read(id) is null);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(testDeadline.Token);
            using var ssl = new SslStream(connection.GetStream());
            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, testDeadline.Token);
            }
            catch (Exception error) when (error is IOException or System.Security.Authentication.AuthenticationException)
            { return error.GetType().Name + ": " + error.Message; }
            return "Kein TLS-Fehler auf der Serverseite.";
        });
        var testAccount = new AccountConfig { Id = id, Email = "isoliert@example.invalid", ImapHost = "127.0.0.1", ImapPort = port };
        var service = new MailService();
        try
        {
            var report = await service.CheckAccountEndpointAsync(testAccount, false, new("niemals-an-diesen-server"), testDeadline.Token);
            var serverOutcome = await server;
            if (report is not { Dns: true, Reached: true, Tls: false, Certificate: false, Authenticated: null })
                Console.WriteLine(report.Summary("Isoliertes IMAP") + "\n" + serverOutcome);
            Check("Reale Loopback-TLS-Verbindung lehnt das synthetische nicht vertrauenswürdige Zertifikat vor der Anmeldung ab",
                report is { Dns: true, Reached: true, Tls: false, Certificate: false, Authenticated: null } &&
                service.LastConnectionFailure(id) == report && !report.Detail.Contains("niemals-", StringComparison.Ordinal));
        }
        catch (OperationCanceledException) when (testDeadline.IsCancellationRequested)
        {
            Check("IMAP-TLS-Loopback blieb ohne bestätigtes Ergebnis (Zeitüberschreitung)", false);
        }
        var invalid = await service.CheckAccountEndpointAsync(new AccountConfig { ImapHost = "ungueltig\nhost" }, false, null,
            CancellationToken.None, remember: false);
        Check("Ungültige Adresse meldet DNS-Fehler, ohne Erreichbarkeit, TLS oder Anmeldung vorzutäuschen",
            invalid is { Dns: false, Reached: null, Certificate: null, Authenticated: null });
        return failed;

        void Check(string title, bool result)
        {
            if (!result) failed++;
            Console.WriteLine($"{(result ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }
}

