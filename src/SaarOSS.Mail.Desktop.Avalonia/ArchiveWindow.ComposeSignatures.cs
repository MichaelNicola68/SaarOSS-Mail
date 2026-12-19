// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static FilePickerFileType SignatureArchiveType => new("SaarOSS-Signatur mit eingebetteten Bildern") { Patterns = ["*.saarsig"] };
    private static FilePickerFileType SignatureHtmlType => new("HTML-Signatur") { Patterns = ["*.html", "*.htm"] };
    private static FilePickerFileType SignatureTextType => new("Nurtext-Signatur") { Patterns = ["*.txt"] };

    private async Task ManageSignaturesAsync(Window owner)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Signaturverwaltung", 815, 615);
        var info = Text("Signaturen werden geschützt in diesem Avalonia-Profil gespeichert.", 12, "Info", wrap: true);
        var list = new ListBox();
        Configure(list, "Gespeicherte Signaturen", "Eine lokale Signatur auswählen, bearbeiten, anzeigen oder exportieren.");
        var state = MailSignatureCatalog.Empty;
        var busy = false;
        var actions = ComposeBar();
        MailSignature? Selected() => list.SelectedIndex is var index && index >= 0 && index < state.Entries.Length ? state.Entries[index] : null;
        string AccountLabel(string? id) => id is null ? "Gemeinsam" : _liveAccounts.FirstOrDefault(account => account.Id == id)?.DisplayName ?? "Nicht verfügbares Konto";
        async Task ReloadAsync(Guid? selected = null)
        {
            state = await Task.Run(_composeStore.SignatureCatalog);
            list.ItemsSource = state.Entries.Select(item => $"{item.Name} · {AccountLabel(item.AccountId)} · " +
                (item.Document is null ? "Nurtext" : "HTML")).ToArray();
            list.SelectedIndex = selected.HasValue ? Array.FindIndex(state.Entries, item => item.Id == selected) : 0;
        }

        async Task ExecuteAsync(Func<Task> action)
        {
            if (busy) return;
            busy = true;
            actions.IsEnabled = false;
            try { await action(); }
            catch (Exception error) when (ComposeProblem(error))
            {
                info.Text = "Die Signaturaktion konnte nicht sicher abgeschlossen werden. Prüfe den lokalen Schlüsselspeicher, das Dateiformat und den Speicherort.";
            }
            finally { actions.IsEnabled = true; busy = false; }
        }

        async Task EditAsync(MailSignature? existing)
        {
            if (await EditSignatureAsync(dialog, existing) is not { } signature) return;
            await Task.Run(() => _composeStore.SaveManagedSignature(signature, replace: existing is not null));
            await ReloadAsync(signature.Id);
            info.Text = "Signatur geschützt gespeichert.";
        }

        var edit = Button("Bearbeiten …", "Name, Nurtext oder bereinigtes HTML samt Bildern bearbeiten.", () => ExecuteAsync(async () =>
        { if (Selected() is { } item) await EditAsync(item); }));
        var preview = Button("Vorschau …", "Die gewählte Signatur lokal anzeigen.", () => ExecuteAsync(async () =>
        { if (Selected() is { } item) await ShowSignaturePreviewAsync(dialog, item, ""); }));
        var remove = Button("Entfernen …", "Eine Signatur und ihre Standardzuordnungen nach Bestätigung aus der lokalen Ablage entfernen.", () => ExecuteAsync(async () =>
        {
            if (Selected() is not { } item || !await ComposeConfirmAsync(dialog, "Signatur entfernen",
                $"„{item.Name}“ aus der lokalen Signaturverwaltung entfernen? Ihre Standardzuordnungen werden ebenfalls entfernt.", "Signatur entfernen")) return;
            await Task.Run(() => _composeStore.RemoveManagedSignature(item.Id));
            await ReloadAsync();
            info.Text = "Signatur und zugehörige Standardzuordnungen entfernt.";
        }));
        var import = Button("Importieren …", "Eine lokale TXT-, HTML- oder SaarOSS-Signatur laden und vor dem Speichern prüfen.", () => ExecuteAsync(async () =>
        {
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Signatur importieren", FileTypeFilter = [SignatureArchiveType, SignatureHtmlType, SignatureTextType]
            });
            if (files.SingleOrDefault()?.TryGetLocalPath() is not { } path) return;
            var label = Path.GetFileNameWithoutExtension(path);
            var parsed = await Task.Run(() => MailSignatureFiles.Import(path, label.Length <= 100 ? label : label[..100], null));
            if (parsed.RemovedItems > 0) info.Text = $"Die HTML-Prüfung hat {parsed.RemovedItems} nicht zulässige Elemente oder Angaben entfernt.";
            if (await EditSignatureAsync(dialog, parsed.Signature, importing: true) is not { } approved) return;
            await Task.Run(() => _composeStore.SaveManagedSignature(approved, replace: false));
            await ReloadAsync(approved.Id);
            info.Text = parsed.RemovedItems == 0 ? "Importierte Signatur geschützt gespeichert." :
                $"Bereinigte Signatur geschützt gespeichert. Entfernte HTML-Elemente oder Angaben: {parsed.RemovedItems}.";
        }));
        var export = Button("Exportieren …", "Eine neue Signaturdatei schreiben. Das SaarOSS-Format erhält eingebettete Bilder.", () => ExecuteAsync(async () =>
        {
            if (Selected() is not { } item) return;
            if (!await ComposeConfirmAsync(dialog, "Signatur exportieren",
                "Die Exportdatei enthält den Signaturinhalt im Klartext. Das SaarOSS-Format erhält eingebettete Bilder. Beim HTML- oder TXT-Export erscheinen sie als Text.",
                "Speicherort auswählen")) return;
            var file = await dialog.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Neue Signaturdatei speichern", SuggestedFileName = "Signatur", DefaultExtension = "saarsig",
                FileTypeChoices = [SignatureArchiveType, SignatureHtmlType, SignatureTextType]
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            await Task.Run(() => MailSignatureFiles.Export(path, item));
            info.Text = "Signaturdatei exportiert.";
        }));
        var create = Button("Neue Signatur …", "Eine gemeinsame oder kontobezogene Signatur erstellen.", () => ExecuteAsync(() => EditAsync(null)));
        create.Classes.Add("primary");
        foreach (var button in new[] {
            create,
            edit, preview, import, export, remove,
            Button("Standards je Konto …", "Vorgaben für neue Nachrichten, Antworten und Weiterleitungen auswählen.", () => ExecuteAsync(async () =>
            {
                await EditSignatureDefaultsAsync(dialog, state);
                await ReloadAsync(Selected()?.Id);
            }))
        }) actions.Children.Add(button);
        void RefreshSelection() => edit.IsEnabled = preview.IsEnabled = export.IsEnabled = remove.IsEnabled = Selected() is not null;
        list.SelectionChanged += (_, _) => RefreshSelection();
        SetActionContext(list, create, edit, preview, import, export, remove);
        SelectContextRow(list);
        dialog.Content = StackGrid("Auto,*,Auto,Auto", info,
            ListWithHint(list, "Noch keine Signaturen", "Erstelle eine Signatur oder importiere eine vorhandene Datei."), actions, Actions(CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(15);
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        await ExecuteAsync(() => ReloadAsync());
        RefreshSelection();
        await dialog.ShowDialog(owner);
    }

    private async Task<MailSignature?> EditSignatureAsync(Window owner, MailSignature? previous, bool importing = false)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Signatur bearbeiten", 785, 620);
        dialog.MinHeight = 470;
        var notices = Text("", 12, "Attention", wrap: true);
        var editor = new ComposeDocument(this, dialog, notices);
        editor.Load(previous?.Text ?? "", previous?.Document, visualForNew: previous is null);
        var name = new TextBox { Text = previous?.Name, MaxLength = 100 };
        var options = new[] { new ComposeAccount("", "Gemeinsam für alle Konten") }.Concat(_liveAccounts.Select(account =>
            new ComposeAccount(account.Id, account.DisplayName + " · " + account.Email))).ToList();
        if (previous?.AccountId is { } existing && options.All(item => item.Id != existing))
            options.Add(new(existing, "Bisheriges Konto"));
        var scope = new ComboBox
        {
            ItemsSource = options,
            SelectedItem = options.First(item => item.Id == (previous?.AccountId ?? "")),
            IsEnabled = previous is null || importing
        };
        Configure(name, "Signaturname", "Einen eindeutigen Anzeigenamen für diese Signatur eingeben.");
        Configure(scope, "Signaturbereich", "Die Signatur einem Konto zuordnen oder gemeinsam verfügbar machen.");
        var save = Button("Signatur übernehmen", "Inhalt und eingebettete Bilder prüfen und die Signatur übernehmen.", () => Run(() =>
        {
            try
            {
                var (text, rich) = editor.Snapshot();
                if (string.IsNullOrWhiteSpace(text) && (rich is null || SafeMailHtml.Validate(rich).Document.Images.Length == 0))
                { notices.Text = "Gib einen Signaturtext ein oder füge ein Bild hinzu."; return; }
                var account = (scope.SelectedItem as ComposeAccount)?.Id;
                var safe = MailSignatureFiles.Validate(new(previous?.Id ?? Guid.NewGuid(), name.Text?.Trim() ?? "",
                    string.IsNullOrEmpty(account) ? null : account, text, rich, previous?.Purpose ?? SignaturePurpose.General));
                dialog.Close(safe);
            }
            catch (Exception error) when (ComposeProblem(error)) { notices.Text = "Prüfe den Namen der Signatur und die Größenlimits von Text und Bildern."; }
        }));
        dialog.Content = StackGrid("Auto,Auto,*,Auto,Auto", Field("Name", name), Field("Bereich", scope), editor.View, notices, Actions(Cancel(dialog), save));
        ((Control)dialog.Content).Margin = new Thickness(15);
        return await dialog.ShowDialog<MailSignature?>(owner);
    }

    private async Task EditSignatureDefaultsAsync(Window owner, MailSignatureCatalog state)
    {
        if (_liveAccounts.Length == 0)
        {
            await ComposeMessageAsync(owner, "Standardsignaturen", "Richte zuerst ein E-Mail-Konto ein. Gemeinsame Signaturen können bereits gespeichert werden.");
            return;
        }
        var dialog = ComposeDialog("SaarOSS Mail · Standardsignaturen", 595, 360);
        var accounts = _liveAccounts.Select(account => new ComposeAccount(account.Id, account.DisplayName + " · " + account.Email)).ToArray();
        var accountPicker = new ComboBox { ItemsSource = accounts, SelectedIndex = 0 };
        Configure(accountPicker, "Konto auswählen", "Das Konto für die drei Standardzuordnungen wählen.");
        var picks = new[] { new ComboBox(), new ComboBox(), new ComboBox() };
        var labels = new[] { "Neue Nachrichten", "Antworten", "Weiterleitungen" };
        MailSignature[] available = [];
        for (var index = 0; index < picks.Length; index++) Configure(picks[index], labels[index], "Eine Signatur oder „Ohne Signatur“ als Standard wählen.");

        void SelectAccount()
        {
            if (accountPicker.SelectedItem is not ComposeAccount account) return;
            available = state.Entries.Where(item => item.AccountId is null || item.AccountId == account.Id).ToArray();
            var defaults = state.Defaults.GetValueOrDefault(account.Id);
            var selected = new Guid?[] { defaults?.New, defaults?.Reply, defaults?.Forward };
            for (var i = 0; i < picks.Length; i++)
            {
                picks[i].ItemsSource = new[] { "Ohne Signatur" }.Concat(available.Select(item => item.Name)).ToArray();
                picks[i].SelectedIndex = Array.FindIndex(available, item => item.Id == selected[i]) + 1;
            }
        }

        accountPicker.SelectionChanged += (_, _) => SelectAccount();
        SelectAccount();
        var save = Button("Standards speichern", "Alle drei Standardzuordnungen für das ausgewählte Konto geschützt speichern.", () => Run(() => dialog.Close(true)));
        dialog.Content = DialogContent(Text("Konto"), accountPicker, Text(labels[0]), picks[0], Text(labels[1]), picks[1],
            Text(labels[2]), picks[2], Actions(Cancel(dialog), save));
        if (!await dialog.ShowDialog<bool>(owner) || accountPicker.SelectedItem is not ComposeAccount account) return;
        Guid? At(int i) => picks[i].SelectedIndex <= 0 ? null : available[picks[i].SelectedIndex - 1].Id;
        var configuration = new SignatureDefaults(At(0), At(1), At(2));
        await Task.Run(() => _composeStore.SaveSignatureDefaults(account.Id, configuration));
    }

    private async Task ShowSignaturePreviewAsync(Window owner, MailSignature? signature, string legacy)
    {
        var content = signature?.Document is { } document ? SafeMailHtml.Validate(document).Document : null;
        var title = signature is null ? "SaarOSS Mail · Signaturvorschau" : "SaarOSS Mail · " + signature.Name;
        var dialog = ComposeDialog(title, 605, 450);
        var plain = signature?.Text ?? legacy;
        using var display = new ComposePreview(content is null ? null : XElement.Parse(content.Html, LoadOptions.PreserveWhitespace),
            content?.Images ?? [], string.IsNullOrWhiteSpace(plain) ? "Es ist keine Signatur ausgewählt." : plain, _layout.Appearance.Mode);
        dialog.Content = StackGrid("*,Auto", display.View, Actions(Cancel(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(15);
        await dialog.ShowDialog(owner);
    }
}
