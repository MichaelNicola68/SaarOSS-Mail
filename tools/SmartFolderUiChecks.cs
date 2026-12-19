// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SaarOSS.Mail;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

internal static partial class Program
{
    private static MainWindow CreateSmartTestWindow(SmartMailboxFixture fixture) =>
        (MainWindow)Activator.CreateInstance(typeof(MainWindow), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [fixture, fixture], culture: null)!;

    private static void PrepareSmartProfile()
    {
        Directory.CreateDirectory(PrivacyInventory.ProfileDirectory);
        File.WriteAllText(Path.Combine(PrivacyInventory.ProfileDirectory, "accounts.json"), JsonSerializer.Serialize(new AccountConfig[]
        {
            new() { Id = "smart-ui-A", DisplayName = "Testpostfach A", Email = "a@example.invalid", Color = "#1769AA", DefaultSender = true },
            new() { Id = "smart-ui-B", DisplayName = "Testpostfach B", Email = "b@example.invalid", Color = "#267451" },
            new() { Id = "smart-ui-P", DisplayName = "Testpostfach pausiert", Email = "p@example.invalid", Paused = true }
        }));
    }

    private static async Task CheckSmartInput(MainWindow main, SmartMailboxFixture fixture, string folder)
    {
        var log = Path.Combine(folder, "smart-eingaben.log");
        main.WindowState = WindowState.Maximized;
        await Layout(main);
        var list = Find<ListBox>(main, "SmartFolderList");
        var grid = Find<DataGrid>(main, "MessageList");
        var status = Find<TextBlock>(main, "SmartScopeLabel");
        var header = (CheckBox)grid.Columns[0].Header;
        var smartPanel = Find<Expander>(main, "SmartFolderPanel");
        var accountPanel = Find<Expander>(main, "AccountNavigationPanel");
        var accountHeader = Descendants<System.Windows.Controls.Primitives.ToggleButton>(accountPanel).First();
        await NativeWindowInput.ClickAsync(main, accountHeader);
        Check("Kontennavigation lässt sich unabhängig von den Smart-Ordnern einklappen",
            !accountPanel.IsExpanded && smartPanel.IsExpanded);
        await NativeWindowInput.ClickAsync(main, accountHeader);
        await Folder("Alle Posteingänge");
        await WaitForAccount(() => grid.Items.Count == 40, "40 Übersichten im gemeinsamen Posteingang");
        Check("Gemeinsamer Posteingang lädt nur aktive Konten", Rows().Select(row => row.AccountId).Distinct().Count() == 2 &&
            fixture.Access.All(entry => entry.Account != "smart-ui-P" && entry.Path is "INBOX" or "(Liste)"));
        Check("Neueste Nachrichten zuerst, gleiche UIDs pro Konto bleiben getrennt und Kontenfarben sind sichtbar",
            Rows().First().AccountId == "smart-ui-B" && Rows().First().Uid == 1 &&
            Rows().Count(row => row.Uid == 1) == 2 && Rows().Any(row => row.AccountAccent == "#267451") &&
            grid.Columns.Any(column => Equals(column.Header, "Konto / Ordner") && column.Visibility == Visibility.Visible));

        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-B", 1));
        await WaitForAccount(() => Find<TextBox>(main, "ReaderBody").Text.Contains("Konto B / INBOX / 1"), "Lesebereich öffnet tatsächliches Konto B");
        Check("Lesebereich nutzt Konto, Ordner, UIDVALIDITY und UID der geöffneten Zeile",
            fixture.LoadedMessages.Last() == new MessageIdentity(new("smart-ui-B", "INBOX", 16), 1) &&
            Find<TextBlock>(main, "ReaderDate").Text.Contains("Testpostfach B / INBOX"));
        var compose = await Open<ComposeWindow>(main, Find<Button>(main, "ReplyButton"));
        Check("Antwort schlägt das empfangende Konto B auch bei Standard-Absender A vor",
            Descendants<ComboBox>(compose).Any(box => box.SelectedItem is AccountConfig { Id: "smart-ui-B" }));
        compose.Close();
        await WaitForAccount(() => !compose.IsVisible, "Antwortfenster geschlossen");

        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-A", 2), 0x11);
        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-B", 2), 0x11);
        Check("Strg-Klick wählt kontoübergreifend, ohne die Reader-Nachricht einzubeziehen",
            Chosen().Length == 2 && Chosen().All(item => item.Uid == 2) && header.IsChecked is null);
        await NativeWindowInput.ClickAsync(main, Find<Button>(main, "LoadOlderButton"));
        await WaitForAccount(() => grid.Items.Count == 60, "Ältere Nachrichten beider Konten geladen");
        Check("Nachladen erhält Auswahl und sortiert beide Posteingänge", Chosen().Length == 2 && Rows().Zip(Rows().Skip(1)).All(pair => pair.First.Date >= pair.Second.Date));
        await NativeWindowInput.KeyAsync(main, 0x1B);
        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-B", 1), 0x11);
        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-A", 2), 0x10);
        Check("Umschalt-Klick beachtet die gemeinsame Tabellenreihenfolge", Chosen().Length == 4);
        await NativeWindowInput.KeyAsync(main, 0x41, 0x11);
        Check("Strg+A markiert alle geladenen Zeilen über beide Konten", Chosen().Length == 60 && header.IsChecked == true);
        await NativeWindowInput.ClickAsync(main, header);
        Check("Kopf-Kontrollkästchen hebt die Auswahl im gemeinsamen Posteingang auf", Chosen().Length == 0 && header.IsChecked == false);

        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-A", 2), 0x11);
        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-B", 2), 0x11);
        fixture.UnclearAccountB = true;
        var confirmation = await OpenWindow(main, Find<Button>(main, "ArchiveButton"), "Kontoübergreifende Serveraktion bestätigen");
        var preview = Descendants<TextBox>(confirmation).Single();
        Check("Kontoübergreifende Bestätigung zeigt beide tatsächlichen Zielordner und getrennte Anzahlen",
            preview.Text.Contains("Archiv-A · 1") && preview.Text.Contains("Archiv-B · 1") && fixture.Changes.Count == 0);
        await NativeWindowInput.ClickAsync(confirmation, ButtonByText(confirmation, "Aktion ausführen"));
        await WaitForAccount(() => Application.Current.Windows.Cast<Window>().Any(window => window.Title == "Ergebnis der Serveraktion" && window.IsVisible),
            "Ergebnis der gemischten Aktion");
        var result = Application.Current.Windows.Cast<Window>().Single(window => window.Title == "Ergebnis der Serveraktion" && window.IsVisible);
        var outcome = Descendants<TextBox>(result).Single().Text;
        Check("Teilergebnis meldet den erfolgreichen und den unklaren Vorgang je Konto ohne Wiederholung",
            fixture.Changes.Count == 2 && fixture.Changes.All(change => change.Source.Uids.SequenceEqual([2u]) &&
                change.Target?.Path == $"Archiv-{change.Account.Last()}") &&
            outcome.Contains("Archiv-A · 1 bestätigt") && outcome.Contains("Archiv-B · 0 bestätigt · 0 fehlend · 1 unklar"));
        await NativeWindowInput.ClickAsync(result, ButtonByText(result, "Schließen"));
        fixture.UnclearAccountB = false;

        var search = await OpenWindow(main, Find<Button>(main, "SmartSearchButton"), "Suche und Kontenfilter");
        var all = Descendants<CheckBox>(search).Single(box => Equals(box.Content, "Alle Konten einbeziehen"));
        all.IsChecked = false;
        Descendants<CheckBox>(search).Single(box => box.Content is TextBlock block && block.Text.StartsWith("Testpostfach A")).IsChecked = true;
        Descendants<TextBox>(search).Single(box => AutomationProperties.GetName(box) == "Empfänger enthält").Text = "empfaenger-a@";
        await NativeWindowInput.ClickAsync(search, ButtonByText(search, "Lokal anwenden"));
        await WaitForAccount(() => grid.Items.Count == 29, "Lokaler Empfänger- und Kontenfilter");
        Check("Lokale Suche filtert geladene Nachrichten und löst keine Serversuche aus",
            Rows().All(row => row.AccountId == "smart-ui-A") && fixture.Searches.Count == 0 && status.Text.Contains("Lokal"));
        confirmation = await OpenWindow(main, Find<Button>(main, "SmartServerSearchButton"), "Auf Mailservern suchen");
        await NativeWindowInput.KeyAsync(confirmation, 0x1B);
        Check("Abbruch startet keine IMAP-Suche", fixture.Searches.Count == 0);
        confirmation = await OpenWindow(main, Find<Button>(main, "SmartServerSearchButton"), "Auf Mailservern suchen");
        await NativeWindowInput.ClickAsync(confirmation, ButtonByText(confirmation, "Serversuche starten"));
        await WaitForAccount(() => fixture.Searches.Count == 1 && status.Text.Contains("Begrenzte Suche"), "Begrenzte Serversuche");
        Check("Ausdrücklich bestätigte Serversuche erreicht nur das ausgewählte Konto und dessen tatsächlichen Ordner",
            fixture.Searches.Single() is { Account: "smart-ui-A", Path: "INBOX", Criterion.Recipient: "empfaenger-a@" });
        await NativeWindowInput.ClickAsync(main, Find<Button>(main, "SmartLocalResultsButton"));

        fixture.FailAccountB = true;
        await Folder("Alle Nachrichten");
        await WaitForAccount(() => !Find<Button>(main, "CancelSmartLoadButton").IsVisible, "Teilabruf abgeschlossen");
        Check("Fehler in Konto B lässt vorher geladene Treffer beider Konten sichtbar und benannt",
            Rows().Any(row => row.AccountId == "smart-ui-A") && Rows().Any(row => row.AccountId == "smart-ui-B") &&
            (status.ToolTip as string)?.Contains("Testpostfach B / INBOX") == true);
        fixture.FailAccountB = false;
        fixture.DelayAccountB = true;
        await NativeWindowInput.ClickAsync(main, Find<Button>(main, "RefreshButton"));
        await WaitForAccount(() => fixture.Delayed, "Synthetischer verzögerter Abruf");
        await NativeWindowInput.ClickAsync(main, Find<Button>(main, "CancelSmartLoadButton"));
        await WaitForAccount(() => !Find<Button>(main, "CancelSmartLoadButton").IsVisible, "Smart-Abrufabbruch");
        Check("Mausabbruch erhält geladene Übersichten und markiert ungeprüfte Quellen", grid.Items.Count > 0 &&
            (status.ToolTip as string)?.Contains("Abgebrochen") == true);
        fixture.DelayAccountB = false;

        await Folder("Alle Papierkörbe");
        await WaitForAccount(() => grid.Items.Count == 6, "Gemeinsamer Papierkorb");
        Check("Gemeinsamer Papierkorb zeigt bestätigte Serverordner und keine Schaltfläche für endgültiges Löschen",
            Rows().All(row => row.FolderPath == "Trash") && !Find<Button>(main, "EmptyTrashButton").IsVisible);
        await NativeWindowInput.ClickAsync(main, await SubjectCell("smart-ui-A", 1), right: true);
        await WaitForAccount(() => grid.ContextMenu.IsOpen, "Kontextmenü im gemeinsamen Papierkorb");
        Check("Papierkorbmenü bietet Rückweg zum echten Ordner und keine endgültige Sammellöschung",
            grid.ContextMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Tatsächlichen Papierkorb öffnen")) &&
            grid.ContextMenu.Items.OfType<MenuItem>().All(item => !(item.Header?.ToString() ?? "").Contains("endgültig", StringComparison.OrdinalIgnoreCase)));
        await NativeWindowInput.KeyAsync(main, 0x1B);

        var edit = await OpenWindow(main, ButtonByText(main, "＋  Smart-Ordner"), "Smart-Ordner erstellen");
        Descendants<TextBox>(edit).Single(box => AutomationProperties.GetName(box) == "Name").Text = "Eigener Prüffilter";
        Descendants<TextBox>(edit).Single(box => AutomationProperties.GetName(box) == "Betreff enthält").Text = "Testnachricht 1";
        await NativeWindowInput.ClickAsync(edit, ButtonByText(edit, "Smart-Ordner speichern"));
        await WaitForAccount(() => list.Items.OfType<SmartFolder>().Any(item => item.Title == "Eigener Prüffilter") &&
            !Find<Button>(main, "CancelSmartLoadButton").IsVisible, "Eigener Smart-Ordner gespeichert");
        Check("Eigener Smart-Ordner ist bei erneutem Laden im Testprofil vorhanden",
            (await new MailPreferencesStore().LoadAsync()).SmartFolders is [{ Name: "Eigener Prüffilter" }]);
        var ownRow = await FolderRow("Eigener Prüffilter");
        var ownText = Descendants<TextBlock>(ownRow).Single(block => block.Text == "Eigener Prüffilter");
        await NativeWindowInput.ClickAsync(main, ownText, right: true);
        await WaitForAccount(() => ownText.ContextMenu.IsOpen, "Smart-Ordner-Kontextmenü");
        var writesBefore = fixture.Changes.Count;
        await NativeWindowInput.ClickAsync(main, ownText.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Smart-Ordner entfernen …")));
        await WaitForAccount(() => Application.Current.Windows.Cast<Window>().Any(window => window.Title == "Smart-Ordner entfernen" && window.IsVisible), "Entfernungsvorschau");
        var remove = Application.Current.Windows.Cast<Window>().Single(window => window.Title == "Smart-Ordner entfernen" && window.IsVisible);
        await NativeWindowInput.ClickAsync(remove, ButtonByText(remove, "Definition entfernen"));
        await WaitForAccount(() => !list.Items.OfType<SmartFolder>().Any(item => item.Title == "Eigener Prüffilter"), "Lokale Definition entfernt");
        Check("Entfernen eines virtuellen Ordners ändert keine Nachrichten und löscht nur die lokale Definition",
            fixture.Changes.Count == writesBefore && (await new MailPreferencesStore().LoadAsync()).SmartFolders.Length == 0);
        SaveImage(main, Path.Combine(folder, "gemeinsamer-posteingang.png"));

        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var index = (SmartMailboxIndex)typeof(MainWindow).GetField("_smartIndex", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(main)!;
        var started = Stopwatch.StartNew();
        var time = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        foreach (var id in new[] { "smart-ui-A", "smart-ui-B" })
        {
            var rows = Enumerable.Range(1, 5_000).Select(number => new MailSummary
            {
                AccountId = id, FolderPath = "INBOX", UidValidity = 17, Uid = (uint)number,
                Subject = $"Synthetische Übersichtszeile {number}", Date = time.AddSeconds(-number)
            }).ToArray();
            index.Apply(new(id, "INBOX"), new(rows, false, 17), append: false);
        }
        typeof(MainWindow).GetMethod("ApplySmartRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(main, null);
        grid.UpdateLayout();
        var drawTime = started.Elapsed.TotalMilliseconds;
        var realized = Descendants<DataGridRow>(grid).Count(row => row.Item is MailSummary);
        var heap = GC.GetTotalMemory(forceFullCollection: true) - heapBefore;
        Check("WPF zeigt 10.000 synthetische Zeilen virtualisiert an", grid.Items.Count == 10_000 && realized is > 0 and < 500);
        File.AppendAllText(log, FormattableString.Invariant($"LEISTUNG: WPF · 10.000 Zeilen · Aufbau und erstes Layout {drawTime:F2} ms · {realized} erzeugte visuelle Zeilen · zusätzlicher verwalteter Speicher {heap / (1024d * 1024):F2} MiB.\n"));

        MailSummary[] Rows() => grid.Items.OfType<MailSummary>().ToArray();
        MailSummary[] Chosen() => Rows().Where(row => row.IsBatchSelected).ToArray();
        async Task<FrameworkElement> SubjectCell(string account, uint uid)
        {
            var item = Rows().Single(message => message.AccountId == account && message.Uid == uid);
            grid.ScrollIntoView(item);
            await Layout(main);
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(item);
            return Descendants<DataGridCell>(row).Single(cell => Equals(cell.Column.Header, "Betreff"));
        }
        async Task<ListBoxItem> FolderRow(string title)
        {
            var item = list.Items.OfType<SmartFolder>().Single(folder => folder.Title == title);
            list.ScrollIntoView(item);
            await Layout(main);
            return (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
        }
        async Task Folder(string title) => await NativeWindowInput.ClickAsync(main, await FolderRow(title));
        void Check(string title, bool result)
        {
            File.AppendAllText(log, $"{(result ? "BESTANDEN" : "FEHLER")}: {title}\n");
            Require(result, "Smart-Ordner", title);
        }
    }
}

