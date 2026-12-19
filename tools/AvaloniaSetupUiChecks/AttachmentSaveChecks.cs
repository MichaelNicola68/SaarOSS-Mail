// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using SaarOSS.Mail.Services;
using static SetupWindowChecks;

internal static class AttachmentSaveChecks
{
    internal static async Task<int> RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("saaross-anhang-pruefung-");
        var sample = "%PDF-1.7\nSynthetische Formatprüfung"u8.ToArray();
        var path = Path.Combine(root.FullName, "Anhang.pdf");
        var inspected = AttachmentSafetyAnalyzer.Inspect("Anhang.pdf", "application/pdf", sample);
        await DesktopAttachmentSave.SaveAsync(path, sample, default);
        Require(inspected.DetectedFormat.Contains("PDF", StringComparison.OrdinalIgnoreCase) &&
            inspected.Sha256.Equals(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))), StringComparison.OrdinalIgnoreCase) &&
            !File.GetAttributes(path).HasFlag(FileAttributes.Hidden), "Format, Prüfsumme oder Sichtbarkeit der Zieldatei stimmen nicht.");
        if (OperatingSystem.IsWindows())
            Require(File.ReadAllText(path + ":Zone.Identifier").Contains("ZoneId=3"), "Windows-Herkunftskennzeichnung fehlt.");
        Console.WriteLine("BESTANDEN · Synthetischer Anhang sichtbar gespeichert, Format und SHA-256 stimmen, Windows-Herkunftskennzeichnung bleibt erhalten.");

        try { await DesktopAttachmentSave.SaveAsync(path, new byte[] { 1, 2 }, default); throw new InvalidOperationException("Bestehende Datei wurde überschrieben."); }
        catch (InvalidDataException) { }
        Require((await File.ReadAllBytesAsync(path)).SequenceEqual(sample), "Vorhandene Datei wurde verändert.");
        Console.WriteLine("BESTANDEN · Vorhandene Datei bleibt bytegleich.");

        var cancelled = Path.Combine(root.FullName, "Abgebrochen.pdf");
        using var request = new CancellationTokenSource();
        request.Cancel();
        try { await DesktopAttachmentSave.SaveAsync(cancelled, sample, request.Token); throw new InvalidOperationException("Abbruch wurde nicht beachtet."); }
        catch (OperationCanceledException) { }
        Require(!File.Exists(cancelled) && !Directory.EnumerateFiles(root.FullName, "*.part").Any(),
            "Abbruch hinterließ eine Zieldatei oder einen unvollständigen Download.");
        Console.WriteLine("BESTANDEN · Abgebrochene lokale Speicherung hinterlässt keine Teildatei.");
        return 0;
    }
}
