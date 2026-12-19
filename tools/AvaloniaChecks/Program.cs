// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static AccountChecks;

if (args is ["--konten"]) return await AccountChecks.RunAsync();
if (args is ["--transport"]) return await TransportChecks.RunAsync();
if (args is ["--nachrichtenaktionen"]) return await MailboxWireChecks.RunAsync();
if (args is ["--ordnernavigation"]) return await FolderNavigationChecks.RunAsync();
if (args is ["--ordnernavigation-regeln"]) return await FolderNavigationChecks.RunAsync(localOnly: true);
if (args is ["--starttls-ohne-angebot"]) return await TransportChecks.CheckRequiredStartTlsAsync();
if (args is ["--tls-ausnahmen"]) return SessionTlsChecks.Run();
if (args is ["--webde-tls"]) return await TransportChecks.ProbeWebDeAsync();
if (args is ["--abbruch"]) return await TransportChecks.CheckCancellationAsync();
if (args is not [var testDirectory]) return 2;
Directory.CreateDirectory(testDirectory);
var fixture = Path.Combine(testDirectory, "Synthetische-Avalonia-Pruefung.saaroffline");
var id = Guid.NewGuid();
using var profile = DesktopProfile.Open(id);
var secret = "Nur-synthetisches-Avalonia-Kennwort-030".ToCharArray();
string? sourceDirectory = null;
try
{
    using (var source = new OfflineArchiveSession(profile))
    {
        var store = source.Store;
        sourceDirectory = Path.GetDirectoryName(Path.GetDirectoryName(store.DatabasePath));
        AddFolder("pruef-a", "Archiv A", "INBOX", MailboxRole.Inbox, 121);
        AddFolder("pruef-b", "Archiv B", "INBOX", MailboxRole.Inbox, 116);
        AddFolder("pruef-a", "Archiv A", "Trash", MailboxRole.Trash, 3);
        store.SaveBackup(fixture, secret);
        Check("Neuer Kern verwendet keine WPF- oder Windows-Desktop-Referenzen",
            !typeof(OfflineMailStore).Assembly.GetReferencedAssemblies().Any(assembly =>
                assembly.Name is "PresentationFramework" or "PresentationCore" or "WindowsBase" or "SaarOSS.Mail"));
        Check("Eigenes Profil und gleichzeitiger Zugriff gesperrt",
            profile.Configuration.Contains("SaarOSS-Mail-Avalonia", StringComparison.Ordinal) &&
            Throws<IOException>(() => { using var other = DesktopProfile.Open(id); }));
        Check("SQLite sichert Inhalt ohne Klartext in der Sitzungskopie",
            ((ReadOnlySpan<byte>)File.ReadAllBytes(store.DatabasePath)).IndexOf("Eindeutiger synthetischer Nurtext"u8) < 0);

        void AddFolder(string account, string label, string folder, MailboxRole role, int count)
        {
            store.SetFolder(new(account, folder, role));
            store.BeginSync(account, folder, 13, count);
            foreach (var group in Enumerable.Range(1, count).Chunk(50))
            {
                var batch = group.Select(x => (
                    new MailSummary
                    {
                        AccountId = account, AccountName = label, AccountColor = "#1769AA", FolderPath = folder,
                        Subject = $"Prüfnachricht {x:D3}", Sender = "Synthetischer Prüfkontakt",
                        SenderAddress = "pruefung@example.invalid", Recipients = "empfang@example.invalid",
                        Uid = (uint)x, UidValidity = 13, Date = DateTimeOffset.UnixEpoch.AddDays(20000).AddMinutes(x),
                        IsRead = x % 2 == 0, IsFlagged = x == 121, Size = 900 + x
                    },
                    (OfflineMailBody?)new OfflineMailBody(new("Eindeutiger synthetischer Nurtext · Lesebereich", true),
                        new("pruefung@example.invalid", "antwort@example.invalid", x == 121, "")))).ToArray();
                store.SaveBatch(account, folder, 13, batch, new());
            }
            store.EndSync(account, folder, 13, OfflineSyncState.Complete);
        }
    }

    Check("Sitzungsablage nach regulärem Schließen entfernt", sourceDirectory is not null && !Directory.Exists(sourceDirectory));
    var unchanged = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture)));
    using (var reopened = new OfflineArchiveSession(profile))
    {
        var incorrect = "Falsches-synthetisches-Kennwort".ToCharArray();
        try { Check("Falsches Kennwort gibt die Sicherung nicht frei", Throws<InvalidDataException>(() => reopened.Inspect(fixture, incorrect, default))); }
        finally { Array.Clear(incorrect); }
        var preview = reopened.Inspect(fixture, secret, default);
        Check("Importvorschau enthält echte Anzahl und Datei-SHA-256", preview is { Messages: 240, Attachments: 0 } && preview.Sha256 == unchanged);
        reopened.Open(fixture, secret, preview, default);
        Check("Geschützte Kopie enthält lesbaren Nurtext und getrennte UID-Bereiche",
            reopened.Store.Body(new(new("pruef-a", "INBOX", 13), 121))?.SafeText?.WasLoaded == true &&
            reopened.Store.BrowseArchive(new(Limit: 100), null, null).TotalMatches == 240);
        var path = Path.GetDirectoryName(reopened.Store.DatabasePath)!;
        using var another = new OfflineArchiveSession(profile);
        var keyFile = Path.Combine(Path.GetDirectoryName(another.Store.DatabasePath)!, OfflineMailStore.KeyName);
        Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
        File.Copy(reopened.Store.DatabasePath, another.Store.DatabasePath);
        File.Copy(Path.Combine(path, OfflineMailStore.KeyName), keyFile);
        Check("Kopierte Sitzungsdaten bleiben in anderer Sitzung unlesbar", Throws<CryptographicException>(() => another.Store.Folders()));
        Check("Sicherungsdatei bleibt bei Öffnen und Suche unverändert",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))) == unchanged);
    }
    profile.SaveLayout(new() { NavigationWidth = 390, ReaderPosition = "Right", Appearance = new() { Mode = AppearanceMode.HighContrast } });
    Check("Ansichtseinstellungen werden getrennt gespeichert",
        profile.LoadLayout() is { NavigationWidth: 390, ReaderPosition: "Right", Appearance.Mode: AppearanceMode.HighContrast });
    return 0;
}
finally { Array.Clear(secret); }

static bool Throws<T>(Action action) where T : Exception
{
    try { action(); return false; }
    catch (T) { return true; }
}

