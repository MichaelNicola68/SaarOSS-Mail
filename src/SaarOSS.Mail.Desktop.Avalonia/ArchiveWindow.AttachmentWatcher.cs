// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private async Task ShowAttachmentsAsync(Window owner, ReaderSecurity? reader)
    {
        if (reader?.Message is not { HasAttachments: true } message)
        {
            await ComposeMessageAsync(owner, "SaarOSS Anhang-Wächter", "Für die geöffnete Nachricht sind keine Anhänge erfasst.");
            return;
        }
        var archive = _archive;
        var protectedMessage = _pgpReader == message.Identity;
        var account = _liveAccounts.FirstOrDefault(item => item.Id == message.AccountId && !item.Paused);
        var connection = archive is null && CanConnect && account is not null ? _transport as ReadOnlyMailTransport : null;
        var parts = message.Attachments;
        var list = new ListBox
        {
            ItemsSource = parts.Length == 0 ? message.AttachmentNames :
                parts.Select(part => $"{DisplayAddress(part.OriginalFileName)} · {part.MimeType} · {part.EncodedSize:N0} Byte laut Metadaten").ToArray(),
            SelectedIndex = 0
        };
        Configure(list, "Anhänge der Nachricht", "Einzelne Datei für die lokale Prüfung auswählen.");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var info = Text("Dateiinhalt ungeprüft. Dateiname, Dateityp und Größe stammen aus Mail-Metadaten.", 12, "Info", wrap: true);
        var report = Text("", 12, "Muted", wrap: true);
        var details = Section("Technische Einzelheiten", new ScrollViewer
        {
            MaxHeight = 170, Content = report, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        details.IsExpanded = false;
        var dialog = ComposeDialog("SaarOSS Mail · Anhang-Wächter", 740, 555);
        CancellationTokenSource? active = null;
        dialog.Closed += (_, _) => active?.Cancel();
        var start = DescribedButton("Datei prüfen und speichern …", "Speicherort auswählen und ausschließlich diesen Anhang prüfen.");
        var stop = Button("Vorgang abbrechen", "Laufende Übertragung oder Speicherung abbrechen.", () => Run(() => active?.Cancel()));
        var close = Button("Schließen", "Den Anhang-Wächter schließen.", () => Run(dialog.Close));
        close.IsCancel = true;
        start.Click += async (_, _) => await SaveAsync();
        ToolTip.SetShowOnDisabled(start, true);
        list.SelectionChanged += (_, _) => Availability();
        Availability();
        var metadata = Button("Dateiangaben anzeigen …", "Den vorhandenen Namen und die verfügbaren Metadaten lokal anzeigen.", async () =>
        {
            var index = list.SelectedIndex;
            if (index < 0 || index >= list.ItemCount) return;
            var text = parts.Length == 0 ? DisplayAddress(message.AttachmentNames[index]) + "\nWeitere Metadaten sind nicht gespeichert."
                : $"{DisplayAddress(parts[index].OriginalFileName)}\nTyp laut Nachricht · {DisplayAddress(parts[index].MimeType)}\nGröße laut Nachricht · {parts[index].EncodedSize:N0} Byte";
            await ComposeMessageAsync(dialog, "Dateiangaben", text);
        });
        metadata.IsEnabled = list.SelectedIndex >= 0;
        list.SelectionChanged += (_, _) => metadata.IsEnabled = list.SelectedIndex >= 0;
        SetActionContext(list, metadata, start, stop);
        SelectContextRow(list);
        dialog.Content = StackGrid("Auto,*,Auto,Auto,Auto",
            Text("Es werden keine Anhänge automatisch geöffnet. Die lokale Formaterkennung ist kein Virenscan.", wrap: true),
            list, info, details, ComposeBar(start, stop, close));
        ((Control)dialog.Content).Margin = new Thickness(14);
        await dialog.ShowDialog(owner);

        void Availability()
        {
            var known = list.SelectedIndex >= 0 && list.SelectedIndex < parts.Length;
            start.IsEnabled = active is null && known && (archive is not null || connection is not null) &&
                AttachmentSafetyAnalyzer.IsSizeWithinLimit(parts[list.SelectedIndex].EncodedSize) &&
                (archive is not null || parts[list.SelectedIndex].EncodedSize > 0);
            stop.IsEnabled = active is not null;
            close.IsEnabled = active is null;
            ToolTip.SetTip(start, start.IsEnabled ? "Speicherort wählen. Nur diese Datei wird geprüft und nach Freigabe gespeichert." :
                "Dateiinhalte stehen nur im verbundenen Konto oder in einer Offline-Sicherung mit gespeicherten Anhängen zur Verfügung. Größenlimits bleiben aktiv.");
        }

        async Task SaveAsync()
        {
            if (active is not null || !start.IsEnabled) return;
            var part = parts[list.SelectedIndex];
            var safeName = AttachmentSafetyAnalyzer.SanitizeFileName(part.OriginalFileName);
            using var request = archive is null ? CancellationTokenSource.CreateLinkedTokenSource(_network.Token) : new CancellationTokenSource();
            active = request;
            Availability();
            byte[]? bytes = null;
            try
            {
                var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Anhang als neue Datei speichern", SuggestedFileName = safeName, ShowOverwritePrompt = false
                });
                if (file is null) return;
                var path = DesktopAttachmentSave.CheckedNewPath(file.TryGetLocalPath() ?? "");
                request.Token.ThrowIfCancellationRequested();
                if (protectedMessage)
                {
                    bytes = await LoadPgpAttachmentAsync(dialog, message.Identity, part, request.Token);
                    if (bytes is null) return;
                }
                else if (archive is not null)
                {
                    if (!ReferenceEquals(_archive, archive)) throw new IOException("Die Offline-Sicherung ist nicht mehr geöffnet.");
                    await _storeAccess.WaitAsync(request.Token);
                    try
                    {
                        bytes = await Task.Run(() => archive.Store.Attachment(message.Identity, part.PartSpecifier)?.Content,
                            request.Token);
                    }
                    finally { _storeAccess.Release(); }
                    if (bytes is null) throw new IOException("Dieser Dateiinhalt ist in der Offline-Sicherung nicht gespeichert.");
                }
                else
                {
                    if (connection is null || account is null || !CanConnect) throw new IOException("Das aktive Konto ist offline.");
                    info.Text = "Anhang wird lesend geladen …";
                    bytes = await connection.ReadAttachmentAsync(account, message.Identity, part,
                        new Progress<AttachmentDownloadProgress>(item =>
                        {
                            if (active == request) info.Text = $"Anhang wird geladen · {item.BytesTransferred:N0} Byte";
                        }), request.Token, CertificatePromptFor(dialog, account.Email));
                }
                if (!AttachmentSafetyAnalyzer.IsSizeWithinLimit(bytes.LongLength)) throw new InvalidDataException("Die Datei überschreitet 20 MiB.");
                var inspection = await Task.Run(() => AttachmentSafetyAnalyzer.Inspect(part.OriginalFileName, part.MimeType, bytes), request.Token);
                report.Text = $"{inspection.DetectedFormat}\n{inspection.Size:N0} Byte\nSHA-256 {inspection.Sha256}\n{string.Join("\n", inspection.Findings)}";
                if (!await ComposeConfirmAsync(dialog, "Speicherung bestätigen",
                    $"{safeName} · {inspection.DetectedFormat}\n{string.Join("\n", inspection.Findings)}\n\nDer Befund ist kein Virenscan.",
                    "Datei speichern")) return;
                if (protectedMessage) await DesktopAttachmentSave.SaveProtectedExportAsync(path, bytes, request.Token);
                else await DesktopAttachmentSave.SaveAsync(path, bytes, request.Token);
                info.Text = OperatingSystem.IsWindows() ? "Datei mit Windows-Herkunftskennzeichnung gespeichert. Virenscan nicht bestätigt."
                    : "Datei gespeichert. Für dieses System wurde kein Virenscan bestätigt.";
            }
            catch (OperationCanceledException) { info.Text = "Anhangsvorgang abgebrochen."; }
            catch (Exception error) when (ComposeProblem(error)) { info.Text = UserMessageFormatter.ToGerman(error); }
            finally
            {
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
                active = null;
                if (dialog.IsVisible) Availability();
            }
        }
    }
}
