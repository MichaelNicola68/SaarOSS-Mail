// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit.Net.Imap;
using MailKit.Security;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using static AccountChecks;

internal static class FolderNavigationChecks
{
    internal static async Task<int> RunAsync(bool localOnly = false)
    {
        var fixture = new MailboxFolder[]
        {
            Folder("zuerst Versuch", MailboxRole.Custom), Folder("INBOX", MailboxRole.Inbox),
            Folder("Sent", MailboxRole.Sent), Folder("Gesendete Elemente", MailboxRole.Sent, preferred: true),
            Folder("Drafts", MailboxRole.Drafts, preferred: true), Folder("Entwurf", MailboxRole.Drafts),
            Folder("Important", MailboxRole.Protected, NavigationFolderRole.Important),
            Folder("Archive", MailboxRole.Archive), Folder("Junk", MailboxRole.Spam),
            Folder("Junk-E-Mail", MailboxRole.Spam), Folder("Deleted Items", MailboxRole.Trash),
            Folder("Änderungen", MailboxRole.Custom), Folder("Projekte/Notizen", MailboxRole.Custom),
            Folder("Gesendet", MailboxRole.Protected), Folder("Mail Out", MailboxRole.Custom),
            new("Container", MailboxRole.Custom, false, true)
        };
        var nodes = FolderNavigation.Order(fixture, new(OutboxPath: "Mail Out"));
        Check("Acht Systemrollen stehen vor persönlichen Ordnern in der geforderten Standardreihenfolge",
            nodes.Where(folder => folder.Role.HasValue && folder.Primary).Select(folder => folder.Role!.Value)
                .SequenceEqual(Enum.GetValues<NavigationFolderRole>()));
        Check("Bestätigte Zuordnungen gehen vor und unterschiedliche Systemordner bleiben erhalten",
            nodes.Single(node => node.Role == NavigationFolderRole.Sent && node.Primary).Folder.Path == "Gesendete Elemente" &&
            nodes.Count(node => node.Role == NavigationFolderRole.Sent) == 2 &&
            nodes.Count(node => node.Role == NavigationFolderRole.Drafts) == 2 &&
            nodes.Count(node => node.Role == NavigationFolderRole.Spam) == 2);
        Check("Unbestätigter deutscher Systemname bleibt persönlich; verschachtelte Pfade bleiben unverändert",
            nodes.Single(node => node.Folder.Path == "Gesendet").Role is null &&
            nodes.Single(node => node.Folder.Path == "Projekte/Notizen").Role is null);
        Check("Fehlende Systemordner und nicht wählbare Container werden nicht ergänzt",
            nodes.All(node => node.Folder.Path != "Container") &&
            FolderNavigation.Order([Folder("Ordner A", MailboxRole.Custom)], new()).Single().Role is null);
        Check("Persönliche Ordner werden alphabetisch sortiert",
            nodes.Where(node => node.Role is null).Select(node => node.Folder.Path).SequenceEqual(
                ["Änderungen", "Gesendet", "Projekte/Notizen", "zuerst Versuch"]));
        Check("Nur vorhandene persönliche Ordner übernehmen individuelle Reihenfolge",
            FolderNavigation.Order(fixture, new(["Projekte/Notizen", "Entfernt", "Änderungen", "INBOX"])).Where(node => node.Role is null)
                .Select(node => node.Folder.Path).Take(2).SequenceEqual(["Projekte/Notizen", "Änderungen"]));
        Check("Ablegeposition verschiebt nur den gewünschten Ordner und respektiert die exakten Pfade",
            FolderNavigation.Move(["A", "B", "a"], "a", "A", after: false)?.SequenceEqual(["a", "A", "B"]) == true &&
            FolderNavigation.Move(["A", "B", "a"], "A", "a", after: true)?.SequenceEqual(["B", "a", "A"]) == true &&
            FolderNavigation.Move(["A", "B"], "A", "INBOX", after: false) is null &&
            FolderNavigation.Move(["A", "B"], "A", "B", after: false) is null);
        Check("Lokale Zuordnungen gelten je Konto und ersetzen keine serverseitig bestätigte Rolle",
            FolderNavigation.Order(fixture, new(OutboxPath: "Sent")).Single(node => node.Folder.Path == "Sent").Role ==
                NavigationFolderRole.Sent &&
            FolderNavigation.Order(fixture, new()).Single(node => node.Folder.Path == "Mail Out").Role is null &&
            FolderNavigation.Order(fixture, new(OutboxPath: "Fehlt")).All(node => node.Role != NavigationFolderRole.Outbox));
        if (localOnly) return 0;

        var profileKey = Guid.NewGuid();
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        using (var profile = DesktopProfile.Open(profileKey))
        {
            var store = new DesktopAccountStore(profile);
            store.SaveFolderNavigation(first, new(["Projekte/Notizen", "Änderungen"], "Mail Out"));
            store.SaveFolderNavigation(second, new(["Zwei", "Eins"]));
        }
        using (var profile = DesktopProfile.Open(profileKey))
        {
            var store = new DesktopAccountStore(profile);
            Check("Separate Anzeigereihenfolge und Postausgang-Zuordnung bleiben nach Öffnen des Profils erhalten",
                store.LoadFolderNavigation(first) is { PersonalOrder: ["Projekte/Notizen", "Änderungen"], OutboxPath: "Mail Out" } &&
                store.LoadFolderNavigation(second) is { PersonalOrder: ["Zwei", "Eins"], OutboxPath: null });
            store.SaveFolderNavigation(first, store.LoadFolderNavigation(first) with { PersonalOrder = null });
            Check("Zurücksetzen verändert weder Postausgang-Zuordnung noch anderes Konto",
                store.LoadFolderNavigation(first) is { PersonalOrder: null, OutboxPath: "Mail Out" } &&
                store.LoadFolderNavigation(second).PersonalOrder is ["Zwei", "Eins"]);
        }
        await CheckSpecialUseAsync();
        return 0;
    }

    private static MailboxFolder Folder(string path, MailboxRole role, NavigationFolderRole? navigation = null, bool preferred = false) =>
        new(path, role, true, true) { NavigationRole = navigation, PreferredForNavigation = preferred };

    private static async Task CheckSpecialUseAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new ImapClient();
        var server = ObserveAsync();
        try
        {
            // Der isolierte Prüfserver liefert nur synthetische LIST-Daten. Er speichert keine Zugangsdaten.
            await client.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, SecureSocketOptions.None, limit.Token);
            var folders = await ImapReadSupport.ListMailboxesAsync(client, limit.Token);
            var view = FolderNavigation.Order(folders, new());
            Check("Reale MailKit-LIST-Auswertung erkennt IMAP-Attribute unabhängig vom Namen",
                view.Any(item => item.Folder.Path == "Kopien" && item.Role == NavigationFolderRole.Sent) &&
                view.Any(item => item.Folder.Path == "Relevant" && item.Role == NavigationFolderRole.Important) &&
                view.Any(item => item.Folder.Path == "Gesendet" && item.Role is null));
            Check("MailKit-Zuordnung legt den primären von zwei Entwurfsordnern fest",
                view.Count(item => item.Role == NavigationFolderRole.Drafts) == 2 &&
                view.Single(item => item.Role == NavigationFolderRole.Drafts && item.Primary).Folder.Path ==
                    client.GetFolder(MailKit.SpecialFolder.Drafts)?.FullName);
            await client.DisconnectAsync(false, limit.Token);
            await server;
        }
        finally
        {
            await limit.CancelAsync();
            try { await server; }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
        }

        async Task ObserveAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(limit.Token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
            const string capabilities = "IMAP4rev1 NAMESPACE SPECIAL-USE";
            await writer.WriteLineAsync($"* PREAUTH [CAPABILITY {capabilities}] Bereit");
            while (await reader.ReadLineAsync(limit.Token) is { } line)
            {
                var command = line.Split(' ', 3);
                switch (command[1])
                {
                    case "CAPABILITY":
                        await writer.WriteLineAsync($"* CAPABILITY {capabilities}");
                        break;
                    case "NAMESPACE":
                        await writer.WriteLineAsync("* NAMESPACE ((\"\" \"/\")) NIL NIL");
                        break;
                    case "LIST":
                        await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" INBOX");
                        if (!command[2].EndsWith(" INBOX", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("* LIST (\\Drafts) \"/\" Drafts");
                            await writer.WriteLineAsync("* LIST (\\Drafts) \"/\" Zweiter-Entwurf");
                            await writer.WriteLineAsync("* LIST (\\Sent) \"/\" Kopien");
                            await writer.WriteLineAsync("* LIST (\\Important) \"/\" Relevant");
                            await writer.WriteLineAsync("* LIST (\\HasNoChildren) \"/\" Gesendet");
                        }
                        break;
                    default: throw new InvalidDataException("Unerwarteter Befehl für den Ordner-Prüfserver: " + command[1]);
                }
                await writer.WriteLineAsync($"{command[0]} OK Bestaetigt");
            }
        }
    }
}
