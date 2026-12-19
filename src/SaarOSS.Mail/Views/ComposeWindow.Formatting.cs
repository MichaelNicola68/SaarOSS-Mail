// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed partial class ComposeWindow
{
    private readonly RichMailEditor _richEditor = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox _format = new()
    {
        ItemsSource = new[] { "Nurtext", "Formatiertes HTML" }, SelectedIndex = 0, Margin = new(2),
        MinHeight = 20, Padding = new(5, 0, 5, 0),
        Width = 154, ToolTip = "Nachrichtenformat wählen. Formatiertes HTML erhält beim Versand immer eine Nurtextalternative."
    };
    private string? _previousSignatureAccount;
    private bool _restoringFormat;
    private string _formatLoadProblem = "";

    private void AddFormattingControls(Panel tools)
    {
        AutomationProperties.SetName(_format, "Nachrichtenformat");
        tools.Children.Add(_format);
        var commands = new ContextMenu { Placement = PlacementMode.Bottom };
        var menu = ComposeUi.Button("Mehr …", "Signaturverwaltung, manuelle Signaturwahl und Verhalten nach dem Versand öffnen.");
        menu.ContextMenu = commands;
        menu.Click += (_, _) => { commands.PlacementTarget = menu; commands.IsOpen = true; };
        _commands.Children.Insert(0, menu);
        Add("Signaturverwaltung …", "Gemeinsame und kontobezogene Signaturen verwalten und Standards je Nachrichtenart festlegen.", ManageSignatures);
        Add("Signatur auswählen …", "Für diese Nachricht bewusst eine abweichende Signatur oder keine Signatur verwenden.", ChooseSignature);
        Add("Signatur für diese Nachricht bearbeiten …", "Eine Kopie der gewählten Signatur nur in diesem Entwurf bearbeiten.", EditCurrentSignature);
        var closeAfter = new MenuItem { Header = "Nach erfolgreichem Versand automatisch schließen", IsCheckable = true,
            ToolTip = "Schließt den Editor nur nach bestätigter SMTP-Übergabe und bestätigter Gesendet-Kopie." };
        commands.Items.Add(closeAfter);
        commands.Opened += (_, _) => closeAfter.IsChecked = _preferences.CloseAfterSuccess;
        closeAfter.Click += (_, _) =>
        {
            try
            {
                var previous = _preferences;
                var updated = previous with { CloseAfterSuccess = closeAfter.IsChecked };
                _store.SaveEditorPreferences(updated);
                _preferences = updated;
            }
            catch (Exception) { ShowStatus("Die Einstellung zum automatischen Schließen konnte nicht gespeichert werden.", true); }
        };
        _includeSignature.ToolTip = "Die Standardsignatur oder die für diesen Entwurf gewählte Signatur einmalig anhängen.";
        _format.SelectionChanged += (_, _) => SwitchFormat();
        _richEditor.Changed += (_, _) => Changed();
        _richEditor.Notice += (_, text) => ShowStatus(text, true);

        void Add(string label, string tip, Action run)
        {
            var item = new MenuItem { Header = label, ToolTip = tip };
            item.Click += (_, _) => run();
            commands.Items.Add(item);
        }
    }

    private void LoadFormattedBody(OutgoingDraft draft)
    {
        _formatLoadProblem = "";
        _restoringFormat = true;
        try
        {
            _format.SelectedIndex = 0;
            if (draft.Document is not {} document) return;
            _richEditor.Load(document);
            _format.SelectedIndex = 1;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or FormatException or NotSupportedException)
        {
            _formatLoadProblem = "Der formatierte Entwurf konnte nicht sicher geladen werden. Die gespeicherte Nurtextfassung ist sichtbar. Gespeichert wird erst nach deiner Bestätigung.";
        }
        finally { _restoringFormat = false; ApplyFormatVisibility(); }
    }

    private void SwitchFormat()
    {
        if (_restoringFormat || _loading) return;
        try
        {
            if (_format.SelectedIndex == 1) _richEditor.Load(new(SafeMailHtml.PlainMarkup(_body.Text), []));
            else
            {
                var frozen = _richEditor.Snapshot();
                if (MessageBox.Show(this, "Beim Wechsel zu Nurtext gehen Bilder, Tabellenlayout und Formatierungen verloren. Möchtest du wechseln?",
                    "Nachrichtenformat ändern", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                { ResetFormat(1); return; }
                _body.Text = frozen.PlainText;
            }
            _formatLoadProblem = "";
            ApplyFormatVisibility();
            Changed();
            if (_format.SelectedIndex == 1) _richEditor.FocusBody();
            else _body.Focus();
        }
        catch (Exception error) when (error is InvalidDataException or IOException or ArgumentException or FormatException)
        { ResetFormat(1 - _format.SelectedIndex); ShowStatus("Das Nachrichtenformat konnte nicht gewechselt werden. " + LocalError(error), true); }
    }

    private void ResetFormat(int index)
    {
        _restoringFormat = true;
        _format.SelectedIndex = index;
        _restoringFormat = false;
        ApplyFormatVisibility();
    }

    private void ApplyFormatVisibility()
    {
        _richEditor.Visibility = _format.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _body.Visibility = _format.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ConfirmFallback()
    {
        if (_formatLoadProblem.Length == 0) return;
        if (MessageBox.Show(this, "Der formatierte Entwurf war nicht reparierbar. Möchtest du ausdrücklich mit der angezeigten Nurtextfassung fortfahren?",
            "Nurtextfassung bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            throw new InvalidDataException("Die beschädigte formatierte Fassung bleibt unverändert gespeichert.");
        _formatLoadProblem = "";
    }

    private (MailSignature? Managed, string Legacy) ResolveSignature(OutgoingDraft draft, AccountConfig account)
    {
        var catalog = _store.SignatureCatalog();
        var managed = catalog.Resolve(account.Id, draft.Kind, draft.Signature);
        return (managed, managed is null && catalog.UseLegacy(account.Id, draft.Signature) ? _store.Signature(account.Id) : "");
    }

    private void HandleSignatureAccountChange()
    {
        var next = Account?.Id;
        if (_loading) { _previousSignatureAccount = next; return; }
        if (next != _previousSignatureAccount && _previousSignatureAccount is not null && _includeSignature.IsChecked == true)
            ShowStatus(_draft.Signature?.Manual == true
                ? "Manuelle Signaturauswahl erhalten. Kontobezogene Signaturen werden nur mit dem zugehörigen Konto verwendet."
                : "Für das neue Absenderkonto kann eine andere Standardsignatur gelten. Prüfe bei Bedarf die Signaturvorschau.");
        _previousSignatureAccount = next;
    }

    private void ManageSignatures()
    {
        new SignatureManagerWindow(_store, _account.Items.OfType<AccountConfig>().ToArray(), Account?.Id) { Owner = this, Icon = Icon }.ShowDialog();
        Changed();
    }

    private void ChooseSignature()
    {
        if (_draft.State != OutgoingState.Editable) return;
        if (Account is not {} account) { ShowStatus("Wähle zuerst ein Absenderkonto.", true); return; }
        try
        {
            var catalog = _store.SignatureCatalog();
            var choices = new List<(string Label, SignatureSelection? Selection)>
            {
                ("Standard dieses Kontos", null), ("Keine Signatur", new(Manual: true))
            };
            choices.AddRange(catalog.Entries.Where(item => item.AccountId is null || item.AccountId == account.Id)
                .OrderBy(item => item.Name).Select(item => (item.Name, (SignatureSelection?)new SignatureSelection(item.Id, item, true))));
            var dialog = ComposeUi.Dialog(this, "Signatur dieser Nachricht auswählen", 530, 330);
            var list = new ListBox { ItemsSource = choices.Select(item => item.Label).ToArray(), SelectedIndex = 0 };
            var panel = new DockPanel { Margin = new(12) };
            var save = ComposeUi.Button("Auswahl übernehmen", "Verwendet die Auswahl nur für diesen Entwurf.", () => dialog.DialogResult = list.SelectedIndex >= 0);
            DockPanel.SetDock(save, Dock.Bottom); panel.Children.Add(save); panel.Children.Add(list); dialog.Content = panel;
            if (dialog.ShowDialog() != true) return;
            _draft = _draft with { Signature = choices[list.SelectedIndex].Selection };
            _includeSignature.IsChecked = list.SelectedIndex != 1;
            Changed();
        }
        catch (Exception error) { ShowStatus("Die Signaturauswahl konnte nicht geladen werden. " + LocalError(error), true); }
    }

    private void EditCurrentSignature()
    {
        if (_draft.State != OutgoingState.Editable) return;
        if (Account is not {} account) { ShowStatus("Wähle zuerst ein Absenderkonto.", true); return; }
        try
        {
            var (entry, legacy) = ResolveSignature(_draft, account);
            var seed = entry ?? new MailSignature(Guid.NewGuid(), "Signatur dieses Entwurfs", account.Id, legacy);
            var dialog = new SignatureEditorWindow(seed, [account], changeScope: false, nameEditable: false) { Owner = this, Icon = Icon };
            if (dialog.ShowDialog() != true) return;
            _draft = _draft with { Signature = new(dialog.Signature.Id, dialog.Signature, true) };
            _includeSignature.IsChecked = true;
            Changed();
        }
        catch (Exception error) { ShowStatus("Die Signatur konnte nicht bearbeitet werden. " + LocalError(error), true); }
    }
}
