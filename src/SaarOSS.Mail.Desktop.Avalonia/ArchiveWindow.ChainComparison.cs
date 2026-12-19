// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    // Only compare bytes. Never import certificates or touch session approvals.
    internal static bool MatchesChainEnd(TlsEndpointSecurityState state, byte[] exportedDer) =>
        state.CertificatePresent && state.ObservedChainLength > 1 &&
        state.ChainEndSha256 is { Length: 64 } hash && exportedDer.Length is > 0 and <= 65536 &&
        string.Equals(hash, Convert.ToHexString(SHA256.HashData(exportedDer)), StringComparison.OrdinalIgnoreCase);

    private static void AddChainComparison(Window owner, StackPanel panel, TlsEndpointSecurityState state)
    {
        var result = Text("Optional kannst du das letzte sichtbare Zertifikat mit einem öffentlichen DER-Export deiner Schutzsoftware vergleichen. Keine Schlüsseldatei auswählen.", 12, "Muted", wrap: true);
        var compare = Button("Zertifikat vergleichen …", "Nur SHA-256 der ausgewählten DER-Datei vergleichen. Kein Import und keine Freigabe.", async () =>
        {
            try
            {
                var files = await owner.StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "Öffentliches Zertifikat im DER-Format auswählen",
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("DER-Zertifikat") { Patterns = ["*.der", "*.cer"] }]
                });
                if (files.Count == 0) return;
                result.Text = "Vergleich läuft …";
                await using var stream = await files[0].OpenReadAsync();
                var bytes = new byte[65537];
                var count = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, throwOnEndOfStream: false);
                result.Text = count is 0 or > 65536
                    ? "Keine gültige Dateigröße. Wähle einen öffentlichen DER-Export bis 64 KiB."
                    : MatchesChainEnd(state, bytes[..count])
                        ? "SHA-256 stimmt mit dem sichtbaren Kettenende überein. Das bestätigt weder die Vertrauenswürdigkeit noch den Sperrstatus. Keine Freigabe erteilt."
                        : "Keine Übereinstimmung. Prüfe, ob du den aktuellen DER-Export gewählt hast. Bei Unsicherheit die Verbindung ablehnen.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
                InvalidOperationException or OperationCanceledException or System.Runtime.InteropServices.COMException)
            {
                result.Text = "Vergleich nicht möglich. Prüfe die Datei und die Leseberechtigung.";
            }
        });
        panel.Children.Add(compare);
        panel.Children.Add(result);
    }
}
