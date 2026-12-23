// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static class OfflineChecks
{
    private static readonly OfflineLimits Limits = new();
    private static readonly OfflineFolder Inbox = new("synthetisch-konto-a", "synthetisch-posteingang", MailboxRole.Inbox);
    private static readonly MailAttachmentInfo Attachment = new("2", "synthetischer-name.txt", 32, "text/plain", "7bit");
    private const string Secret = "SynthetischeGeheimmarkeOffline027";

    internal static async Task<int> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("SaarOSS-offline-pruefung-").FullName;
        var protector = new TestProtector();
        var store = new OfflineMailStore(Path.Combine(root, "original"), protector);
        var sync = new OfflineSynchronizer(store);
        var failed = 0;
        var checks = 0;
        var source = new Source(Inbox, 1, [1, 2, 3]) { Attach = true };
        store.SetFolder(Inbox with { SaveAttachments = true });
        var configured = store.Folders().Single();

        var initial = await Sync(configured, source);
        Check("Erst-Abgleich speichert Übersicht, Nurtext und ausdrücklich ausgewählten Anhang", initial.Status == OfflineSyncState.Complete &&
            store.Statistics(true) is { Messages: 3, Attachments: 1 } && store.Body(Row(Inbox, 1, 1).Identity)?.SafeText?.Text.Contains(Secret) == true);
        var identity = Row(Inbox, 1, 1).Identity;
        Check("Anhang besitzt passende SHA-256-Prüfsumme und fehlende Teile bleiben unverfügbar",
            store.Attachment(identity, "2") is { } part && part.Sha256 == Convert.ToHexString(SHA256.HashData(part.Content)) && store.Attachment(identity, "3") is null);
        Check("Lokale Volltextsuche, Kontofilter, Metadatenfilter und Obergrenze", store.Search(new(Secret, Inbox.AccountId, Inbox.Path, Limit: 2)) is
            { Examined: 3, TotalMatches: 3, Messages.Length: 2 } && store.Search(new(Secret, IncludeBody: false)).TotalMatches == 0 &&
            store.Search(new("Betreff", Flagged: true)).TotalMatches == 1);
        Check("Keine Klartextmarke in Datenbank, Schlüsseldatei oder SQLite-Nebenprodukten",
            Directory.EnumerateFiles(Path.GetDirectoryName(store.DatabasePath)!).All(path =>
                File.ReadAllBytes(path).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Secret)) < 0 &&
                File.ReadAllBytes(path).AsSpan().IndexOf("synthetisch-posteingang"u8) < 0));

        source = new Source(Inbox, 1, [1, 2, 3, 4]) { Attach = true, Read = true };
        await Sync(configured, source);
        Check("Inkrementell: neuer Inhalt einmal geladen, vorhandene Flags aktualisiert", source.ContentCalls == 1 && source.AttachmentCalls == 0 &&
            store.Header(identity)?.Summary.IsRead == true && store.Statistics().Messages == 4);
        var otherAccount = Inbox with { AccountId = "synthetisch-konto-b" };
        var otherFolder = Inbox with { Path = "synthetisch-archiv", Role = MailboxRole.Archive };
        store.SetFolder(otherAccount);
        store.SetFolder(otherFolder);
        await Sync(otherAccount, new(otherAccount, 1, [1]));
        await Sync(otherFolder, new(otherFolder, 1, [1]));
        Check("Identische UID bleibt je Konto und Ordner getrennt", store.Statistics().Messages == 6 &&
            store.Search(new(AccountId: otherAccount.AccountId)).TotalMatches == 1);
        var archiveQuery = new OfflineSearch(Limit: 1, IncludeBody: false);
        var pageIds = new HashSet<MessageIdentity>();
        OfflineArchiveCursor? archiveCursor = null;
        var validArchivePaging = true;
        for (var index = 0; index < 6; index++)
        {
            var page = store.BrowseArchive(archiveQuery, archiveCursor, null);
            if (page is not { TotalMatches: 6, Messages.Length: 1 } || !pageIds.Add(page.Messages[0].Summary.Identity))
            {
                validArchivePaging = false;
                break;
            }
            archiveCursor = OfflineArchiveCursor.From(page.Messages[0].Summary);
        }
        Check("Offline-Archivseiten behalten UIDs mit gleichem Datum über mehrere Konten und Ordner",
            validArchivePaging && pageIds.Count == 6 && store.BrowseArchive(archiveQuery, archiveCursor, null).Messages.Length == 0);
        Check("Offline-Archivseiten grenzen Smart-Ordner auf Konto und tatsächlichen Pfad ein",
            store.BrowseArchive(archiveQuery, null, new HashSet<OfflineFolderScope> { new(otherFolder.AccountId, otherFolder.Path) })
                is { TotalMatches: 1, Messages: [{ Summary.FolderPath: "synthetisch-archiv" }] } &&
            store.BrowseArchive(archiveQuery, null, new HashSet<OfflineFolderScope>()).TotalMatches == 0);

        await Sync(configured, new(Inbox, 2, [1]));
        Check("UIDVALIDITY-Wechsel hält alte Kopie getrennt und kennzeichnet sie als veraltet",
            store.Search(new(AccountId: Inbox.AccountId, Folder: Inbox.Path)).Messages.Count(item => item.Stale) == 4 &&
            store.Header(Row(Inbox, 2, 1).Identity) is { Availability: OfflineAvailability.Content });
        var interrupted = await ThrowsAsync<IOException>(() => Sync(configured, new(Inbox, 2, [1, 2]) { Cut = true }));
        var incomplete = await ThrowsAsync<InvalidDataException>(() => Sync(configured, new(Inbox, 2, [1, 2]) { Incomplete = true }));
        var changing = await Sync(configured, new(Inbox, 2, [1]) { Changing = true });
        Check("Verbindungsabbruch und unvollständige Antwort erhalten Kopien; geänderter Bestand bleibt teilweise",
            interrupted && incomplete && changing.Status == OfflineSyncState.Partial && store.Body(identity) is not null);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            Check("Abbruch verhindert neue Offline-Schreibtransaktionen", await ThrowsAsync<OperationCanceledException>(() =>
                Sync(configured, new(Inbox, 2, [1, 2]), cancellation.Token)) && store.Header(Row(Inbox, 2, 2).Identity) is null);
        }

        var argsChecked = false;
        OfflineNetwork.SetOffline(true);
        try
        {
            Check("Manueller Offline-Modus ruft den IMAP-Transport gar nicht auf", await ThrowsAsync<InvalidOperationException>(async () =>
                await sync.RunAsync(configured, Limits, _ => { argsChecked = true; return Task.FromResult<IOfflineMailboxSource>(source); }, null, default)) && !argsChecked);
        }
        finally { OfflineNetwork.SetOffline(false); }

        var pgp = Row(otherFolder, 1, 2);
        store.BeginSync(otherFolder.AccountId, otherFolder.Path, 1, 2);
        var protectedName = "nur-synthetische-cipher-bytes"u8.ToArray();
        store.SaveBatch(otherFolder.AccountId, otherFolder.Path, 1, [(pgp, new(null, null, protectedName))], Limits);
        var clearPgp = new SafeMessageContent(Secret, true) { OpenPgp = new(true, true, OpenPgpSignatureStatus.Invalid) };
        Check("OpenPGP speichert Rohdaten, blockiert entschlüsselte Kopien und zählt sie als nicht durchsuchbar",
            Throws<InvalidDataException>(() => store.SaveBatch(otherFolder.AccountId, otherFolder.Path, 1, [(pgp, new(clearPgp, null))], Limits)) &&
            store.Body(pgp.Identity)?.CipherMime?.SequenceEqual(protectedName) == true && store.Search(new(Secret, Folder: otherFolder.Path)) is
            { OpenPgpNotSearched: 1, TotalMatches: 1 });
        Check("Anhanggrößenlimit verändert keine vorhandene Kopie", Throws<IOException>(() =>
            store.SaveAttachment(identity, "2", [0, 1, 2], new() { MaximumOneAttachmentBytes = 1 }, default)) &&
            store.Attachment(identity, "2")?.Content.SequenceEqual("synthetischer-anhang"u8.ToArray()) == true);

        var path = Path.Combine(root, "Nachrichten.saarossoffline");
        var password = "Synthetische-gute-Pruefpassphrase-027".ToCharArray();
        var sha = store.SaveBackup(path, password);
        var preview = OfflineMailStore.InspectBackup(path, password, Path.Combine(root, "probe"));
        var restored = new OfflineMailStore(Path.Combine(root, "wiederhergestellt"), new TestProtector());
        restored.RestoreBackup(path, password, preview);
        Check("Separat verschlüsselte Sicherung, Vorschau, neuer lokaler Schlüssel und Konfliktschutz", preview.Sha256 == sha &&
            restored.Statistics(true) is { Messages: 8, Attachments: 1 } && restored.Body(identity)?.SafeText?.WasLoaded == true &&
            Throws<InvalidOperationException>(() => restored.RestoreBackup(path, password, preview)));
        Check("Falsches Sicherungskennwort wird abgewiesen", Throws<InvalidDataException>(() =>
            OfflineMailStore.InspectBackup(path, "Falsches-Sicherungskennwort".ToCharArray(), Path.Combine(root, "probe"))));
        var keyFile = Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, OfflineMailStore.KeyName);
        var displaced = keyFile + ".test";
        File.Move(keyFile, displaced);
        try
        {
            Check("Fehlende Schlüsseldatei wird ohne Datenverlust oder Regeneration gemeldet",
                Throws<InvalidDataException>(() => store.Folders()) && File.Exists(store.DatabasePath) && !File.Exists(keyFile));
        }
        finally { File.Move(displaced, keyFile); }
        Check("Falscher Profilschlüssel entschlüsselt die Datenbank nicht", Throws<CryptographicException>(() =>
            new OfflineMailStore(Path.GetDirectoryName(store.DatabasePath)!, new TestProtector()).Statistics()));

        var restoredDb = restored.DatabasePath;
        Execute(restoredDb, "UPDATE attachments SET data=randomblob(length(data))");
        Check("Manipulierter Anhang bleibt unlesbar", Throws<InvalidDataException>(() => restored.Attachment(identity, "2")));
        Execute(restoredDb, "UPDATE messages SET header=randomblob(length(header))");
        Check("Manipulierte Nachrichtenübersicht bleibt unlesbar", Throws<InvalidDataException>(() => restored.Header(identity)));
        Execute(restoredDb, "CREATE VIEW fremde_ansicht AS SELECT header FROM messages");
        Check("Zusätzliche Schemaobjekte werden vor dem Lesen abgelehnt", Throws<InvalidDataException>(() => restored.Statistics(true)));
        var cleanup = store.ReviewCleanup(Inbox.AccountId, Inbox.Path, false);
        var before = store.Statistics();
        await Sync(configured, new(Inbox, 2, [1, 2]));
        Check("Bereinigung nach geänderter Vorschau blockiert", Throws<InvalidOperationException>(() => store.Clear(cleanup)));
        cleanup = store.ReviewCleanup(Inbox.AccountId, Inbox.Path, false);
        store.Clear(cleanup);
        Check("Bereinigung bleibt auf bestätigten Ordner begrenzt und verwendet nur SQLite", cleanup.Messages == 6 &&
            store.Statistics().Messages == before.Messages + 1 - cleanup.Messages && store.Body(pgp.Identity) is not null);
        var rollbackFolder = otherFolder with { Path = "atomare-pruefung" };
        store.SetFolder(rollbackFolder);
        store.BeginSync(rollbackFolder.AccountId, rollbackFolder.Path, 1, 2);
        var firstWrite = Row(rollbackFolder, 1, 34);
        var rejected = Row(rollbackFolder, 1, 35);
        Check("Fehler in der zweiten Zeile rollt die erste Schreiboperation vollständig zurück",
            Throws<InvalidDataException>(() => store.SaveBatch(rollbackFolder.AccountId, rollbackFolder.Path, 1,
                [(firstWrite, new(new("Atomare Testzeile", true), null)), (rejected, new(clearPgp, null))], Limits)) &&
            store.Header(firstWrite.Identity) is null && store.Header(rejected.Identity) is null);
        Check("Erreichte Kontogrenze behält vorhandene Nachrichten und verwirft den neuen Schreibvorgang",
            Throws<IOException>(() => store.SaveBatch(rollbackFolder.AccountId, rollbackFolder.Path, 1,
                [(firstWrite, new(new(new string('t', 1024 * 1024 + 128), true), null))], new() { MaximumAccountBytes = 1024 * 1024 })) &&
            store.Header(firstWrite.Identity) is null && store.Body(pgp.Identity) is not null);
        Check("SQLite stellt den letzten bestätigten Stand nach hartem Ende eines synthetischen Schreibprozesses wieder her",
            await CheckInterruptedWriterAsync(store, root, pgp.Identity));

        var automatic = new OfflineMailStore(Path.Combine(root, "automatische-kopien"), protector);
        var pageSync = new OfflineSynchronizer(automatic);
        var mailbox = Inbox with { Enabled = false, UidValidity = 7, PageCopyOwner = "synthetischer IMAP-Zugang" };
        var newest = Row(mailbox, 7, 3);
        var removed = Row(mailbox, 7, 2);
        var older = Row(mailbox, 7, 1);
        var large = Row(mailbox, 7, 4);
        large.Size = Limits.MaximumMessageBytes + 1L;
        var pageSource = new Source(mailbox, 7, []);
        Task<bool> SavePage(OfflineFolder target, MailSummary[] rows, uint? before, uint? next, Source connection) =>
            pageSync.SaveDisplayedPageAsync(target, rows, before, next, Limits, _ => Task.FromResult<IOfflineMailboxSource>(connection), default);

        await SavePage(mailbox, [large, newest, removed], null, 2, pageSource);
        await SavePage(mailbox, [older], 2, null, pageSource);
        await SavePage(mailbox, [large, newest], null, 2, pageSource);
        var copyPage = automatic.ReadCurrentPage(newest.Identity.Mailbox, null, 10);
        Check("Normale Abrufseiten kopieren nur zugehörige Texte, auch bei einer großen Gesamtgröße der Mail",
            pageSource.ContentCalls == 4 && automatic.Statistics() is { Messages: 4, Attachments: 0, EnabledFolders: 0 } &&
            automatic.Body(large.Identity)?.SafeText?.WasLoaded == true &&
            copyPage.Messages.Select(row => row.Summary.Uid).SequenceEqual([4u, 3u, 1u]) && automatic.Header(removed.Identity)?.Stale == true);
        automatic.MarkRead(older.Identity);
        Check("Bestätigter Lesestatus bleibt an der exakten UID gespeichert",
            automatic.Header(older.Identity)?.Summary.IsRead == true && automatic.Header(newest.Identity)?.Summary.IsRead == false);
        Check("Automatische Kopien werden bei geändertem Zugang nicht überschrieben",
            await ThrowsAsync<InvalidOperationException>(() => SavePage(mailbox with { PageCopyOwner = "anderer Zugang" },
                [newest], null, null, pageSource)) && automatic.Body(newest.Identity)?.SafeText?.WasLoaded == true);

        var automaticBackup = Path.Combine(root, "Automatische-Kopien.saarossoffline");
        var automaticHash = automatic.SaveBackup(automaticBackup, password);
        var automaticPreview = OfflineMailStore.InspectBackup(automaticBackup, password, Path.Combine(root, "probe-auto"));
        var recoveredCopies = new OfflineMailStore(Path.Combine(root, "wiederhergestellt-auto"), new TestProtector());
        recoveredCopies.RestoreBackup(automaticBackup, password, automaticPreview);
        Check("Auch automatische Kopien lassen sich samt Lesestatus gesichert wiederherstellen",
            automaticPreview.Sha256 == automaticHash && recoveredCopies.Body(older.Identity)?.SafeText?.WasLoaded == true &&
            recoveredCopies.Header(older.Identity)?.Summary.IsRead == true);
        Console.WriteLine($"{checks - failed}/{checks} Offline-Prüfungen bestanden. Synthetisches Testprofil: {root}");
        return failed;

        Task<OfflineSyncOutcome> Sync(OfflineFolder target, Source fixture, CancellationToken token = default) =>
            sync.RunAsync(target, Limits, _ => Task.FromResult<IOfflineMailboxSource>(fixture), null, token);

        void Check(string title, bool works)
        {
            checks++;
            if (!works) failed++;
            Console.WriteLine($"{(works ? "BESTANDEN" : "FEHLER")}: {title}");
        }
    }

    private static async Task<bool> CheckInterruptedWriterAsync(OfflineMailStore store, string root, MessageIdentity identity)
    {
        var marker = Path.Combine(root, "schreibvorgang-begonnen.test");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Testprozesspfad fehlt.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(OfflineChecks).Assembly.Location);
        foreach (var argument in new[] { "--offline-pruefprozess", store.DatabasePath, marker }) info.ArgumentList.Add(argument);
        using var writer = Process.Start(info) ?? throw new InvalidOperationException("Synthetischer Schreibprozess konnte nicht gestartet werden.");
        var started = false;
        try
        {
            for (var attempt = 0; attempt < 150 && !writer.HasExited; attempt++)
            {
                if (File.Exists(marker)) { started = !writer.HasExited; break; }
                await Task.Delay(50);
            }
            if (!started || !File.Exists(store.DatabasePath + "-journal")) return false;
        }
        finally
        {
            if (!writer.HasExited) writer.Kill();
            await writer.WaitForExitAsync();
        }
        return store.Header(identity)?.Availability == OfflineAvailability.OpenPgp && store.Statistics(true).Messages == 3;
    }

    internal static async Task<int> RunInterruptedWriterAsync(string database, string marker)
    {
        var directory = Path.GetFullPath(Path.GetDirectoryName(database)!);
        if (!Path.GetFileName(Path.GetDirectoryName(directory)!).StartsWith("SaarOSS-offline-pruefung-", StringComparison.Ordinal) ||
            Path.GetFileName(directory) != "original" || Path.GetFileName(database) != OfflineMailStore.DatabaseName ||
            Path.GetFullPath(marker) != Path.Combine(Path.GetDirectoryName(directory)!, "schreibvorgang-begonnen.test")) return 1;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA synchronous=FULL; PRAGMA cache_size=3; BEGIN IMMEDIATE; UPDATE messages SET header=randomblob(131072);";
        command.ExecuteNonQuery();
        File.WriteAllText(marker, "Nur synthetischer Test ohne Commit");
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 1;
    }

    internal static async Task<int> MeasureAsync(string root)
    {
        foreach (var size in new[] { 10_000, 50_000, 100_000 })
        {
            var profile = Path.Combine(root, $"{size}-{Guid.NewGuid():N}");
            var watch = Stopwatch.StartNew();
            var store = new OfflineMailStore(profile, new TestProtector());
            store.SetFolder(Inbox);
            var init = watch.Elapsed.TotalSeconds;
            var source = new Source(Inbox, 1, Enumerable.Range(1, size).Select(uid => (uint)uid).ToArray());
            var synchronizer = new OfflineSynchronizer(store);
            watch.Restart();
            var result = await synchronizer.RunAsync(Inbox, Limits, _ => Task.FromResult<IOfflineMailboxSource>(source), null, default);
            var sync = watch.Elapsed.TotalSeconds;
            watch.Restart();
            var page = store.ReadPage(Inbox.AccountId, Inbox.Path, null, 40);
            var list = watch.Elapsed.TotalSeconds;
            watch.Restart();
            var search = store.Search(new(Secret, Inbox.AccountId, Inbox.Path));
            var searchTime = watch.Elapsed.TotalSeconds;
            watch.Restart();
            var archivePage = store.BrowseArchive(new(Limit: 100, IncludeBody: false), null, null);
            var archivePageTime = watch.Elapsed.TotalSeconds;
            watch.Restart();
            var archiveSearch = store.BrowseArchive(new(Secret, Limit: 100), null, null);
            var archiveSearchTime = watch.Elapsed.TotalSeconds;
            watch.Restart();
            var archiveBody = store.Body(archivePage.Messages[0].Summary.Identity);
            var archiveBodyTime = watch.Elapsed.TotalMilliseconds;
            var stats = store.Statistics();
            using var process = Process.GetCurrentProcess();
            var freePages = Convert.ToInt64(Execute(store.DatabasePath, "PRAGMA freelist_count"));
            var pageSize = Convert.ToInt64(Execute(store.DatabasePath, "PRAGMA page_size"));
            Execute(store.DatabasePath, "DROP INDEX message_folder; DROP INDEX message_account; DROP INDEX attachment_message;");
            var index = (Convert.ToInt64(Execute(store.DatabasePath, "PRAGMA freelist_count")) - freePages) * pageSize;
            Console.WriteLine(FormattableString.Invariant($"{size}; Initialisierung {init:F3} s; Transport und Speicherung {sync:F3} s; erste 40 {list:F3} s; Volltext {searchTime:F3} s; DB {stats.DiskBytes} B; Index {index} B; Anhänge {stats.AttachmentBytes} B; Peak-Prozessspeicher {process.PeakWorkingSet64} B"));
            Console.WriteLine(FormattableString.Invariant($"{size}; Archivseite 100 {archivePageTime:F3} s; Archiv-Volltext {archiveSearchTime:F3} s; gespeicherter Inhalt {archiveBodyTime:F2} ms"));
            if (result.Status != OfflineSyncState.Complete || page.Messages.Length != 40 || search.TotalMatches != size ||
                archivePage.Messages.Length != 100 || archiveSearch.TotalMatches != size || archiveBody?.SafeText?.WasLoaded != true) return 1;
        }
        return 0;
    }

    private static object? Execute(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); return false; }
        catch (T) { return true; }
    }

    private static bool Throws<T>(Action run) where T : Exception
    {
        try { run(); return false; }
        catch (T) { return true; }
    }

    internal static MailSummary Row(OfflineFolder folder, uint validity, uint uid) => new()
    {
        AccountId = folder.AccountId, FolderPath = folder.Path, UidValidity = validity, Uid = uid,
        Size = 512, Subject = "Synthetischer Betreff " + uid, Sender = "Isolierter Prüfabsender",
        SenderAddress = "saaross-test@example.invalid", Recipients = "saaross-test-ziel@example.invalid",
        Date = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero).AddSeconds(uid), IsFlagged = uid == 2
    };

    private sealed class Source(OfflineFolder folder, uint validity, uint[] inventory) : IOfflineMailboxSource
    {
        private int _inventories;
        public uint UidValidity => validity;
        public bool Attach { get; init; }
        public bool Read { get; init; }
        public bool Cut { get; init; }
        public bool Changing { get; init; }
        public bool Incomplete { get; init; }
        public int AttachmentCalls { get; private set; }
        public int ContentCalls { get; private set; }

        public Task<uint[]> InventoryAsync(CancellationToken token) => Task.FromResult(Changing && ++_inventories > 1 ? [] : inventory);
        public Task<MailSummary[]> SummariesAsync(uint[] uids, CancellationToken token)
        {
            if (Cut) throw new IOException("Simulierter Verbindungsabbruch");
            return Task.FromResult((Incomplete ? uids.Skip(1) : uids).Select(uid =>
            {
                var row = Row(folder, validity, uid);
                row.IsRead = Read;
                if (Attach && uid == 1) { row.Attachments = [Attachment]; row.AttachmentNames = [Attachment.OriginalFileName]; }
                return row;
            }).ToArray());
        }
        public Task<OfflineMailBody?> ContentAsync(MailSummary item, OfflineLimits limits, CancellationToken token)
        {
            ContentCalls++;
            return Task.FromResult<OfflineMailBody?>(new(new(Secret + " nur lokale synthetische Nachricht", true), null));
        }
        public Task<byte[]?> AttachmentAsync(MailSummary item, MailAttachmentInfo part, OfflineLimits limits, CancellationToken token)
        {
            AttachmentCalls++;
            return Task.FromResult<byte[]?>("synthetischer-anhang"u8.ToArray());
        }
        public void Dispose() { }
    }
}
