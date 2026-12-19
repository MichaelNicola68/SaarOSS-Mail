// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

internal static class ReleaseChecks
{
    static int Main(string[] args)
    {
        if (args is ["--leistung", var path]) { Benchmark(path); return 0; }
        if (args is not ["--sicherheit", var root]) return 2;
        if (Directory.Exists(root)) throw new IOException("Der Prüfordner muss neu sein.");
        Directory.CreateDirectory(root);
        UpdateTests(root);
        FormatTests();
        return 0;
    }

    static void Check(bool state, string description)
    {
        if (!state) throw new InvalidDataException(description);
        Console.WriteLine("BESTANDEN · " + description);
    }

    static void UpdateTests(string root)
    {
        const string current = "0.5.0-alpha1";
        using var key = RSA.Create(3072);
        var publicKey = key.ExportSubjectPublicKeyInfoPem();
        var manifest = Path.Combine(root, "pruefung.json");
        var payload = "Synthetische Paketdaten ohne ausführbaren Inhalt"u8.ToArray();
        var model = new LocalUpdateManifest("SaarOSS.Mail.Desktop.Avalonia", "win-x64", "0.5.0-alpha1.1",
            "Lokale Testaktualisierung", Convert.ToHexString(SHA256.HashData(payload)));
        string installer = Path.Combine(root, $"SaarOSS-Mail-{model.Version}-Avalonia-Setup.exe");
        File.WriteAllBytes(installer, payload);
        void Sign(LocalUpdateManifest m)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(m);
            File.WriteAllBytes(manifest, bytes);
            File.WriteAllText(manifest + ".sig", Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)));
        }
        void Denied(Action action, string reason)
        {
            try { action(); } catch (InvalidDataException) { Check(true, reason); return; }
            throw new InvalidOperationException(reason);
        }
        Sign(model);
        LocalUpdateManifest Read() => LocalAvaloniaUpdate.Inspect(manifest, publicKey, current);
        using (var verified = LocalAvaloniaUpdate.OpenVerifiedInstaller(root, Read()))
            Check(verified.Length == payload.Length, "Signatur, Zielplattform und Paketprüfsumme verifiziert");
        File.AppendAllText(installer, "x");
        Denied(() => LocalAvaloniaUpdate.OpenVerifiedInstaller(root, Read()).Dispose(), "Verändertes Paket abgewiesen");
        File.AppendAllText(manifest, " ");
        Denied(() => Read(), "Veränderte Metadaten abgewiesen");
        foreach (var m in new[] {model with { Version=current }, model with { Version="0.4.0-alpha22" },
                 model with { Product="WPF" }, model with { Platform="linux-x64" }})
        {
            Sign(m);
            Denied(() => Read(), $"Gesperrtes Update {m.Product} {m.Platform} {m.Version}");
        }
        Sign(model);
        using var other = RSA.Create(2048);
        Denied(() => LocalAvaloniaUpdate.Inspect(manifest, other.ExportSubjectPublicKeyInfoPem(), current), "Fremder Signaturschlüssel abgewiesen");
        File.Delete(installer);

        foreach (var (installed, offered) in new[]
        {
            ("0.5.0-alpha2.2", "0.5.0-alpha2.3"),
            ("0.5.0-alpha2.3", "0.9.0-beta1"),
            ("0.5.0-alpha2.3", "0.5.0-alpha2.4"),
            ("0.5.0-alpha2.4", "0.9.0-beta1"),
            ("0.5.0-alpha2.4", "0.5.0-alpha2.5"),
            ("0.5.0-alpha2.5", "0.9.0-beta1"),
            ("0.5.0-alpha2.6", "0.5.0-alpha2.7"),
            ("0.5.0-alpha2.7", "0.9.0-beta1"),
            ("0.5.0-alpha2.7", "0.5.0-alpha2.8"),
            ("0.5.0-alpha2.8", "0.9.0-beta1"),
            ("0.5.0-alpha2.8", "0.5.0-alpha2.9"),
            ("0.5.0-alpha2.9", "0.9.0-beta1"),
            ("0.5.0-alpha2.9", "0.5.0-alpha2.10"),
            ("0.5.0-alpha2.10", "0.9.0-beta1"),
            ("0.5.0-alpha2.10", "0.5.0-alpha2.11"),
            ("0.5.0-alpha2.11", "0.9.0-beta1"),
            ("0.5.0-alpha2.11", "0.5.0-alpha2.12"),
            ("0.5.0-alpha2.12", "0.5.0-alpha2.13"),
            ("0.5.0-alpha2.12", "0.9.0-beta1"),
            ("0.5.0-alpha2.13", "0.9.0-beta1"),
            ("0.9.0-beta1", "0.9.0-beta2"),
            ("0.5.0-alpha2.2", "0.5.0-alpha2.10"),
            ("0.5.0-alpha2.10", "0.5.0-alpha10"),
            ("0.9.0-alpha99", "0.9.0-beta1"),
            ("0.9.0-beta2", "0.9.0-beta10"),
            ("0.9.0-beta2", "0.9.0-beta2.1"),
            ("0.9.0-beta99", "0.9.0-rc1"),
            ("0.9.0-rc2", "0.9.0-rc10"),
            ("0.9.0-rc99", "0.9.0"),
            ("0.9.0", "0.9.1"),
            ("0.9.9", "0.9.10"),
            ("0.9.10", "0.10.0"),
            ("0.10.0", "1.0.0")
        })
        {
            Sign(model with { Version = offered });
            var target = LocalAvaloniaUpdate.Inspect(manifest, publicKey, installed);
            var path = Path.Combine(root, $"SaarOSS-Mail-{offered}-Avalonia-Setup.exe");
            File.WriteAllBytes(path, payload);
            using (var verified = LocalAvaloniaUpdate.OpenVerifiedInstaller(root, target))
                Check(target.Version == offered && verified.Length == payload.Length,
                    $"Signierter Versionswechsel mit Paketprüfung akzeptiert · {installed} → {offered}");
            File.Delete(path);
        }

        foreach (var (installed, offered) in new[]
        {
            ("0.5.0-alpha2.10", "0.5.0-alpha2.2"),
            ("0.5.0-alpha2.7", "0.5.0-alpha2.6"),
            ("0.5.0-alpha2.8", "0.5.0-alpha2.7"),
            ("0.5.0-alpha2.9", "0.5.0-alpha2.8"),
            ("0.5.0-alpha2.10", "0.5.0-alpha2.9"),
            ("0.5.0-alpha2.11", "0.5.0-alpha2.10"),
            ("0.5.0-alpha2.12", "0.5.0-alpha2.11"),
            ("0.5.0-alpha2.13", "0.5.0-alpha2.12"),
            ("0.9.0-beta1", "0.5.0-alpha2.13"),
            ("0.9.0-beta1", "0.9.0-beta1"),
            ("0.5.0-alpha2.5", "0.5.0-alpha2.4"),
            ("0.5.0-alpha2.4", "0.5.0-alpha2.3"),
            ("0.9.0-beta10", "0.9.0-beta2"),
            ("0.9.0-beta1", "0.9.0-alpha999"),
            ("0.9.0-rc1", "0.9.0-beta99"),
            ("0.9.0", "0.9.0"),
            ("0.9.1", "0.9.0"),
            ("0.9.1", "0.10.0-beta1"),
            ("1.0.0", "2.0.0-alpha1"),
            ("1.0.0", "2.0.0-rc1")
        })
        {
            Sign(model with { Version = offered });
            Denied(() => LocalAvaloniaUpdate.Inspect(manifest, publicKey, installed),
                $"Signierter Versionswechsel abgewiesen · {installed} → {offered}");
        }

        foreach (var invalid in new[]
        {
            null, "", "0.9", "0.9.0.1", "0.09.0", "0.9.0-beta", "0.9.0-beta01", "0.9.0-beta1.0",
            "0.9.0-beta1.01", "0.9.0-beta1.1.1", "0.9.0-RC1", "0.9.0-preview1", "0.9.0-beta١",
            "0.9.0+build", "0.9.0-beta1\n", "0.9.0-beta2147483648", "2147483648.9.0", "../0.9.0-beta1"
        })
        {
            var invalidModel = model with { Version = invalid! };
            Sign(invalidModel);
            Denied(() => Read(), $"Ungültige signierte Versionskennung abgewiesen · {JsonSerializer.Serialize(invalid)}");
            Denied(() => LocalAvaloniaUpdate.OpenVerifiedInstaller(root, invalidModel).Dispose(),
                $"Ungültiger Paketname vor Dateizugriff abgewiesen · {JsonSerializer.Serialize(invalid)}");
        }

        Sign(model);
        Denied(() => LocalAvaloniaUpdate.Inspect(manifest, publicKey, "0.5.0-preview1"),
            "Unbekannte installierte Versionskennung abgewiesen");
    }

    static void FormatTests()
    {
        var html = "<h1>Titel</h1><table><tr><td>Preis</td></tr></table><ul><li>Eintrag</li></ul>" +
            "<a href='https://ziel.invalid/lang'>Ziel</a><script>Verboten</script><img src='https://bild.invalid/test'>" +
            "<form>Formular</form><iframe>Rahmen</iframe><svg>Zeichnung</svg><p onclick='test()'>Inhalt</p>";
        var result = ImapReadSupport.SafeText(new TextPart("html") { Text=html }, true);
        var root = XElement.Parse(result.FormattedMarkup!);
        Check(root.Descendants("td").Single().Value == "Preis" && root.Descendants("li").Single().Value == "Eintrag" &&
              root.Descendants("h1").Single().Value=="Titel", "Tabellen, Listen und Überschrift im nativen Datenmodell");
        Check(!root.Descendants().Any(x => new[]{"img","script","form","iframe","svg"}.Contains(x.Name.LocalName)) &&
              !root.Descendants().Attributes().Any(x => x.Name.LocalName.StartsWith("on")), "Aktive Elemente, Fremdbilder und Ereignisattribute entfernt");
        Check(result.PreservedLinks!.Any(x => x.Target == "https://ziel.invalid/lang"), "Vollständiges Originalziel für den Link-Wächter vorhanden");
        Check(!JsonSerializer.Serialize(result).Contains("FormattedMarkup"), "Formatierte Sitzungskopie wird nicht in gespeicherte Nachrichten übernommen");
        var deep = string.Concat(Enumerable.Repeat("<div>",52))+"Lesbarer Text"+string.Concat(Enumerable.Repeat("</div>",52));
        var limited = ImapReadSupport.SafeText(new TextPart("html"){Text=deep},true);
        Check(limited.FormattedMarkup == null && limited.Text.Contains("Lesbarer Text"), "Zu tiefe Formatierung fällt auf lesbaren Nurtext zurück");

        IncomingFormatTests();
    }

    static void IncomingFormatTests()
    {
        const string imageId = "logo@example.invalid";
        const string link = "https://bestellung.example.invalid/details?auftrag=4711";
        var image = new EmbeddedMailImage(Guid.NewGuid(), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAMAAAADCAIAAADZSiLoAAAAEElEQVR4nGNQCp0JQQxYWACLXwmRcRBNMgAAAABJRU5ErkJggg=="));
        var html = $"""
            <h1>Bestellbestätigung</h1>
            <table><tr><th colspan="2">Bestellung</th></tr>
            <tr><td>Artikel</td><td>10 Euro</td></tr></table>
            <a href="{link}">Bestellung ansehen</a>
            <p><strong>Das Testteam</strong><img src="cid:{imageId}" alt="Firmenlogo"></p>
            <img src="cid:{imageId}"><img src="https://tracking.example.invalid/pixel">
            <img src="data:image/png;base64,AA=="><img src="file:///tmp/logo.png">
            <img src="cid:unbekannt"><form><img src="cid:verboten"></form>
            <a href="javascript:alert(1)">Unzulässiges Ziel</a>
            """;
        Check(SafeMailHtml.IncomingImageReferences(html).SequenceEqual(new[] { imageId, "unbekannt" }),
            "HTML benennt nur eindeutige lokale Bildkandidaten außerhalb aktiver Elemente");
        var imported = SafeMailHtml.ImportIncoming(html,
            new Dictionary<string, EmbeddedMailImage> { [imageId] = image });
        var tree = XElement.Parse(imported.Document.Html);
        Check(tree.Descendants("img").Count() == 2 && imported.Document.Images.Single().Id == image.Id &&
              tree.Descendants("img").All(node => (string?)node.Attribute("src") == "cid:" + SafeMailHtml.ContentId(image.Id)),
            "Eingebettetes PNG wird lokal referenziert und bei Wiederholung nur einmal gehalten");
        Check((string?)tree.Descendants("th").Single().Attribute("colspan") == "2" &&
              tree.Descendants("strong").Single().Value == "Das Testteam" &&
              imported.Links.Any(item => item.Target == link) &&
              !tree.Descendants("a").Any(node => ((string?)node.Attribute("href"))?.StartsWith("javascript:") == true),
            "Bestelltabelle, formatierte Signatur und vollständiges Linkziel bleiben im sicheren Modell");
        var many = string.Concat(Enumerable.Range(0, 20).Select(i => $"<img src='cid:logo{i}'>"));
        Check(SafeMailHtml.IncomingImageReferences(many).Length == SafeMailHtml.MaximumImages,
            "Die Anzahl möglicher Bildabrufe ist begrenzt");
    }

    static void Benchmark(string root)
    {
        if (Directory.Exists(root)) throw new IOException("Der Prüfordner muss neu sein.");
        Directory.CreateDirectory(root);
        using var wrapping = new TestProtector();
        var store = new OfflineMailStore(root, wrapping);
        const string account="synthetisch", folder="INBOX";
        var limits = new OfflineLimits();
        store.SetFolder(new(account,folder,MailboxRole.Inbox));
        store.BeginSync(account,folder,1,100000);
        var contacts = Enumerable.Range(1,10000).Select(i => new MailContact { DisplayName=$"Kontakt {i:D5}", Emails=[$"k{i}@example.invalid"] }).ToArray();
        var watch = Stopwatch.StartNew();
        var index = new ContactIndex(contacts);
        var hits = index.Search("Kontakt",null);
        if(hits.Length != 10000) throw new InvalidDataException();
        Console.WriteLine($"Kontakte;10000;{watch.Elapsed.TotalMilliseconds:F1}");
        var body = new OfflineMailBody(new("Nur synthetischer Inhalt mit Suchbegriff Abnahmetext",true),null);
        double sync=0;
        for(int start=1;start<=100000;start+=200)
        {
            var batch=Enumerable.Range(start,200).Select(i=>(new MailSummary {AccountId=account,AccountName="Prüfung",FolderPath=folder,
                Uid=(uint)i,UidValidity=1,Date=DateTimeOffset.UnixEpoch.AddMinutes(i),Subject=$"Test {i:D6}",
                Sender="Lokaler Test",SenderAddress="test@example.invalid",Size=812},(OfflineMailBody?)body)).ToArray();
            watch.Restart();
            store.SaveBatch(account,folder,1,batch,limits);
            sync+=watch.Elapsed.TotalMilliseconds;
            int n=start+199;
            if(n is not (10000 or 50000 or 100000)) continue;
            watch.Restart();
            var list=store.ReadPage(account,folder,null,100);
            double browse=watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var result=store.Search(new("Abnahmetext",account,folder,Limit:100));
            double search=watch.Elapsed.TotalMilliseconds;
            if(list.TotalMatches!=n || result.TotalMatches!=n) throw new InvalidDataException($"Trefferabweichung bei {n}.");
            watch.Restart();
            foreach(var item in list.Messages)
                if(store.Body(item.Summary.Identity)?.SafeText?.Text!=body.SafeText!.Text) throw new InvalidDataException();
            Console.WriteLine($"Bestand;{n};{sync:F1};{browse:F1};{search:F1};{watch.Elapsed.TotalMilliseconds:F1};{Environment.WorkingSet}");
        }
    }

    // Ein einmaliger Verweis ersetzt im isolierten Messprozess den Betriebssystem-Schlüsselspeicher.
    sealed class TestProtector : ILocalDataProtector, IDisposable
    {
        readonly byte[] reference=RandomNumberGenerator.GetBytes(32);
        byte[]? key;
        public byte[] Protect(byte[] plaintext)
        {
            if(key is not null) throw new CryptographicException();
            key=plaintext.ToArray();
            return reference.ToArray();
        }
        public byte[] Unprotect(byte[] token) => key is not null && CryptographicOperations.FixedTimeEquals(token,reference)
            ? key.ToArray() : throw new CryptographicException();
        public void Dispose() { if(key!=null) CryptographicOperations.ZeroMemory(key); }
    }
}
