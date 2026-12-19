// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class LinuxPruefer
{
    private const string Credential = "isolierter-pruefeintrag";
    private const string Sender = "abnahme@example.invalid";
    private const string Message = "Synthetische vertrauliche Abnahmenachricht 674";
    private const string Marker = "saaross-pruefstand-0.5.0-alpha2.1";
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly char[] BackupPhrase = "Nur-SaarOSS-Mint-Test-2026-Sicherung".ToCharArray();
    private static readonly char[] KeyPhrase = "Nur-SaarOSS-Mint-Test-2026-Schluessel".ToCharArray();
    private static int failures;

    [DllImport("libc")]
    private static extern uint geteuid();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 || geteuid() == 0)
        {
            Status("NICHT AUSGEFÜHRT", "Linux-Prüfer", "Linux x64 und ein normales Benutzerkonto sind erforderlich.");
            return 2;
        }
        if (args is not [var operation, var run, var fixtures] || operation is not ("start" or "fortsetzen" or "bereinigen"))
            return 2;
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var parent = Path.Combine(home, ".saaross-mail-linux-pruefung");
            run = Path.GetFullPath(run);
            if (Path.GetDirectoryName(run) != parent || !Guid.TryParseExact(Path.GetFileName(run), "N", out var id) ||
                id == Guid.Empty || !Directory.Exists(run) || !Directory.Exists(parent))
                throw new InvalidDataException();
            for (var item = new DirectoryInfo(run); item is not null; item = item.Parent) RefuseLink(item.FullName);
            CheckPrivate(parent);
            CheckPrivate(run);
            var marker = Path.Combine(run, Marker);
            if (operation == "start")
            {
                if (Directory.EnumerateFileSystemEntries(run).Any()) throw new InvalidDataException();
                WriteNew(marker, id.ToString("N"));
            }
            else if (!ReadBounded(marker, 32).Equals(id.ToString("N"), StringComparison.Ordinal))
                throw new InvalidDataException();

            var xdg = Path.Combine(run, "profil");
            Directory.CreateDirectory(xdg, PrivateDirectory);
            RefuseLink(xdg);
            CheckPrivate(xdg);
            foreach (var (variable, name) in new[]
            {
                ("XDG_CONFIG_HOME", "konfiguration"), ("XDG_DATA_HOME", "daten"),
                ("XDG_CACHE_HOME", "cache"), ("XDG_RUNTIME_DIR", "sitzung")
            })
            {
                var location = Path.Combine(xdg, name);
                Directory.CreateDirectory(location, PrivateDirectory);
                RefuseLink(location);
                CheckPrivate(location);
                Environment.SetEnvironmentVariable(variable, location);
            }

            using (var profile = DesktopProfile.Open(id))
            {
                var passwords = DesktopSecrets.Passwords(profile);
                var vault = new OpenPgpVault(Path.Combine(profile.Data, "openpgp"), ComposeProtection.ForOpenPgp(profile));
                var offlinePath = Path.Combine(profile.Data, "offline");
                var offline = new OfflineMailStore(offlinePath, ComposeProtection.ForOffline(profile));
                if (operation == "bereinigen")
                {
                    if (!Step("Synthetische Schlüsselbundeinträge entfernen", () =>
                    {
                        passwords.Delete(Credential);
                        new SecretServiceCredentialStore(profile.CredentialNamespace + "/OpenPGP").Delete("OpenPGP-Schluessel");
                        new SecretServiceCredentialStore(profile.CredentialNamespace + "/Offline").Delete("Offline-Nachrichtenspeicher");
                        try { _ = passwords.Read(Credential); throw new InvalidDataException(); }
                        catch (AccountCredentialMissingException) { }
                    })) return 1;
                }
                else
                {
                    var service = Step("Secret Service", () => DesktopSecrets.CheckAvailability(passwords));
                    var digest = Path.Combine(run, "pruefwert.sha256");
                    if (operation == "start")
                    {
                        if (service)
                        {
                            Step("Geschützte synthetische Kennwortspeicherung", () =>
                            {
                                var sample = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                                WriteNew(digest, Digest(sample));
                                WriteNew(Path.Combine(run, "startkennung"), BootId());
                                passwords.Save(Credential, "test@example.invalid", sample);
                                Demand(Digest(passwords.Read(Credential)) == ReadBounded(digest, 64));
                            });
                        }
                        else Status("NICHT AUSGEFÜHRT", "Geschützte synthetische Kennwortspeicherung", "Secret Service ist nicht verfügbar.");
                        Status("MANUELLE PRÜFUNG ERFORDERLICH", "Kennworterhalt nach Neustart", "Linux neu starten und danach fortsetzen.");
                        var inputsOk = Step("OpenPGP-Verschlüsselung, Entschlüsselung und Signatur", () => OpenFixture(profile, fixtures));
                        if (inputsOk && service)
                            Step("Geschützte Offline-Daten, Schlüssel und Wiederherstellung", () => Restore(fixtures, vault, offline, offlinePath, run));
                        else
                            Status("NICHT AUSGEFÜHRT", "Geschützte Offline-Daten, Schlüssel und Wiederherstellung", "Secret Service oder Prüfdaten stehen nicht bereit.");
                        try { await Tls(); Status("BESTANDEN", "TLS-Zertifikatsablehnung", "Lokale IMAP-Gegenstelle, nicht vertrauenswürdige Kette und keine Anmeldung."); }
                        catch (Exception error) { RecordFailure("TLS-Zertifikatsablehnung", error); }
                    }
                    else
                    {
                        if (!service || !File.Exists(digest))
                            Status("NICHT AUSGEFÜHRT", "Kennworterhalt nach Neustart", "Der synthetische Eintrag ist nicht prüfbar.");
                        else if (ReadBounded(Path.Combine(run, "startkennung"), 36) == BootId())
                            Status("MANUELLE PRÜFUNG ERFORDERLICH", "Kennworterhalt nach Neustart", "Die Linux-Startkennung ist unverändert. Erst nach einem Rechnerneustart fortsetzen.");
                        else
                            Step("Kennworterhalt nach Neustart", () => Demand(Digest(passwords.Read(Credential)) == ReadBounded(digest, 64)));
                        if (service && offline.Exists)
                            Step("Gespeicherte Nachrichten und OpenPGP-Schlüssel erneut lesen", () =>
                            {
                                var key = vault.List().Single().Material;
                                try { VerifyMessages(offline, key); }
                                finally { if (key.Private is not null) CryptographicOperations.ZeroMemory(key.Private); }
                            });
                        else Status("NICHT AUSGEFÜHRT", "Gespeicherte Nachrichten und OpenPGP-Schlüssel erneut lesen", "Geschützter Bestand nicht verfügbar.");
                    }
                }
            }
            if (operation == "bereinigen")
                Step("Nur das eigene Prüfprofil bereinigen", () => DeleteRun(run));
            return failures == 0 ? 0 : 1;
        }
        catch (Exception error) { RecordFailure("Prüfstand", error); return 1; }
        finally { Array.Clear(BackupPhrase); Array.Clear(KeyPhrase); }
    }

    private static void OpenFixture(DesktopProfile profile, string fixtures)
    {
        var key = OpenPgpKeyBackup.Read(Path.Combine(fixtures, "Schluessel.saarpgp"), BackupPhrase);
        try
        {
            using var session = new OfflineArchiveSession(profile);
            var file = Path.Combine(fixtures, "Post.saaroffline");
            var info = session.Inspect(file, BackupPhrase, CancellationToken.None);
            Demand(info.Messages == 2);
            session.Open(file, BackupPhrase, info, CancellationToken.None);
            VerifyMessages(session.Store, key);
            using var sample = new TextPart("plain") { Text = Message };
            using var encrypted = OpenPgpMime.Protect(sample, OpenPgpMode.EncryptAndSign,
                [new(key.Public, Sender)], new(key, Sender, KeyPhrase), false);
            VerifyCipher(encrypted, key);
        }
        finally { if (key.Private is not null) CryptographicOperations.ZeroMemory(key.Private); }
    }

    private static void Restore(string fixtures, OpenPgpVault vault, OfflineMailStore offline, string offlinePath, string run)
    {
        if (offline.Exists) throw new InvalidDataException();
        var file = Path.Combine(fixtures, "Post.saaroffline");
        var key = OpenPgpKeyBackup.Read(Path.Combine(fixtures, "Schluessel.saarpgp"), BackupPhrase);
        try
        {
            vault.Add(key, KeyPhrase);
            var info = OfflineMailStore.InspectBackup(file, BackupPhrase, run);
            offline.RestoreBackup(file, BackupPhrase, info);
            VerifyMessages(offline, key);
            Demand(File.ReadAllBytes(Path.Combine(offlinePath, "offline.db")).AsSpan()
                .IndexOf(Encoding.UTF8.GetBytes(Message)) < 0);
            var saved = Path.Combine(run, "Erneute-Pruefsicherung.saaroffline");
            var recorded = offline.SaveBackup(saved, BackupPhrase);
            var restored = OfflineMailStore.InspectBackup(saved, BackupPhrase, run);
            Demand(restored.Messages == 2 && restored.Sha256 == recorded);
        }
        finally { if (key.Private is not null) CryptographicOperations.ZeroMemory(key.Private); }
    }

    private static void VerifyMessages(OfflineMailStore offline, OpenPgpKeyMaterial key)
    {
        Demand(offline.Statistics().Messages == 2 && offline.Search(new("Abnahmetext")).Messages.Single().Summary.Uid == 2);
        var rows = offline.BrowseArchive(new(Limit: 10), null, null).Messages;
        var payload = offline.Body(rows.Single(item => item.Summary.Uid == 1).Summary.Identity)?.CipherMime
            ?? throw new InvalidDataException();
        using var buffer = new MemoryStream(payload);
        using var entity = MimeEntity.Load(buffer);
        VerifyCipher(entity, key);
    }

    private static void VerifyCipher(MimeEntity entity, OpenPgpKeyMaterial key)
    {
        var read = OpenPgpMime.Read(entity, [new(key.Public, [Sender])], Sender, key, KeyPhrase);
        using (read.Content)
            Demand(read.Encrypted && read.Signature == OpenPgpSignatureStatus.Confirmed &&
                read.Content is TextPart text && text.Text.Trim() == Message);
    }

    private static async Task Tls()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var server = ObserveTls(listener, cert, limit.Token);
        var credentials = new NoCredentials();
        OfflineNetwork.SetOffline(false);
        var result = await new ReadOnlyMailTransport(credentials).CheckAsync(new AccountConfig
        {
            Id = "mint-tls-pruefung", Email = "test@example.invalid", ImapHost = "127.0.0.1",
            ImapPort = ((IPEndPoint)listener.LocalEndpoint).Port, ImapSecurity = MailEncryption.Tls
        }, false, null, limit.Token, useStoredLogin: true);
        var received = await server;
        Demand(result is { Reached: true, Tls: false, Certificate: false, Authenticated: null } &&
            result.CertificateDetails?.PolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) == true &&
            received == 0 && credentials.Reads == 0);
    }

    private static async Task<int> ObserveTls(TcpListener listener, X509Certificate2 certificate, CancellationToken token)
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = new SslStream(peer.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            return await stream.ReadAsync(new byte[64], token);
        }
        catch (Exception error) when (error is IOException or AuthenticationException) { return 0; }
    }

    private sealed class NoCredentials : ICredentialStore
    {
        internal int Reads;
        public string Read(string id) { Reads++; throw new AccountCredentialMissingException(); }
        public void Delete(string id) => throw new InvalidOperationException();
        public void Save(string id, string name, string password) => throw new InvalidOperationException();
    }

    private static void DeleteRun(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            RefuseLink(entry);
            if (Directory.Exists(entry)) DeleteRun(entry);
            else File.Delete(entry);
        }
        Directory.Delete(directory);
    }

    private static string BootId() => Guid.Parse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim()).ToString("D");
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
    private static void Demand(bool value) { if (!value) throw new InvalidDataException(); }
    private static void CheckPrivate(string path) => Demand(File.GetUnixFileMode(path) == PrivateDirectory);
    private static void RefuseLink(string path) => Demand(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));
    private static string ReadBounded(string path, int length)
    {
        RefuseLink(path);
        using var stream = File.OpenRead(path);
        Demand(stream.Length == length);
        var data = new byte[length];
        stream.ReadExactly(data);
        return Encoding.ASCII.GetString(data);
    }

    private static void WriteNew(string path, string value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        stream.Write(Encoding.ASCII.GetBytes(value));
    }

    private static bool Step(string name, Action operation)
    {
        try { operation(); Status("BESTANDEN", name, "Prüfnachweis erbracht."); return true; }
        catch (Exception error) { RecordFailure(name, error); return false; }
    }

    private static void RecordFailure(string name, Exception error)
    {
        failures++;
        var reason = error is SecretServiceException secret ? secret.Status.ToString() : error.GetType().Name;
        Status("FEHLGESCHLAGEN", name, reason);
    }

    private static void Status(string status, string name, string reason) => Console.WriteLine($"{status} | {name} | {reason}");
}
