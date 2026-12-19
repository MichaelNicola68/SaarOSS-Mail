// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

if (args is ["--offline-leistung", var measurementDirectory])
    return await OfflineChecks.MeasureAsync(measurementDirectory);
if (args is ["--offline"])
    return await OfflineChecks.RunAsync();
if (args is ["--offline-pruefprozess", var syntheticDatabase, var syncMarker])
    return await OfflineChecks.RunInterruptedWriterAsync(syntheticDatabase, syncMarker);
if (args is ["--regeln-leistung"]) return MailRuleChecks.Measure();
if (args is ["--regeln"]) return await MailRuleChecks.RunAsync();

var failed = 0;
var count = 0;
var directory = Directory.CreateTempSubdirectory("saaross-core-");
try
{
    var path = Path.Combine(directory.FullName, "Test.saarossbak");
    var password = "nur-synthetisch-2026"u8.ToArray();
    var backup = new ProfileBackup(DateTimeOffset.UtcNow,
        Accounts: [new() { Id = "test-1", Email = "lokal@example.invalid", DisplayName = "Testkonto" }],
        Settings: new() { AutoRefreshMinutes = 15 });
    var hash = ProfileBackupFile.SaveNew(path, backup, password);
    var data = File.ReadAllBytes(path);
    Check("Portables Backup enthält die ausgewählten Bereiche nach Entschlüsselung", () =>
        ProfileBackupFile.Read(path, password) is { Accounts: [{ Email: "lokal@example.invalid" }], Settings.AutoRefreshMinutes: 15 });
    Check("SHA-256 stimmt mit der fertigen Datei überein", () => hash == Convert.ToHexString(SHA256.HashData(data)));
    Check("E-Mail-Adresse steht nicht im Klartext in der Sicherungsdatei", () => data.AsSpan().IndexOf("lokal@example.invalid"u8) < 0);
    Check("Altes Layout behält Lesebereich und Spaltenwerte und startet hell", () =>
        JsonSerializer.Deserialize<UiLayoutSettings>("""{"ReaderPosition":"Right","MessageColumnWidths":[54,125,275,126,76,56,60]}""")!.Normalize()
            is { ReaderPosition: "Right", Appearance.Mode: AppearanceMode.Light, MessageColumnWidths: [_, _, 275, ..] });
    Check("Beschädigte Darstellungswerte setzen andere Layoutwerte nicht zurück", () =>
        JsonSerializer.Deserialize<UiLayoutSettings>("""{"ReaderPosition":"Hidden","Appearance":{"Mode":99,"InterfaceSize":"groß","Accent":[],"ReaderSize":19}}""")!.Normalize()
            is { ReaderPosition: "Hidden", Appearance: { Mode: AppearanceMode.Light, InterfaceSize: 13, Accent: "#1769AA", ReaderSize: 19 } });
    Check("Automatisches Design unterscheidet dunkles Windows und Windows-Kontrastmodus", () =>
        new AppearanceSettings { Mode = AppearanceMode.System } is var systemAppearance &&
        systemAppearance.Resolve(new(true, false)) == AppearanceMode.Dark &&
        systemAppearance.Resolve(new(true, true)) == AppearanceMode.HighContrast &&
        systemAppearance.Resolve(new(false, false)) == AppearanceMode.Light);
    Check("RGB-Kontrastanpassung sichert die Lesbarkeit einer hellen eigenen Farbe", () =>
        RgbColor.TryParse("#FFFFFF", out var white) && RgbColor.TryParse("#FFFFCC", out var lightYellow) &&
        Math.Abs(white.ContrastWith(new(0, 0, 0)) - 21d) < 0.0001 && lightYellow.WithContrast(4.5, white).ContrastWith(white) >= 4.5);
    Check("Verschlüsselte Profilsicherung erhält Darstellung und Spalten über den portablen Datenvertrag", () =>
    {
        var appearancePath = Path.Combine(directory.FullName, "darstellung.saarossbak");
        var settings = new UiLayoutSettings
        {
            ReaderPosition = "Right",
            Appearance = new() { Mode = AppearanceMode.Dark, Accent = "#008080", Font = "Prüfschrift", ReaderSize = 17,
                Visibility = new() { [MessageColumn.Recipient] = true, [MessageColumn.Size] = false } },
            TableColumns = [new(MessageColumn.Recipient, 1, 150), new(MessageColumn.Subject, 2, null)]
        };
        ProfileBackupFile.SaveNew(appearancePath, backup with { Layout = settings }, password);
        var roundTrip = ProfileBackupFile.Read(appearancePath, password).Layout!.Normalize();
        return roundTrip.ReaderPosition == "Right" && roundTrip.Appearance is { Mode: AppearanceMode.Dark, Accent: "#008080", Font: "Prüfschrift", ReaderSize: 17 } &&
            roundTrip.Appearance.Visibility[MessageColumn.Recipient] && !roundTrip.Appearance.Visibility[MessageColumn.Size] &&
            roundTrip.TableColumns.SequenceEqual(settings.TableColumns) && File.ReadAllBytes(appearancePath).AsSpan().IndexOf("#008080"u8) < 0;
    });
    Check("Falsches Kennwort wird abgelehnt", () =>
        Throws<AuthenticationTagMismatchException>(() => ProfileBackupFile.Read(path, "falsches-testkennwort"u8.ToArray())));
    var tampered = Path.Combine(directory.FullName, "manipuliert.saarossbak");
    var corrupt = (byte[])data.Clone();
    corrupt[^1] ^= 1;
    File.WriteAllBytes(tampered, corrupt);
    Check("Manipulierter Authentifizierungstag wird abgelehnt", () =>
        Throws<AuthenticationTagMismatchException>(() => ProfileBackupFile.Read(tampered, password)));
    corrupt = (byte[])data.Clone();
    corrupt[8] ^= 1;
    File.WriteAllBytes(tampered, corrupt);
    Check("Manipulierter Header wird abgelehnt", () =>
        Throws<AuthenticationTagMismatchException>(() => ProfileBackupFile.Read(tampered, password)));
    var partial = Path.Combine(directory.FullName, "unterbrochen.unvollstaendig");
    File.WriteAllBytes(partial, data[..^5]);
    Check("Abgeschnittene Sicherung wird abgelehnt", () => Throws<InvalidDataException>(() => ProfileBackupFile.Read(partial, password)));
    BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(36), int.MaxValue);
    File.WriteAllBytes(tampered, corrupt);
    Check("Manipulierte Größenangabe wird vor der Entschlüsselung abgelehnt",
        () => Throws<InvalidDataException>(() => ProfileBackupFile.Read(tampered, password)));
    Check("Vorhandene Sicherung bleibt beim erneuten Speichern unverändert", () =>
        Throws<IOException>(() => ProfileBackupFile.SaveNew(path, backup, password)) && File.ReadAllBytes(path).SequenceEqual(data));
    var cancelled = Path.Combine(directory.FullName, "abgebrochen.saarossbak");
    Check("Abgebrochener Export erzeugt keine fertige Sicherung", () =>
        Throws<OperationCanceledException>(() => ProfileBackupFile.SaveNew(cancelled, backup, password, new(canceled: true))) &&
        !File.Exists(cancelled));
    Check("Manipulierte Kontokennung wird als Pfadbestandteil abgewiesen", () =>
        Throws<InvalidDataException>(() => ProfileBackupFile.SaveNew(cancelled,
            backup with { Accounts = [new() { Id = "../fremd", Email = "lokal@example.invalid" }] }, password)));
    var other = Path.Combine(directory.FullName, "zweite.saarossbak");
    Check("Wiederholter Export verwendet frisches Salt und frische Nonce", () =>
    {
        ProfileBackupFile.SaveNew(other, backup, password);
        var second = File.ReadAllBytes(other);
        return !second.AsSpan(8, 16).SequenceEqual(data.AsSpan(8, 16)) &&
               !second.AsSpan(24, 12).SequenceEqual(data.AsSpan(24, 12));
    });

    var protector = new TestProtector();
    var transaction = new ProfileRestoreTransaction(directory.FullName, protector);
    byte[] before = "alter Stand"u8.ToArray();
    byte[] after = "neuer Stand"u8.ToArray();
    ProfileChange[] changes = [new(ProfileFile.Preferences, before, after), new(ProfileFile.Layout, null, after)];
    var preferences = Path.Combine(directory.FullName, "preferences.json");
    var layout = Path.Combine(directory.FullName, "ui-settings.json");
    var journal = Path.Combine(directory.FullName, "restore-pending.dat");
    File.WriteAllBytes(preferences, before);
    bool AtOriginal() => File.ReadAllBytes(preferences).SequenceEqual(before) && !File.Exists(layout) && !transaction.HasPending;
    Check("Zwischenfehler stellt ursprüngliche Dateien bytegenau wieder her", () =>
    {
        transaction.Queue(changes);
        return Throws<IOException>(() => transaction.ApplyQueued(checkpoint: index =>
        {
            if (index == 2) throw new IOException("Simulierter Schreibfehler");
        })) && AtOriginal();
    });
    Check("Abbruch während des Wiederherstellens entfernt bereits erzeugte Dateien", () =>
    {
        using var stop = new CancellationTokenSource();
        transaction.Queue(changes);
        return Throws<OperationCanceledException>(() => transaction.ApplyQueued(stop.Token, _ => stop.Cancel())) && AtOriginal();
    });
    Check("Neustart nach simulierter Unterbrechung stellt alten Stand wieder her", () =>
    {
        File.WriteAllBytes(journal, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new { Applying = true, Changes = changes })));
        File.WriteAllBytes(preferences, after);
        File.WriteAllBytes(layout, after);
        return transaction.ApplyQueued() == RestoreResult.Recovered && AtOriginal();
    });
    Check("Änderung nach der Vorschau führt zum Abbruch statt zum Überschreiben", () =>
    {
        transaction.Queue(changes);
        File.WriteAllText(preferences, "zwischenzeitlich geändert");
        var result = transaction.ApplyQueued() == RestoreResult.ProfileChanged &&
            File.ReadAllText(preferences) == "zwischenzeitlich geändert" && !File.Exists(layout) && !transaction.HasPending;
        File.WriteAllBytes(preferences, before);
        return result;
    });
    Check("Bestätigte Wiederherstellung wird vollständig angewendet", () =>
    {
        transaction.Queue(changes);
        return transaction.ApplyQueued() == RestoreResult.Applied && !transaction.HasPending &&
            File.ReadAllBytes(preferences).SequenceEqual(after) && File.ReadAllBytes(layout).SequenceEqual(after);
    });
    Check("Unbekannte Ziele werden bei der Wiederherstellung abgelehnt", () =>
        Throws<InvalidDataException>(() => transaction.Queue([new((ProfileFile)123, null, after)])));
}
finally
{
    directory.Delete(recursive: true);
}
Console.WriteLine($"{count - failed}/{count} plattformunabhängige Prüfungen bestanden.");
failed += await MailboxChecks.RunAsync();
failed += MailboxSelectionChecks.Run();
failed += MailboxActionTargetChecks.Run();
failed += await TrashPurgeChecks.RunAsync();
failed += await AccountChecks.RunAsync();
failed += await SmartFolderChecks.RunAsync();
failed += AddressBookChecks.Run();
failed += RichMailChecks.Run();
failed += OpenPgpChecks.Run();
failed += await OfflineChecks.RunAsync();
failed += await MailRuleChecks.RunAsync();
return failed == 0 ? 0 : 1;

void Check(string title, Func<bool> run)
{
    count++;
    bool passed = run();
    if (!passed) failed++;
    Console.WriteLine($"{(passed ? "BESTANDEN" : "FEHLER")}: {title}");
}

static bool Throws<T>(Action run) where T : Exception
{
    try { run(); return false; }
    catch (T) { return true; }
}

// Ephemerer Schlüssel nur zum Testen der Journaltransaktion ohne Windows-API.
sealed class TestProtector : ILocalDataProtector
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public byte[] Protect(byte[] plain)
    {
        var data = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0, 12));
        using var cipher = new AesGcm(_key, 16);
        cipher.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(28), data.AsSpan(12, 16));
        return data;
    }

    public byte[] Unprotect(byte[] data)
    {
        var plain = new byte[data.Length - 28];
        using var cipher = new AesGcm(_key, 16);
        cipher.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
        return plain;
    }
}
