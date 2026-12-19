// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static partial class Pruefung
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args is ["gpg", var exe, var output]) return await GnuPgAsync(exe, output);
            if (args is ["install", var name, var sid] && OperatingSystem.IsWindows())
                return new InstallCheck().Run(name, sid);
            return 2;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class InstallCheck
{
    const string Old = "0.5.0-alpha2.13", New = "0.9.0-beta1";
    const string App = "SaarOSS.Mail.Desktop.Avalonia";
    const string Icon = "saaross-mail-brief-v2.ico";
    static string FileBase(string v) => $"SaarOSS-Mail-{v}-Avalonia";
    static string Setup(string v) => Path.Combine(AppContext.BaseDirectory, FileBase(v) + "-Setup.exe");
    static string Portable(string v) => Path.Combine(AppContext.BaseDirectory, FileBase(v) + "-win-x64.zip");
    readonly Guid id = Guid.NewGuid();
    readonly string report = Path.Combine(AppContext.BaseDirectory, "Bericht");
    readonly string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    readonly AccountConfig account = new() {
        DisplayName = "Synthetische Prüfung", Email = "test@example.invalid", Paused = true,
        ImapHost = "imap.example.invalid", SmtpHost = "smtp.example.invalid",
        CredentialRevision = Guid.NewGuid().ToString("N")
    };
    readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    readonly OAuthMailToken token = new(Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow.AddDays(1));
    string DirectoryName => Path.Combine(local, "QA-" + id.ToString("N")[..8]);
    string stage = "Identität";
    void Log(string text) => File.AppendAllText(Path.Combine(report,"Ergebnis.log"), text + Environment.NewLine, Encoding.UTF8);
    void Step(string name) { stage = name; Log("SCHRITT | " + name); }
    static void Check(bool success, string text) { if (!success) throw new InvalidDataException(text); }
    static string Hash(string path) { using var f = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(f)); }

    void Data(bool create = false)
    {
        using var profile = DesktopProfile.Open(id);
        var accounts = new DesktopAccountStore(profile);
        var contacts = new ProtectedContactStore(Path.Combine(profile.Data,"adressbuch"), ComposeProtection.ForContacts(profile));
        var key = AccountCredentialReference.Of(account).Key();
        var pw = DesktopSecrets.Passwords(profile);
        var tokens = DesktopSecrets.Tokens(profile);
        if (create)
        {
            AccountManagement.Validate(account);
            accounts.SaveAccounts([account]).GetAwaiter().GetResult();
            accounts.SavePreferences(new(Offline:true) { MarkReadAfterDisplay = true });
            pw.Save(key,account.Email,password);
            tokens.Save(key,token);
            contacts.Save(new() { Contacts = [new MailContact { DisplayName="SaarOSS Test", Emails=["kontakt@example.invalid"] }] });
        }
        var a = accounts.LoadAccounts().Single();
        Check(a.Id == account.Id && a.Email == account.Email && a.Paused && AccountCredentialReference.Of(a).Key()==key, "Konto");
        Check(accounts.LoadPreferences() is { Offline:true, MarkReadAfterDisplay:true }, "Einstellungen");
        Check(pw.Read(key)==password, "Kennwort");
        Check(tokens.Read(key)==token, "Token");
        Check(contacts.Load().Contacts.Single().MainEmail=="kontakt@example.invalid","Kontakt");
        Log("DATEN_OK | " + stage);
    }
    const string PreviousDoc = "Lizenzen/AVALONIA-LIZENZEN-" + Old + ".md";
    // Aus der geprüften Windows-Ausgabe von Alpha2.13.
    const string PreviousDocHash = "C5476CC9ED9C222E5216FC327A2FDC5DEB103CE81CB279E0B1A4B1CB4911C25E";

    void VerifyPreviousDoc(string file)
    {
        Check(!File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint) &&
              !File.GetAttributes(Path.GetDirectoryName(file)!).HasFlag(FileAttributes.ReparsePoint),
              "Umgeleiteter Lizenzpfad");
        using var prior = ZipFile.OpenRead(Portable(Old));
        string entryPath = FileBase(Old) + "-win-x64/" + PreviousDoc;
        var entries = prior.Entries.Where(e => string.Equals(e.FullName, entryPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        Check(entries.Length == 1 && entries[0].FullName == entryPath, "Alpha2.13-Lizenz fehlt oder ist nicht eindeutig");
        using var stream = entries[0].Open();
        string sha = Convert.ToHexString(SHA256.HashData(stream));
        Check(sha == PreviousDocHash && Hash(file) == sha, "Alpha2.13-Lizenz weicht vom geprüften Original ab");
        Log($"LIZENZ_OK | Unveränderte Dokumentation der Vorversion | {PreviousDoc} | {sha}");
    }
    void Verify(string version,string path, bool afterUpgrade = false)
    {
        using var zip = ZipFile.OpenRead(Portable(version));
        string prefix = FileBase(version) + "-win-x64/";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            Check(e.FullName.StartsWith(prefix,StringComparison.Ordinal),"ZIP-Hauptordner");
            if (e.Name.Length==0) continue;
            var rel=e.FullName[prefix.Length..];
            Check(!rel.Contains('\\') && !rel.Contains(':') && !rel.Split('/').Any(s=>s is "" or "." or "..") && names.Add(rel),"ZIP-Pfad");
            using var f = e.Open();
            Check(Hash(Path.Combine(path,rel))==Convert.ToHexString(SHA256.HashData(f)), "Dateivergleich " + rel);
        }
        Check(names.Contains(App+".dll") && names.Contains(App+".exe") && names.Contains("SaarOSS.Mail.Core.dll") &&
              names.Count>100 && Hash(Path.Combine(path,Icon))=="EF4A5C7BEE70B9C85C92F210D7F12EB6D5B204D4C6AD7A7BED1541CF1EA5117F","Programmbestand");
        Check(names.Contains($"Lizenzen/AVALONIA-LIZENZEN-{version}.md"), "Lizenz der Zielversion fehlt im Paket");
        Check(version != New || !names.Contains(PreviousDoc), "Fremde Vorversionslizenz im Zielpaket");
        foreach (var file in Directory.EnumerateFiles(path,"*",SearchOption.AllDirectories))
        {
            string rel=Path.GetRelativePath(path,file).Replace('\\','/');
            if (afterUpgrade && version == New && rel == PreviousDoc)
            {
                VerifyPreviousDoc(file);
                continue;
            }
            Check(names.Contains(rel) || rel==Icon || System.Text.RegularExpressions.Regex.IsMatch(rel,@"^unins\d+\.(exe|dat|msg)$"),"Zusatzdatei " + rel);
        }
        Log($"DATEIEN_OK | {version} | {names.Count} | {stage}");
    }
    void RunFile(string path,string label,int expected=0, bool uninstall=false)
    {
        var info = new ProcessStartInfo(path){UseShellExecute=false,WorkingDirectory=report};
        foreach (var option in new[]{"/VERYSILENT","/SUPPRESSMSGBOXES","/NORESTART","/SP-","/LOG="+Path.Combine(report,label+".log")})
            info.ArgumentList.Add(option);
        if (!uninstall) { info.ArgumentList.Add("/NOICONS"); info.ArgumentList.Add("/DIR="+DirectoryName); }
        using var p = Process.Start(info) ?? throw new IOException("Start");
        if (!p.WaitForExit(120000))
        {
            // Im Fehlerfall nur den selbst gestarteten Testprozess beenden.
            if (!p.HasExited) { p.Kill(true); p.WaitForExit(10000); }
            throw new InvalidDataException("Zeitlimit " + label);
        }
        Log($"PROZESS | {label} | Code {p.ExitCode}");
        Check(p.ExitCode==expected,"Rückgabecode "+label);
    }
    void Launch(string version)
    {
        var psi = new ProcessStartInfo(Path.Combine(DirectoryName,App+".exe")) { UseShellExecute=false,WorkingDirectory=DirectoryName };
        psi.ArgumentList.Add("--pruefprofil"); psi.ArgumentList.Add(id.ToString("N"));
        using var p=Process.Start(psi) ?? throw new IOException("Hauptfenster");
        try
        {
            var watch=Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds<45 && !p.HasExited) {
                p.Refresh();
                if (p.MainWindowHandle!=IntPtr.Zero && p.MainWindowTitle.EndsWith("Avalonia "+version, StringComparison.Ordinal)) break;
                Thread.Sleep(200);
            }
            Check(!p.HasExited && p.MainWindowHandle!=IntPtr.Zero && p.MainWindowTitle.EndsWith("Avalonia "+version, StringComparison.Ordinal),"Fenster fehlt");
            Thread.Sleep(1000);
            Check(p.CloseMainWindow() && p.WaitForExit(30000) && p.ExitCode==0,"Reguläres Schließen");
            Log("FENSTER_OK | " + stage);
        }
        finally
        {
            if (!p.HasExited)
            {
                p.CloseMainWindow();
                if (!p.WaitForExit(3000)) { p.Kill(true); p.WaitForExit(10000); }
            }
        }
    }
    void Uninstall(string label)
    {
        var uninstaller=Directory.GetFiles(DirectoryName,"unins*.exe").Single();
        RunFile(uninstaller,label,uninstall:true);
        for (int i=0;i<60 && Directory.Exists(DirectoryName);i++) Thread.Sleep(250);
        Check(!Directory.Exists(DirectoryName) || !Directory.EnumerateFileSystemEntries(DirectoryName).Any(),"Installationsreste");
        Data();
    }
    HashSet<string> Copies() => Directory.GetDirectories(local,Path.GetFileName(DirectoryName)+".saaross-sicherung-*").ToHashSet();
    void Upgrade()
    {
        Step("Alpha2.13");
        RunFile(Setup(Old),"Alt");
        Verify(Old,DirectoryName);
        Launch(Old); Data();
        string dll=App+".dll";
        var before=Hash(Path.Combine(DirectoryName,dll));
        var previous=Copies();
        Step("Rollback");
        using (var locked=File.Open(Path.Combine(DirectoryName,Icon),FileMode.Open,FileAccess.Read,FileShare.Read))
            RunFile(Setup(New),"Fehler",5);
        var text=File.ReadAllText(Path.Combine(report,"Fehler.log"));
        Check(text.Contains("Vorheriger Avalonia-Programmstand wiederhergestellt.") &&
            text.Contains("Vorherige Programmdatei wiederhergestellt: "+dll), "Wiederherstellungsnachweis");
        Verify(Old, Copies().Except(previous).Single());
        Verify(Old,DirectoryName);
        Data(); Launch(Old); Data();
        Log("ROLLBACK_OK");
        previous=Copies();
        Step("Signiertes Upgrade");
        var manifest=Path.Combine(report,"Test.json");
        using var signer=RSA.Create(3072);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new LocalUpdateManifest(App,"win-x64",New,"Temporäre Installationsprüfung",Hash(Setup(New))));
        File.WriteAllBytes(manifest,bytes);
        File.WriteAllText(manifest+".sig",Convert.ToBase64String(signer.SignData(bytes,HashAlgorithmName.SHA256,RSASignaturePadding.Pss)));
        var approved=LocalAvaloniaUpdate.Inspect(manifest,signer.ExportSubjectPublicKeyInfoPem(),Old);
        using (var verified=LocalAvaloniaUpdate.OpenVerifiedInstaller(AppContext.BaseDirectory,approved))
            RunFile(verified.Name,"Upgrade");
        Verify(Old,Copies().Except(previous).Single());
        Verify(New,DirectoryName,afterUpgrade:true);
        Check(before!=Hash(Path.Combine(DirectoryName,dll)),"Versionswechsel");
        Data(); Launch(New); Data();
        Log("UPGRADE_OK");
        Step("Deinstallation nach Upgrade");
        Uninstall("Entfernen-Upgrade");
        Log("ENTFERNT_UPGRADE_OK");
    }

    public int Run(string name,string sid)
    {
        using var user=WindowsIdentity.GetCurrent();
        Check(user.User?.Value==sid && string.Equals(Environment.UserName,name,StringComparison.OrdinalIgnoreCase) &&
            System.Text.RegularExpressions.Regex.IsMatch(name,"^SaarQA[a-f0-9]{10}$") &&
            !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator) &&
            string.Equals(local,Path.Combine(@"C:\Users",name,@"AppData\Local"),StringComparison.OrdinalIgnoreCase) &&
            !Directory.Exists(DirectoryName) && Directory.Exists(report),"Testkonto nicht isoliert");
        try {
            Step("Neuinstallation");
            RunFile(Setup(New),"Neu");
            Verify(New,DirectoryName);
            Data(true); Launch(New); Data();
            Log("NEU_OK");
            Step("Deinstallation");
            Uninstall("Entfernen-Neu");
            Log("ENTFERNT_OK");
            if(File.Exists(Setup(Old))) Upgrade();
            else Log("OFFEN | Alpha2.13 fehlt");
            Log("ENDE_OK");
            return 0;
        } catch(Exception e) {
            Log($"FEHLER | {stage} | {e.GetType().Name} | 0x{e.HResult:X8} | {(e is InvalidDataException ? e.Message : "Prüfschritt abgebrochen")}");
            return 1;
        }
    }
}
