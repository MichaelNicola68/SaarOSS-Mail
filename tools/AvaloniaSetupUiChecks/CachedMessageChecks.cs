// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static partial class MessageWindowChecks
{
    private static async Task CheckCachedInboxAsync(Window window, CacheMailbox transport, AccountConfig first, bool reopening)
    {
        T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == name);
        var fetch = MainMenuInput.Command(window, "Alle Konten abrufen");
        var more = Named<Button>("Weitere laden");
        var list = Named<ListBox>("Nachrichtenliste");
        if (!reopening)
        {
            transport.State(first.Id, "INBOX").UnionWith(Enumerable.Range(7, 59).Select(uid => (uint)uid));
            await ExpectAsync(() => fetch.IsEnabled, "Abruf fehlt.");
            Click(window, fetch);
            await ExpectAsync(() => list.Items.Count == 56 && more.IsEnabled, "Erste serverseitige Nachrichtenseite fehlt.");
            Click(window, more);
            await ExpectAsync(() => list.Items.Count == 71 && fetch.IsEnabled, "Zweite serverseitige Nachrichtenseite fehlt.");
            Require(transport.BodyCopies == 71 && transport.OpenCalls == 3, "Nicht alle angezeigten Nachrichten wurden gespeichert.");
            Click(window, fetch);
            await ExpectAsync(() => list.Items.Count == 56 && fetch.IsEnabled, "Erneuter Headerabruf fehlt.");
            Require(transport.BodyCopies == 71 && transport.OpenCalls == 3, "Unveränderte Nachrichten wurden erneut heruntergeladen.");
            Click(window, MainMenuInput.Command(window, "Offline gehen"));
            await ExpectAsync(() => !fetch.IsEnabled, "Testprofil wurde nicht offline gesetzt.");
            Console.WriteLine("BESTANDEN · Regulärer Abruf, 71 verschlüsselte Nachrichtentexte, keine Doppelübertragung.");
            return;
        }

        await ExpectAsync(() => list.Items.Count == 56 && more.IsEnabled, "Beim Neustart fehlt der gespeicherte Posteingang.");
        Require(!fetch.IsEnabled, "Das Profil ist beim Offline-Neustart unerwartet online.");
        Click(window, more);
        await ExpectAsync(() => list.Items.Count == 71, "Weitere lokal gespeicherte Nachrichten fehlen.");
        list.SelectedItem = list.Items.OfType<OfflineMailHeader>().Single(item => item.Summary.AccountId == first.Id && item.Summary.Uid == 1);
        await ExpectAsync(() => Named<TextBox>("Nachrichtentext").Text?.Contains("Synthetische Offline-Kopie · UID 1") == true,
            "Der Text einer vor dem Neustart nie geöffneten Nachricht fehlt.");
        Require(transport.NetworkCalls == 0 && transport.OpenCalls == 0 && transport.Executed.Count == 0,
            "Der Offline-Neustart versuchte einen Serverabruf oder eine Serveränderung.");
        Console.WriteLine("BESTANDEN · Neustart im Offline-Modus, Blättern und nie zuvor geöffneter Nachrichtentext direkt im Posteingang.");

        Click(window, MainMenuInput.Command(window, "Online gehen"));
        await ExpectAsync(() => fetch.IsEnabled, "Verbindungsmodus konnte nicht gewechselt werden.");
        list.SelectedItem = list.Items.OfType<OfflineMailHeader>().Single(item => item.Summary.AccountId == first.Id && item.Summary.Uid == 2);
        await ExpectAsync(() => Named<TextBox>("Nachrichtentext").Text?.Contains("Synthetische Offline-Kopie · UID 2") == true &&
            transport.Executed.Count == 1, "Bei wiederhergestellter Verbindung wurde die vorige lokale Nachricht nicht als gelesen markiert.");
        Require(transport.NetworkCalls == 0 && transport.Executed[0].Mailbox.AccountId == first.Id &&
            transport.Executed[0].Uids.SequenceEqual([1u]), "Der Wechsel löste einen Neuabruf oder einen falschen Schreibzugriff aus.");
        Console.WriteLine("BESTANDEN · Bestätigter Lesestatus nach Wiederverbinden ohne erneuten Nachrichtenabruf.");
    }

    private sealed class CacheMailbox : SimulatedMailbox, IOfflineMailboxTransport
    {
        public bool NoNetwork { get; init; }
        public int OpenCalls { get; private set; }
        public int BodyCopies { get; private set; }

        protected override void CheckNetwork()
        {
            base.CheckNetwork();
            if (NoNetwork) throw new InvalidOperationException("Im Neustarttest ist kein Mailserver erreichbar.");
        }

        public Task<IOfflineMailboxSource> OpenOfflineSourceAsync(AccountConfig account, string path,
            CancellationToken token, CertificateConsentPrompt? prompt = null)
        {
            CheckNetwork();
            OpenCalls++;
            return Task.FromResult<IOfflineMailboxSource>(new Source(this));
        }

        private sealed class Source(CacheMailbox owner) : IOfflineMailboxSource
        {
            public uint UidValidity => 13;

            public Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token)
            {
                owner.BodyCopies++;
                return Task.FromResult<OfflineMailBody?>(new(new($"Synthetische Offline-Kopie · UID {item.Uid}", true), null));
            }

            public Task<uint[]> InventoryAsync(CancellationToken token) => throw new InvalidOperationException("Kein Vollabgleich erwartet.");
            public Task<MailSummary[]> SummariesAsync(uint[] uids, CancellationToken token) => throw new InvalidOperationException("Keine zweite Übersicht erwartet.");
            public Task<byte[]?> AttachmentAsync(MailSummary item, MailAttachmentInfo attachment, OfflineLimits limits, CancellationToken token) =>
                throw new InvalidOperationException("Kein separater Anhangabruf erwartet.");
            public void Dispose() { }
        }
    }
}
