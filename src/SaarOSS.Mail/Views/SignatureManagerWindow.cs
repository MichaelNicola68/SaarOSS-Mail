// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class SignatureManagerWindow : Window
{
    private readonly OutgoingDraftStore _store;
    private readonly IReadOnlyList<AccountConfig> _accounts;
    private readonly ListBox _list = new();
    private readonly TextBlock _preview = ComposeUi.Text("", 13);
    private readonly TextBlock _status = ComposeUi.Text("", 12);
    private readonly ComboBox _account = new();
    private readonly Button[] _selectionActions;
    private readonly Button _defaults;
    private MailSignatureCatalog _catalog = MailSignatureCatalog.Empty;
    private MailSignature? Selected => (_list.SelectedItem as SignatureListItem)?.Entry;
    private AccountConfig? Account => _account.SelectedItem as AccountConfig;

    public SignatureManagerWindow(OutgoingDraftStore store, IReadOnlyList<AccountConfig> accounts, string? currentAccount = null)
    {
        _store = store;
        _accounts = accounts;
        Title = "SaarOSS Mail – Signaturverwaltung";
        Width = 860; Height = 670; MinWidth = 610; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var root = new DockPanel { Margin = new(18) };
        var heading = new StackPanel();
        heading.Children.Add(ComposeUi.Text("SaarOSS Signaturverwaltung", 23, true));
        heading.Children.Add(ComposeUi.Text("Gemeinsame und kontobezogene Nurtext- oder HTML-Signaturen lokal bearbeiten.", 12));
        _account.ItemsSource = accounts;
        _account.DisplayMemberPath = nameof(AccountConfig.DisplayName);
        _account.ToolTip = "Konto auswählen, um seine Standards für neue Nachrichten, Antworten und Weiterleitungen zu ändern.";
        _account.SelectedItem = accounts.FirstOrDefault(account => account.Id == currentAccount) ?? accounts.FirstOrDefault();
        heading.Children.Add(ComposeUi.Field("Konto", _account));
        var actions = new WrapPanel();
        var add = ComposeUi.Button("Neu …", "Eine neue gemeinsame oder kontobezogene Signatur erstellen.", () => OpenEditor(null));
        var edit = ComposeUi.Button("Bearbeiten …", "Die markierte Signatur öffnen, ansehen und bearbeiten.", () => OpenEditor(Selected));
        var copy = ComposeUi.Button("Kopieren …", "Eine neue unabhängige Kopie im gewünschten Kontobereich anlegen.", () =>
        {
            if (Selected is {} signature) OpenEditor(signature with { Id = Guid.NewGuid(), Name = signature.Name + " (Kopie)" }, replace: false);
        });
        var rename = ComposeUi.Button("Umbenennen …", "Den Namen der markierten Signatur ändern.", Rename);
        var remove = ComposeUi.Button("Entfernen …", "Nur die markierte lokale Signatur nach Bestätigung entfernen.", Remove);
        var import = ComposeUi.Button("Importieren …", "TXT, bereinigtes HTML oder eine SaarOSS-Signaturdatei lokal prüfen.", Import);
        var export = ComposeUi.Button("Exportieren …", "Die ausgewählte Signatur ausdrücklich als lokale Datei speichern.", Export);
        _defaults = ComposeUi.Button("Standardsignaturen …", "Für dieses Konto drei getrennte Standardsignaturen auswählen.", EditDefaults);
        _selectionActions = [edit, copy, rename, remove, export];
        foreach (var button in new[] { add, edit, copy, rename, remove, import, export, _defaults }) actions.Children.Add(button);
        heading.Children.Add(actions);
        DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
        var footer = new DockPanel { Margin = new(0, 10, 0, 0) };
        var close = ComposeUi.Button("Schließen", "Signaturverwaltung schließen.", Close);
        DockPanel.SetDock(close, Dock.Right); footer.Children.Add(close); footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var content = new Grid { Margin = new(0, 10, 0, 0) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star), MinWidth = 150 });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1.4, GridUnitType.Star), MinWidth = 170 });
        _list.DisplayMemberPath = nameof(SignatureListItem.Label);
        _list.ToolTip = "Vorhandene lokale Signaturen auswählen. Die Vorschau zeigt die vom Versand verwendete Nurtextfassung.";
        AutomationProperties.SetName(_list, "Gespeicherte Signaturen");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.SelectionChanged += (_, _) => RefreshSelection();
        _list.MouseDoubleClick += (_, _) => { if (Selected is not null) OpenEditor(Selected); };
        content.Children.Add(_list);
        var preview = new StackPanel { Margin = new(12) };
        preview.Children.Add(ComposeUi.Text("Nurtextvorschau", 16, true));
        preview.Children.Add(_preview);
        var scroll = new ScrollViewer { Content = preview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(scroll, 1); content.Children.Add(scroll); root.Children.Add(content);
        Content = root;
        _account.SelectionChanged += (_, _) => RefreshSelection();
        Refresh();
    }

    private void Refresh(Guid? select = null)
    {
        Execute(() =>
        {
            _catalog = _store.SignatureCatalog();
            var items = _catalog.Entries.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(entry => new SignatureListItem(entry, entry.Name + " · " +
                    (entry.AccountId is null ? "Gemeinsam" : _accounts.FirstOrDefault(account => account.Id == entry.AccountId)?.DisplayName ?? "Kontobezogen") +
                    (entry.Purpose switch { SignaturePurpose.Private => " · Privat", SignaturePurpose.Business => " · Geschäftlich", _ => "" }) +
                    (entry.Document is null ? " · Nurtext" : " · Formatiert"))).ToArray();
            _list.ItemsSource = items;
            _list.SelectedItem = items.FirstOrDefault(item => item.Entry.Id == select);
            RefreshSelection();
        });
    }

    private void RefreshSelection()
    {
        var signature = Selected;
        _preview.Text = signature?.Text ?? "Wähle eine Signatur aus oder lege eine neue an. Vorhandene Kontosignaturen im bisherigen Nurtextformat bleiben nutzbar.";
        foreach (var button in _selectionActions) button.IsEnabled = signature is not null;
        _defaults.IsEnabled = Account is not null;
    }

    private void OpenEditor(MailSignature? seed, bool? replace = null) => Execute(() =>
    {
        var signature = seed ?? new MailSignature(Guid.NewGuid(), "", Account?.Id, "");
        var edit = new SignatureEditorWindow(signature, _accounts, changeScope: replace != true && (seed is null || replace == false)) { Owner = this };
        if (edit.ShowDialog() != true) return;
        _store.SaveManagedSignature(edit.Signature, replace ?? (seed is not null));
        _status.Text = "Signatur gespeichert.";
        Refresh(edit.Signature.Id);
    });

    private void Rename() => Execute(() =>
    {
        if (Selected is not {} signature) return;
        var dialog = ComposeUi.Dialog(this, "Signatur umbenennen", 430, 180);
        var name = new TextBox { Text = signature.Name, MaxLength = 100 };
        var content = new StackPanel { Margin = new(14) };
        content.Children.Add(ComposeUi.Field("Name", name));
        var button = ComposeUi.Button("Speichern", "Nur den Namen der Signatur speichern.", () =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text)) dialog.DialogResult = true;
        }, primary: true);
        button.IsDefault = true;
        content.Children.Add(button);
        dialog.Content = content;
        if (dialog.ShowDialog() != true) return;
        _store.SaveManagedSignature(signature with { Name = name.Text.Trim() }, replace: true);
        Refresh(signature.Id);
    });

    private void Remove() => Execute(() =>
    {
        if (Selected is not {} signature || MessageBox.Show(this, $"Die Signatur „{signature.Name}“ aus der lokalen Signaturverwaltung entfernen?",
            "Signatur entfernen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _store.RemoveManagedSignature(signature.Id);
        _status.Text = "Signatur entfernt.";
        Refresh();
    });

    private void Import() => Execute(() =>
    {
        var picker = new OpenFileDialog { Filter = "Signaturen (*.txt;*.html;*.htm;*.saarsig)|*.txt;*.html;*.htm;*.saarsig",
            DereferenceLinks = false, CheckFileExists = true, Title = "Lokale Signatur auswählen" };
        if (picker.ShowDialog(this) != true) return;
        var (signature, removed) = MailSignatureFiles.Import(picker.FileName, Path.GetFileNameWithoutExtension(picker.FileName), Account?.Id);
        if (removed > 0) _status.Text = "Unsichere oder nicht unterstützte HTML-Bestandteile wurden entfernt. Prüfe die Vorschau.";
        OpenEditor(signature, replace: false);
    });

    private void Export() => Execute(() =>
    {
        if (Selected is not {} signature || MessageBox.Show(this,
            "Signaturdateien enthalten möglicherweise persönliche Daten im Klartext. Das SaarOSS-Signaturformat speichert Bilder mit. Ein HTML-Export ersetzt Bilder durch Alternativtext. Möchtest du exportieren?",
            "Signatur unverschlüsselt exportieren", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var picker = new SaveFileDialog { FileName = "SaarOSS-Signatur", Filter = "SaarOSS-Signatur (*.saarsig)|*.saarsig|Nurtext (*.txt)|*.txt|Bereinigtes HTML (*.html)|*.html",
            AddExtension = true, OverwritePrompt = false, DereferenceLinks = false };
        if (picker.ShowDialog(this) != true) return;
        MailSignatureFiles.Export(picker.FileName, signature);
        _status.Text = "Signatur in neuer Datei gespeichert.";
    });

    private void EditDefaults() => Execute(() =>
    {
        if (Account is not {} account) return;
        var dialog = ComposeUi.Dialog(this, "Standardsignaturen für " + account.DisplayName, 590, 320);
        var panel = new StackPanel { Margin = new(15) };
        panel.Children.Add(ComposeUi.Text("Die drei Vorgaben gelten nur für das gewählte Konto.", 13, true));
        var available = _catalog.Entries.Where(item => item.AccountId is null || item.AccountId == account.Id).OrderBy(item => item.Name).ToArray();
        var defaults = _catalog.Defaults.GetValueOrDefault(account.Id);
        var fresh = AddChoice("Neue Nachricht", defaults?.New);
        var reply = AddChoice("Antwort", defaults?.Reply);
        var forward = AddChoice("Weiterleitung", defaults?.Forward);
        var cancel = ComposeUi.Button("Abbrechen", "Die bisherigen Signaturvorgaben behalten.");
        cancel.IsCancel = true;
        panel.Children.Add(cancel);
        var save = ComposeUi.Button("Speichern", "Die drei Signaturvorgaben dieses Kontos übernehmen.", () => dialog.DialogResult = true, primary: true);
        save.IsDefault = true;
        panel.Children.Add(save);
        dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        _store.SaveSignatureDefaults(account.Id, new(Choice(fresh), Choice(reply), Choice(forward)));
        _status.Text = "Standardsignaturen gespeichert.";

        ComboBox AddChoice(string label, Guid? id)
        {
            var choice = new ComboBox { ToolTip = "Automatische Signatur für „" + label + "“ wählen." };
            choice.Items.Add(new ComboBoxItem { Content = "Keine automatische Signatur" });
            foreach (var item in available) choice.Items.Add(new ComboBoxItem { Content = item.Name, Tag = item.Id });
            choice.SelectedIndex = 0;
            if (choice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, id)) is {} selected) choice.SelectedItem = selected;
            panel.Children.Add(ComposeUi.Field(label, choice));
            return choice;
        }
        static Guid? Choice(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag is Guid id ? id : null;
    });

    private void Execute(Action run)
    {
        try { run(); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        { _status.Text = error is InvalidDataException or InvalidOperationException ? error.Message : "Die Signaturaktion konnte nicht sicher abgeschlossen werden."; }
    }
    private sealed record SignatureListItem(MailSignature Entry, string Label);
}
