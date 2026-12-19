// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed partial class ComposeWindow : Window
{
    private readonly OutgoingDraftStore _store;
    private readonly MailService _mail;
    private readonly ComboBox _account = new() { SelectedValuePath = nameof(AccountConfig.Id) };
    private readonly TextBox _to = new() { MaxLength = 8192 };
    private readonly TextBox _cc = new() { MaxLength = 8192 };
    private readonly TextBox _bcc = new() { MaxLength = 8192 };
    private readonly TextBox _subject = new() { MaxLength = 512 };
    private readonly ComboBox _openPgp = new()
    {
        ItemsSource = Enum.GetValues<OpenPgpMode>().Select(mode => new OpenPgpChoice(mode, OpenPgpDesktop.Label(mode))).ToArray(),
        DisplayMemberPath = nameof(OpenPgpChoice.Label), SelectedValuePath = nameof(OpenPgpChoice.Mode),
        ToolTip = "Ende-zu-Ende-Verschlüsselung und kryptografische Signatur auswählen. Betreff und Nachrichtenkopf bleiben sichtbar."
    };
    private sealed record OpenPgpChoice(OpenPgpMode Mode, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly TextBox _body = new() { MaxLength = 256 * 1024, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(9) };
    private readonly CheckBox _includeSignature = new() { Content = "Kontosignatur anhängen", VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "Die aktuell für das ausgewählte Konto gespeicherte Signatur an den Nurtext anhängen." };
    private readonly ListBox _files = new() { MaxHeight = 44, BorderThickness = new Thickness(0), Background = AppearanceTheme.Brush("Panel"),
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 5, 2, 0) };
    private readonly TextBlock _watcherStatus = ComposeUi.Text("ⓘ Versand-Wächter · Wartet auf Prüfung", 12, true);
    private readonly TextBlock _saveStatus = ComposeUi.Text("", 11);
    private readonly TextBlock _fileSummary = ComposeUi.Text("", 12, true);
    private readonly ComboBox _fontSize = new() { Width = 51, ItemsSource = ComposePreferences.FontSizes, ToolTip = "Nur die Darstellung des Nachrichtentexts vergrößern oder verkleinern." };
    private readonly CheckBox _spellCheck = new() { Content = "Rechtschreibung (DE)", ToolTip = "Die lokale deutsche Windows-Rechtschreibprüfung ein- oder ausschalten." };
    private readonly CheckBox _autoSave = new() { Content = "Automatisch sichern", ToolTip = "Während der Bearbeitung verschlüsselt als lokalen Entwurf sichern. Unter „Entwürfe öffnen“ wieder aufnehmen." };
    private readonly DockPanel _toolbar = new();
    private readonly DockPanel _editor = new() { LastChildFill = true };
    private readonly WrapPanel _commands = new();
    private readonly Button _review;
    private readonly Button _save;
    private readonly Button _copy;
    private readonly Button _removeEntry;
    private readonly Button _addFiles;
    private readonly Button _removeFile;
    private readonly Button _confirmRestoredAttachments;
    private readonly Button _showCc;
    private readonly Button _showBcc;
    private readonly Grid _ccRow;
    private readonly Grid _bccRow;
    private readonly Border _dropSurface;
    private readonly ListBox _suggestions = new() { MaxHeight = 160, MinWidth = 210, Focusable = false };
    private readonly Popup _completion = new() { Placement = PlacementMode.Bottom, StaysOpen = true };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private ComposePreferences _preferences = new();
    private string[] _knownRecipients = [];
    private OutgoingDraft _draft;
    private readonly List<OutgoingAttachment> _attachments = [];
    private bool _busy;
    private bool _modified;
    private bool _loading;
    private bool _settingPreferences;
    private bool _autoSaveRunning;
    private bool _closeAfterAutoSave;
    private int _editGeneration;
    private int _failedSaveGeneration = -1;

    public ComposeWindow(IReadOnlyList<AccountConfig> accounts, OutgoingDraft initial, OutgoingDraftStore store, MailService mail)
    {
        _draft = initial;
        _store = store;
        _mail = mail;
        Title = "SaarOSS Mail – Nachricht verfassen";
        Width = 850;
        Height = 815;
        MinWidth = 670;
        MinHeight = 680;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");
        _account.ItemsSource = accounts;
        _account.ItemTemplate = AccountTemplate();
        _account.ToolTip = "Wähle das SMTP-Konto und die Absenderadresse dieser Nachricht.";
        AutomationProperties.SetName(_body, "Nachrichtentext");
        AppearanceTheme.SetArea(_body, TypographyArea.Editor);
        _body.ToolTip = "Nurtext bearbeiten. Die Grenze einschließlich Signatur liegt bei 256 KiB. Das Kontextmenü zeigt lokale Rechtschreibvorschläge.";
        _body.Language = XmlLanguage.GetLanguage("de-DE");
        ConfigureSpellingMenu();
        _files.ToolTip = "Lokale Dateireferenzen. Beim Versand wird der Inhalt erneut mit der Auswahl verglichen.";
        ScrollViewer.SetHorizontalScrollBarVisibility(_files, ScrollBarVisibility.Disabled);

        var shell = new DockPanel { Margin = new Thickness(16) };
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var encryptionTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _openPgp.Width = 214;
        _openPgp.Margin = new Thickness(4, 0, 4, 0);
        _openPgp.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_openPgp, "OpenPGP-Schutz");
        encryptionTools.Children.Add(_openPgp);
        var encryptionCenter = ComposeUi.Button("Schlüssel …", "Das SaarOSS Verschlüsselungszentrum öffnen, um Schlüssel lokal zu verwalten.");
        encryptionCenter.Margin = new Thickness(0);
        encryptionCenter.MinHeight = 25;
        encryptionCenter.Padding = new Thickness(6, 2, 6, 2);
        encryptionCenter.Click += async (_, _) => await OpenPgpDesktop.OpenAsync(this, accounts.ToArray());
        encryptionTools.Children.Add(encryptionCenter);
        DockPanel.SetDock(encryptionTools, Dock.Right);
        heading.Children.Add(encryptionTools);
        heading.Children.Add(ComposeUi.Text("Nachricht verfassen", 21, true));
        DockPanel.SetDock(heading, Dock.Top);
        shell.Children.Add(heading);

        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var progress = new DockPanel();
        _saveStatus.MaxWidth = 235;
        _saveStatus.Margin = new Thickness(10, 2, 0, 2);
        DockPanel.SetDock(_saveStatus, Dock.Right);
        progress.Children.Add(_saveStatus);
        progress.Children.Add(_watcherStatus);
        bottom.Children.Add(progress);
        _status.MaxHeight = 32;
        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        _status.SetBinding(ToolTipService.ToolTipProperty, new Binding(nameof(TextBlock.Text)) { Source = _status });
        _status.Visibility = Visibility.Collapsed;
        bottom.Children.Add(_status);
        bottom.Children.Add(_commands);
        DockPanel.SetDock(bottom, Dock.Bottom);
        shell.Children.Add(bottom);
        _save = ComposeUi.Button("Entwurf speichern", "Den aktuellen Stand geschützt auf diesem Windows-Profil speichern.", () => SaveDraft());
        _review = ComposeUi.Button("Prüfen & senden", "Die lokale Versandprüfung und die verbindliche Freigabe öffnen.", primary: true);
        _review.VerticalAlignment = VerticalAlignment.Center;
        _review.Click += async (_, _) => await ReviewAndSendAsync();
        DockPanel.SetDock(_review, Dock.Right);
        _toolbar.Children.Add(_review);
        var tools = new WrapPanel();
        tools.Children.Add(ComposeUi.Button("Entwürfe öffnen", "Gespeicherte und automatisch gesicherte Entwürfe sowie Versandzustände öffnen.", OpenDrafts));
        tools.Children.Add(_save);
        _addFiles = ComposeUi.Button("Dateien anhängen …", "Lokale Dateien zur Anhangsliste hinzufügen.");
        _addFiles.Click += async (_, _) => await AddAttachmentsAsync();
        tools.Children.Add(_addFiles);
        foreach (var button in tools.Children.OfType<Button>())
        {
            button.FontSize = 12;
            button.Padding = new Thickness(7, 4, 7, 4);
            button.MinHeight = 28;
        }
        var fontLabel = ComposeUi.Text("Schriftgröße", 11, true);
        fontLabel.Margin = new Thickness(4, 0, 3, 0);
        fontLabel.VerticalAlignment = VerticalAlignment.Center;
        tools.Children.Add(fontLabel);
        AutomationProperties.SetName(_fontSize, "Schriftgröße");
        _fontSize.Margin = new Thickness(0, 3, 3, 3);
        tools.Children.Add(_fontSize);
        _toolbar.Children.Add(tools);
        var toolbarCard = Card(_toolbar, new Thickness(6, 3, 6, 3));
        toolbarCard.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(toolbarCard, Dock.Top);
        shell.Children.Add(toolbarCard);

        _copy = ComposeUi.Button("Als neuen Entwurf kopieren", "Eine bewusst neue Nachricht aus einem gespeicherten Versandvorgang übernehmen.", CopyLockedDraft);
        _commands.Children.Add(_copy);
        _removeEntry = ComposeUi.Button("Lokalen Eintrag entfernen …", "Diesen gespeicherten Entwurf oder Verlauf nach Bestätigung aus der lokalen Ablage entfernen.", RemoveLocalEntry);
        _commands.Children.Add(_removeEntry);
        _commands.Children.Add(ComposeUi.Button("Schließen", "Den Editor schließen. Bei Änderungen kannst du den Entwurf speichern.", Close));

        var fields = new StackPanel();
        fields.Children.Add(EditorField("Absenderkonto", _account));
        const string addresses = "Reine E-Mail-Adressen eingeben. Mehrere Adressen mit Semikolon, Komma oder Zeilenumbruch trennen.";
        _to.ToolTip = addresses;
        _cc.ToolTip = "Sichtbare Kopie. " + addresses;
        _bcc.ToolTip = "Verdeckte Kopie. " + addresses;
        _subject.ToolTip = "Der Betreff erscheint in der Versandfreigabe.";
        var recipientsRow = new DockPanel();
        var recipientActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 4) };
        _ccRow = EditorField("CC", _cc);
        _bccRow = EditorField("BCC", _bcc);
        _showCc = ComposeUi.Button("CC", "Das Feld für sichtbare Kopien anzeigen oder einklappen.", () => ToggleRecipientRow(_ccRow, _cc));
        _showBcc = ComposeUi.Button("BCC", "Das Feld für verdeckte Kopien anzeigen oder einklappen.", () => ToggleRecipientRow(_bccRow, _bcc));
        var addressBook = ComposeUi.Button("Adressbuch", "Kontakte aus dem gemeinsamen oder passenden kontobezogenen Adressbuch übernehmen.", () => OpenRecipientBook(ContactRecipientField.To));
        recipientActions.Children.Add(addressBook);
        _account.SelectionChanged += (_, _) => addressBook.IsEnabled = Account is not null;
        addressBook.IsEnabled = Account is not null;
        recipientActions.Children.Add(_showCc);
        recipientActions.Children.Add(_showBcc);
        DockPanel.SetDock(recipientActions, Dock.Right);
        recipientsRow.Children.Add(recipientActions);
        recipientsRow.Children.Add(EditorField("An", _to));
        fields.Children.Add(recipientsRow);
        fields.Children.Add(_ccRow);
        fields.Children.Add(_bccRow);
        fields.Children.Add(EditorField("Betreff", _subject));
        var accountActions = new WrapPanel { Margin = new Thickness(0, 1, 0, 5) };
        accountActions.Children.Add(_includeSignature);
        accountActions.Children.Add(ComposeUi.Button("Signatur bearbeiten …", "Die lokale Signatur des ausgewählten Kontos anzeigen oder bearbeiten.", EditSignature));
        accountActions.Children.Add(ComposeUi.Button("Signaturvorschau …", "Die derzeit ausgewählte Kontosignatur als Nurtext ansehen.", ShowSignaturePreview));
        var smtp = ComposeUi.Button("SMTP prüfen", "Verschlüsselung und Anmeldung des ausgewählten Kontos testen, ohne eine Nachricht zu übergeben.");
        smtp.Click += async (_, _) => await CheckSmtpAsync();
        accountActions.Children.Add(smtp);
        fields.Children.Add(accountActions);
        var editorOptions = new WrapPanel();
        _spellCheck.Margin = new Thickness(3, 2, 15, 4);
        _autoSave.Margin = new Thickness(3, 2, 0, 4);
        editorOptions.Children.Add(_spellCheck);
        editorOptions.Children.Add(_autoSave);
        fields.Children.Add(editorOptions);
        var fieldsCard = Card(fields, new Thickness(10, 8, 10, 3));
        fieldsCard.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(fieldsCard, Dock.Top);
        _editor.Children.Add(fieldsCard);

        var attachments = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        var fileActions = new WrapPanel();
        _fileSummary.VerticalAlignment = VerticalAlignment.Center;
        fileActions.Children.Add(_fileSummary);
        _removeFile = ComposeUi.Button("Auswahl entfernen", "Die markierte Anhangsreferenz entfernen. Die Datei auf dem Datenträger bleibt erhalten.", RemoveAttachment);
        fileActions.Children.Add(_removeFile);
        _confirmRestoredAttachments = ComposeUi.Button("Wiederhergestellte Anhangsliste bestätigen", "Nach einem Import fehlende Dateien neu auswählen und den angezeigten Stand bestätigen.", () =>
        {
            if (_draft.State != OutgoingState.Editable || _draft.AttachmentsToReselect == 0) return;
            if (MessageBox.Show(this, $"Die Sicherung enthält {_draft.AttachmentsToReselect} nicht übernommene Anhangsverweise. Die aktuelle Liste mit {_attachments.Count} Dateien ausdrücklich verwenden?",
                "Anhänge bestätigen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _draft = _draft with { AttachmentsToReselect = 0 };
            Changed();
        });
        fileActions.Children.Add(_confirmRestoredAttachments);
        attachments.Children.Add(fileActions);
        attachments.Children.Add(ComposeUi.Text("Dateien hier ablegen oder oben „Dateien anhängen“ wählen.", 11));
        attachments.Children.Add(_files);
        _dropSurface = Card(attachments, new Thickness(10, 3, 10, 4));
        _dropSurface.AllowDrop = true;
        _dropSurface.PreviewDragOver += OnDragOver;
        _dropSurface.PreviewDrop += async (_, e) =>
        {
            e.Handled = true;
            if (CanAddFiles && (e.AllowedEffects & DragDropEffects.Copy) != 0 && LocalDropFiles(e.Data) is { Length: > 0 } paths)
                await AddPathsAsync(paths);
        };
        _dropSurface.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(_dropSurface, Dock.Bottom);
        _editor.Children.Add(_dropSurface);
        var messageArea = new Grid();
        messageArea.Children.Add(_body);
        messageArea.Children.Add(_richEditor);
        _editor.Children.Add(messageArea);
        shell.Children.Add(_editor);
        Content = shell;
        AddFormattingControls(editorOptions);
        _openPgp.SelectionChanged += (_, _) => Changed();

        foreach (var input in new[] { _to, _cc, _bcc, _subject, _body })
            input.TextChanged += (_, _) => Changed();
        _account.SelectionChanged += (_, _) => { if (!_loading) LoadKnownRecipients(); HandleSignatureAccountChange(); Changed(); };
        _includeSignature.Checked += (_, _) => Changed();
        _includeSignature.Unchecked += (_, _) => Changed();
        _files.SelectionChanged += (_, _) => UpdateControls();
        _fontSize.SelectionChanged += (_, _) => PreferencesChanged();
        _spellCheck.Checked += (_, _) => PreferencesChanged();
        _spellCheck.Unchecked += (_, _) => PreferencesChanged();
        _autoSave.Checked += (_, _) => PreferencesChanged();
        _autoSave.Unchecked += (_, _) => PreferencesChanged();
        ConfigureCompletion();
        Loaded += async (_, _) => await LoadContactSuggestionsAsync();
        _saveTimer.Tick += async (_, _) => await AutoSaveAsync();
        Closing += OnClosing;
        Closed += (_, _) => { _saveTimer.Stop(); _completion.IsOpen = false; };
        try { _preferences = _store.EditorPreferences(); }
        catch (Exception) { /* The editor can still be used if its local settings are unavailable. */ }
        ApplyPreferences();
        LoadDraft(initial);
        if (initial.Revision == Guid.Empty && (initial.Body.Length > 0 || initial.Subject.Length > 0 || initial.To.Length > 0))
            Changed();
        if (initial.Revision == Guid.Empty)
        {
            try
            {
                if (_store.List().Any(draft => draft.State == OutgoingState.Editable && draft.AutomaticallySaved))
                    ShowStatus("Unter „Entwürfe öffnen“ kannst du automatisch gesicherte Entwürfe wieder aufnehmen.");
            }
            catch (Exception) { ShowStatus("Die geschützte Entwurfsablage ist derzeit nicht verfügbar.", true); }
        }
    }

    private AccountConfig? Account => _account.SelectedItem as AccountConfig;
    private OutgoingDraft Snapshot()
    {
        var rich = _format.SelectedIndex == 1 ? _richEditor.Snapshot() : null;
        return _draft with
        {
            AccountId = Account?.Id ?? _draft.AccountId, To = _to.Text, Cc = _cc.Text, Bcc = _bcc.Text,
            Subject = _subject.Text, Body = rich?.PlainText ?? _body.Text, Document = rich?.Document,
            IncludeSignature = _includeSignature.IsChecked == true, Attachments = _attachments.ToArray(), PrivateContactScopes = SelectedPrivateScopes(),
            OpenPgp = _openPgp.SelectedValue is OpenPgpMode mode ? mode : _draft.OpenPgp
        };
    }

    private void LoadDraft(OutgoingDraft draft)
    {
        _completion.IsOpen = false;
        _loading = true;
        _draft = draft;
        _privateRecipients.Clear();
        foreach (var binding in draft.PrivateContactScopes ?? []) _privateRecipients[binding.Key] = binding.Value;
        _account.SelectedValue = draft.AccountId;
        _to.Text = draft.To;
        _cc.Text = draft.Cc;
        _bcc.Text = draft.Bcc;
        _ccRow.Visibility = string.IsNullOrWhiteSpace(draft.Cc) ? Visibility.Collapsed : Visibility.Visible;
        _bccRow.Visibility = string.IsNullOrWhiteSpace(draft.Bcc) ? Visibility.Collapsed : Visibility.Visible;
        _subject.Text = draft.Subject;
        _body.Text = draft.Body;
        _openPgp.SelectedValue = draft.OpenPgp;
        LoadFormattedBody(draft);
        _includeSignature.IsChecked = draft.IncludeSignature;
        _attachments.Clear();
        _attachments.AddRange(draft.Attachments);
        RefreshFiles();
        _loading = false;
        _modified = false;
        _editGeneration++;
        LoadKnownRecipients();
        SetWatcherStatus(draft.State == OutgoingState.Editable ? "ⓘ Wartet auf Prüfung" : "ⓘ " + draft.StateLabel);
        ShowStatus(draft.State == OutgoingState.Editable ? (draft.Revision == Guid.Empty ? "" : "Lokaler Entwurf geöffnet.") :
            $"{draft.StateLabel}. Nachrichtenkennung: {draft.MessageId}");
        if (_formatLoadProblem.Length > 0) ShowStatus(_formatLoadProblem, true);
        UpdateControls();
    }

    private void Changed()
    {
        if (_loading || _draft.State != OutgoingState.Editable) return;
        _modified = true;
        _editGeneration++;
        SetWatcherStatus("ⓘ Eingaben geändert · erneut prüfen");
        UpdateControls();
    }

    private void UpdateControls()
    {
        var editable = _draft.State == OutgoingState.Editable;
        _commands.IsEnabled = !_busy && !_autoSaveRunning;
        _toolbar.IsEnabled = !_busy && !_autoSaveRunning;
        _editor.IsEnabled = !_busy;
        _autoSave.IsEnabled = !_autoSaveRunning;
        _spellCheck.IsEnabled = !_autoSaveRunning;
        _account.IsEnabled = editable;
        _includeSignature.IsEnabled = editable;
        _format.IsEnabled = editable;
        _richEditor.IsReadOnly = !editable || _busy;
        foreach (var input in new[] { _to, _cc, _bcc, _subject, _body }) input.IsReadOnly = !editable;
        _review.IsEnabled = editable;
        _save.IsEnabled = editable;
        _copy.Visibility = editable ? Visibility.Collapsed : Visibility.Visible;
        _removeEntry.Visibility = _draft.Revision != Guid.Empty && _draft.State is OutgoingState.Editable or OutgoingState.Accepted
            ? Visibility.Visible : Visibility.Collapsed;
        _addFiles.IsEnabled = editable;
        _removeFile.IsEnabled = editable && !_autoSaveRunning && _files.SelectedIndex >= 0;
        _confirmRestoredAttachments.Visibility = editable && _draft.AttachmentsToReselect > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecipientToggle(_showCc, _ccRow, _cc, "CC");
        UpdateRecipientToggle(_showBcc, _bccRow, _bcc, "BCC");
        UpdateSaveStatus();
    }

    private void ShowStatus(string text, bool warning = false)
    {
        _status.Text = text;
        _status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _status.Foreground = ComposeUi.Brush(warning ? "Danger" : "Info");
    }

    private bool SaveDraft()
    {
        try
        {
            ConfirmFallback();
            _draft = _store.Save(Snapshot() with { AutomaticallySaved = false });
            _modified = false;
            ShowStatus("Entwurf in der geschützten lokalen Ablage gespeichert.");
            UpdateControls();
            return true;
        }
        catch (Exception error)
        {
            ShowStatus("Der Entwurf konnte nicht gespeichert werden. " + LocalError(error), true);
            return false;
        }
    }

    private void OpenDrafts()
    {
        if (!KeepChanges()) return;
        try
        {
            var drafts = _store.List();
            if (drafts.Length == 0) { ShowStatus("Es gibt noch keine gespeicherten Entwürfe."); return; }
            var list = new ListBox { ItemsSource = drafts.Select(draft =>
                $"{draft.ModifiedAt:dd.MM.yyyy HH:mm} · {(draft.AutomaticallySaved ? "Automatisch gesichert" : draft.StateLabel)} · {(draft.Subject.Length == 0 ? "(Ohne Betreff)" : draft.Subject)}").ToArray() };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            var dialog = ComposeUi.Dialog(this, "Lokale Entwürfe und Versandverlauf", 710, 430);
            var panel = new DockPanel { Margin = new Thickness(12) };
            var open = ComposeUi.Button("Auswahl öffnen", "Den markierten Entwurf wieder aufnehmen oder seinen Versandstatus ansehen.", () =>
            {
                if (list.SelectedIndex >= 0) dialog.DialogResult = true;
            });
            DockPanel.SetDock(open, Dock.Bottom);
            LocalContextMenu.SelectUnderPointer(list);
            var draftMenu = new ContextMenu();
            list.ContextMenu = draftMenu;
            list.ContextMenuOpening += (_, args) =>
            {
                draftMenu.Items.Clear();
                if (list.SelectedIndex < 0) { args.Handled = true; return; }
                draftMenu.Items.Add(LocalContextMenu.Action("Auswahl öffnen", "Den lokalen Entwurf oder Versandzustand öffnen.",
                    () => dialog.DialogResult = true, true));
            };
            panel.Children.Add(open);
            panel.Children.Add(list);
            dialog.Content = panel;
            if (dialog.ShowDialog() == true) LoadDraft(drafts[list.SelectedIndex]);
        }
        catch (Exception error) { ShowStatus("Die lokale Ablage ist nicht lesbar. " + LocalError(error), true); }
    }

    private void CopyLockedDraft()
    {
        if (_draft.State is OutgoingState.Uncertain or OutgoingState.Submitting &&
            MessageBox.Show(this, "Prüfe zuerst anhand der Nachrichtenkennung, ob die Nachricht bereits angenommen wurde. Eine neue Übergabe könnte eine doppelte Zustellung auslösen. Jetzt bewusst einen neuen Entwurf anlegen?",
                "Versandstatus prüfen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        LoadDraft(_draft with { Id = Guid.NewGuid(), Revision = Guid.Empty, State = OutgoingState.Editable, MessageId = "", SentCopySaved = null, AutomaticallySaved = false });
        Changed();
    }

    private void RemoveLocalEntry()
    {
        var warning = _draft.State == OutgoingState.Accepted && _draft.SentCopySaved != true
            ? " Eine Kopie im Ordner „Gesendet“ ist bislang nicht bestätigt." : "";
        if (MessageBox.Show(this, "Diesen Eintrag einschließlich seines Inhalts aus der lokalen Entwurfsablage entfernen?" + warning,
                "Lokalen Eintrag entfernen", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            _store.RemoveLocalEntry(_draft);
            var accountId = Account?.Id ?? "";
            LoadDraft(new OutgoingDraft { AccountId = accountId, ExpectedAccountId = accountId });
            ShowStatus("Lokaler Eintrag entfernt.");
        }
        catch (Exception error) { ShowStatus("Der lokale Eintrag konnte nicht entfernt werden. " + LocalError(error), true); }
    }

    private bool KeepChanges()
    {
        if (!_modified) return true;
        var choice = MessageBox.Show(this, "Es gibt ungespeicherte Änderungen. Möchtest du sie als lokalen Entwurf speichern? „Nein“ behält die zuletzt gespeicherte Fassung.",
            "Änderungen am Entwurf", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        return choice == MessageBoxResult.No || choice == MessageBoxResult.Yes && SaveDraft();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_autoSaveRunning)
        {
            _closeAfterAutoSave = true;
            e.Cancel = true;
            return;
        }
        e.Cancel = _busy || !KeepChanges();
    }

    private void ApplyPreferences()
    {
        _settingPreferences = true;
        _fontSize.SelectedItem = _preferences.FontSize;
        _body.FontSize = _preferences.FontSize;
        _spellCheck.IsChecked = _preferences.GermanSpellCheck;
        _body.SpellCheck.IsEnabled = _preferences.GermanSpellCheck;
        _richEditor.SpellCheckEnabled = _preferences.GermanSpellCheck;
        _autoSave.IsChecked = _preferences.AutoSave;
        _saveTimer.IsEnabled = _preferences.AutoSave;
        _settingPreferences = false;
        UpdateSaveStatus();
    }

    private void PreferencesChanged()
    {
        if (_settingPreferences) return;
        var previous = _preferences;
        var change = previous with { FontSize = _fontSize.SelectedItem is int size ? size : previous.FontSize,
            GermanSpellCheck = _spellCheck.IsChecked == true, AutoSave = _autoSave.IsChecked == true };
        try { _store.SaveEditorPreferences(change); _preferences = change; _failedSaveGeneration = -1; }
        catch (Exception) { ShowStatus("Die Editor-Einstellungen konnten nicht gespeichert werden.", true); }
        ApplyPreferences();
    }

    private async Task AutoSaveAsync()
    {
        if (!_preferences.AutoSave || !_modified || _busy || _autoSaveRunning || _draft.State != OutgoingState.Editable ||
            _failedSaveGeneration == _editGeneration || _formatLoadProblem.Length > 0) return;
        var generation = _editGeneration;
        _autoSaveRunning = true;
        UpdateControls();
        try
        {
            var snapshot = Snapshot() with { AutomaticallySaved = true };
            _draft = await Task.Run(() => _store.Save(snapshot));
            _modified = _editGeneration != generation;
        }
        catch (Exception error)
        {
            _failedSaveGeneration = generation;
            ShowStatus("Automatische Sicherung fehlgeschlagen. " + LocalError(error), true);
        }
        finally
        {
            _autoSaveRunning = false;
            UpdateControls();
            if (_closeAfterAutoSave)
            {
                _closeAfterAutoSave = false;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }

    private void UpdateSaveStatus()
    {
        _saveStatus.Text = _autoSaveRunning ? "Lokale Sicherung läuft …" :
            _modified ? (_preferences.AutoSave ? "Ungespeicherte Änderungen · automatische Sicherung aktiv" : "Ungespeicherte Änderungen") :
            _draft.AutomaticallySaved ? $"Automatisch gesichert · {_draft.ModifiedAt:HH:mm:ss}" :
            _draft.Revision != Guid.Empty ? $"Lokal gespeichert · {_draft.ModifiedAt:HH:mm:ss}" :
            _preferences.AutoSave ? "Automatische Sicherung aktiv" : "Automatische Sicherung aus";
    }

    private void SetWatcherStatus(string message) => _watcherStatus.Text = "Versand-Wächter · " + message;

    private void ShowSignaturePreview()
    {
        if (Account is not { } account) { ShowStatus("Wähle zuerst ein Absenderkonto.", true); return; }
        try
        {
            var (managed, legacy) = ResolveSignature(_draft, account);
            var signature = managed?.Text ?? legacy;
            var text = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Text = string.IsNullOrWhiteSpace(signature) ? "Für dieses Konto ist keine Signatur gespeichert." : "-- \n" + signature };
            var dialog = ComposeUi.Dialog(this, "Signaturvorschau · " + account.Email, 580, 310);
            var panel = new DockPanel { Margin = new Thickness(12) };
            var label = ComposeUi.Text(_includeSignature.IsChecked == true ? "Signatur für diese Nachricht aktiviert." :
                "Signatur für diese Nachricht deaktiviert.", 12);
            DockPanel.SetDock(label, Dock.Top);
            panel.Children.Add(label);
            var close = ComposeUi.Button("Schließen", "Die Signaturvorschau schließen.", dialog.Close);
            DockPanel.SetDock(close, Dock.Bottom);
            panel.Children.Add(close);
            panel.Children.Add(text);
            dialog.Content = panel;
            dialog.ShowDialog();
        }
        catch (Exception error) { ShowStatus("Die Signaturvorschau konnte nicht geladen werden. " + LocalError(error), true); }
    }

    private void EditSignature()
    {
        if (Account is not { } account) { ShowStatus("Wähle zuerst ein Absenderkonto.", true); return; }
        try
        {
            var editor = new TextBox { Text = _store.Signature(account.Id), MaxLength = 4000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            editor.ToolTip = "Nurtext-Signatur für dieses Konto. Eine leere Signatur wird nicht angehängt.";
            var dialog = ComposeUi.Dialog(this, "Signatur · " + account.Email, 570, 330);
            var panel = new DockPanel { Margin = new Thickness(12) };
            var save = ComposeUi.Button("Signatur speichern", "Die Signatur für dieses Konto lokal speichern.", () => dialog.DialogResult = true);
            DockPanel.SetDock(save, Dock.Bottom);
            panel.Children.Add(save);
            panel.Children.Add(editor);
            dialog.Content = panel;
            if (dialog.ShowDialog() == true) _store.SaveSignature(account.Id, editor.Text);
        }
        catch (Exception error) { ShowStatus("Die Signatur konnte nicht verarbeitet werden. " + LocalError(error), true); }
    }

    private async Task AddAttachmentsAsync()
    {
        var dialog = new OpenFileDialog { Multiselect = true, CheckFileExists = true, DereferenceLinks = false, Title = "Lokale Dateien als Anhänge auswählen" };
        if (dialog.ShowDialog(this) != true) return;
        await AddPathsAsync(dialog.FileNames);
    }

    private bool CanAddFiles => !_busy && !_autoSaveRunning && _draft.State == OutgoingState.Editable;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = CanAddFiles && (e.AllowedEffects & DragDropEffects.Copy) != 0 && e.Data.GetDataPresent(DataFormats.FileDrop, false)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    internal static string[] LocalDropFiles(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop, false) && data.GetData(DataFormats.FileDrop, false) is string[] paths ? paths : [];

    private async Task AddPathsAsync(string[] paths)
    {
        if (!CanAddFiles || paths.Length == 0) return;
        await BusyAsync(async () =>
        {
            var rejected = 0;
            foreach (var path in paths)
            {
                if (_attachments.Count >= OutgoingReviewer.MaxFiles) { rejected++; continue; }
                try
                {
                    var selected = await Task.Run(() => OutgoingReviewer.SelectFile(path));
                    if (_attachments.Any(file => file.Path.Equals(selected.Path, StringComparison.OrdinalIgnoreCase)) ||
                        selected.Size + _attachments.Sum(file => file.Size) > OutgoingReviewer.MaxTotalBytes) { rejected++; continue; }
                    _attachments.Add(selected);
                    Changed();
                }
                catch (Exception) { rejected++; }
            }
            RefreshFiles();
            ShowStatus(rejected == 0 ? "Anhangsliste aktualisiert." :
                $"{rejected} Datei(en) konnten nicht übernommen werden. Prüfe lokalen Pfad, Zugriff, Wiederholungen und die Grenzen von 12 MiB je Datei und 20 MiB insgesamt.", rejected > 0);
        });
    }

    private void RefreshFiles()
    {
        _files.ItemsSource = _attachments.Select(file =>
        {
            var row = new DockPanel { Margin = new Thickness(2, 0, 2, 0) };
            var size = ComposeUi.Text(FormatSize(file.Size), 11);
            size.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(size, Dock.Right);
            row.Children.Add(size);
            var name = Path.GetFileName(file.Path);
            row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name, FontSize = 12 });
            return row;
        }).ToArray();
        _files.Visibility = _attachments.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _fileSummary.Text = _attachments.Count == 0 ? "Keine Anhänge" : $"Anhänge ({_attachments.Count}) · {FormatSize(_attachments.Sum(file => file.Size))}";
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):N1} MiB" :
        bytes >= 1024 ? $"{bytes / 1024d:N1} KiB" : $"{bytes:N0} Byte";

    private void RemoveAttachment()
    {
        if (_files.SelectedIndex < 0) return;
        _attachments.RemoveAt(_files.SelectedIndex);
        RefreshFiles();
        Changed();
    }

    private async Task CheckSmtpAsync()
    {
        if (Account is not { } account) { ShowStatus("Wähle zuerst ein Absenderkonto.", true); return; }
        await BusyAsync(async () =>
        {
            ShowStatus("Verschlüsselte Verbindung und SMTP-Anmeldung werden geprüft …");
            var result = await _mail.TestSmtpConnectionAsync(account);
            ShowStatus(result.Detail + " Es wurde keine Nachricht übergeben.", result.Authenticated != true);
        });
    }

    private async Task ReviewAndSendAsync()
    {
        var closeComposer = false;
        var copyDraft = false;
        await BusyAsync(async () =>
        {
            ConfirmFallback();
            var snapshot = Snapshot();
            var account = Account?.Copy();
            SetWatcherStatus("ⓘ Lokale Prüfung läuft");
            ShowStatus("Adressen, Text und Anhänge werden lokal geprüft …");
            var review = await Task.Run(() =>
            {
                var (managed, legacy) = account is null ? (null, "") : ResolveSignature(snapshot, account);
                return OutgoingReviewer.Review(snapshot, account, account is null ? [] : _store.KnownRecipients(account.Id), legacy, managed);
            });
            try
            {
                var contactFindings = await Task.Run(() => ReviewContacts(review, account?.Id));
                var findings = contactFindings.Where(finding => finding.AttentionRequired).Take(20)
                    .Select(finding => new OutgoingFinding("Kontakt-Wächter · " + finding.Label, finding.Detail + " " + finding.Advice)).ToList();
                review = review with { Findings = [.. review.Findings, .. findings], OpenPgp = snapshot.OpenPgp };
                if (OfflineNetwork.IsOffline)
                    review = review with { Findings = [.. review.Findings, new OutgoingFinding(
                        "Versand im Offline-Modus gesperrt", "Speichere die Nachricht als geschützten Entwurf. Nach dem Wechsel in den Online-Modus prüfst und bestätigst du den Versand erneut.", true)] };
                try
                {
                    if (review.CanSend && snapshot.OpenPgp != OpenPgpMode.None)
                    {
                        var plan = await Task.Run(() => OpenPgpDesktop.Vault.Plan(snapshot.OpenPgp, account!.Email,
                            review.Recipients.Select(address => address.Address), review.Bcc.Length > 0));
                        review = review with { KeyPlan = plan };
                    }
                }
                catch (InvalidDataException error) when (snapshot.OpenPgp != OpenPgpMode.None)
                {
                    review = review with { Findings = [.. review.Findings, new OutgoingFinding("OpenPGP-Vorbereitung fehlgeschlagen", error.Message, true)] };
                }
                using var approved = review.CanSend && snapshot.OpenPgp == OpenPgpMode.None
                    ? await Task.Run(() => OutgoingDelivery.Prepare(review)) : null;
                review = review with { Approved = approved };
                if (approved is { Size: > 8 * 1024 * 1024 })
                    review = review with { Findings = [.. review.Findings, new OutgoingFinding(
                        "Große vorbereitete MIME-Nachricht", "Prüfe, ob dein Anbieter und die Empfänger diese Nachrichtengröße akzeptieren.")] };
                SetWatcherStatus(review.CanSend ? "ⓘ Geprüft · wartet auf Freigabe" : "⚠ Freigabe gesperrt · Eingaben prüfen");
                var preview = new OutgoingReviewWindow(review, owner => new ContactWatcherWindow(contactFindings) { Owner = owner, Icon = Icon }.ShowDialog()) { Owner = this };
                if (preview.ShowDialog() != true)
                {
                    SetWatcherStatus(preview.Cancelled ? "ⓘ Versand abgebrochen" :
                        review.CanSend ? "ⓘ Freigabe ausstehend · Nachricht wird bearbeitet" : "⚠ Sperrgründe beheben");
                    ShowStatus(preview.Cancelled ? "Versand abgebrochen. Du kannst den Entwurf speichern." : "Nachricht weiter bearbeiten.");
                    return;
                }
                if (!CryptographicOperations.FixedTimeEquals(review.DraftDigest, OutgoingMime.DraftDigest(Snapshot())))
                {
                    ShowStatus("Die Nachricht wurde seit der Prüfung verändert. Prüfe und bestätige sie erneut.", true);
                    return;
                }
                using var protectedApproval = review.KeyPlan is { } keyPlan ? await PrepareOpenPgpAsync(review, keyPlan) : null;
                if (review.KeyPlan is not null && protectedApproval is null) return;
                if (protectedApproval is not null) review = review with { Approved = protectedApproval };
                ShowStatus("Verbindliche SMTP-Übergabe läuft …");
                SetWatcherStatus("ⓘ SMTP-Übergabe läuft");
                var result = await Task.Run(() => _mail.SubmitReviewedAsync(snapshot, review, _store));
                _draft = result.Draft;
                _modified = false;
                SetWatcherStatus((result.State == OutgoingState.Accepted && result.CopySaved == true ? "✓ " : "⚠ ") +
                    (result.State == OutgoingState.Editable ? "Keine SMTP-Übergabe" : result.Draft.StateLabel));
                var detail = result.Detail + $" Nachrichtenkennung: {result.Draft.MessageId}";
                ShowStatus(detail, result.State != OutgoingState.Accepted || result.CopySaved != true);
                closeComposer = _preferences.CloseAfterSuccess && result.State == OutgoingState.Accepted && result.CopySaved == true;
                if (!closeComposer)
                {
                    var outcome = new OutgoingResultWindow(result) { Owner = this, Icon = Icon };
                    outcome.ShowDialog();
                    closeComposer = outcome.CloseComposer;
                    copyDraft = outcome.CopyAsDraft;
                }
            }
            finally { foreach (var file in review.Files) CryptographicOperations.ZeroMemory(file.Bytes); }
        });
        if (copyDraft) CopyLockedDraft();
        if (closeComposer) Close();
    }

    private async Task<ApprovedMail?> PrepareOpenPgpAsync(OutgoingReview review, OpenPgpPlan plan)
    {
        char[]? passphrase = null;
        try
        {
            if (await Task.Run(() => OpenPgpDesktop.Vault.Revision) != plan.Revision)
                throw new InvalidDataException("Die Schlüsselauswahl hat sich geändert. Prüfe und bestätige den Versand erneut.");
            if (plan.Signer is not null)
            {
                passphrase = OpenPgpCenterWindow.AskSecret(this, "Bestätigte Nachricht signieren",
                    "Gib die Passphrase für den privaten Signaturschlüssel einmalig ein. Mit „Weiter“ wird der bestätigte Versand vorbereitet.");
                if (passphrase is null)
                {
                    ShowStatus("Die Signatur wurde abgebrochen. Es wurde keine Nachricht übergeben.");
                    return null;
                }
            }
            return await Task.Run(() => OutgoingDelivery.Prepare(review, passphrase));
        }
        catch (InvalidDataException error)
        {
            ShowStatus(error.Message + " Es wurde keine Nachricht übergeben.", true);
            return null;
        }
        finally { if (passphrase is not null) Array.Clear(passphrase); }
    }

    private async Task BusyAsync(Func<Task> operation)
    {
        if (_busy || _autoSaveRunning) return;
        _busy = true;
        _completion.IsOpen = false;
        UpdateControls();
        try { await operation(); }
        catch (Exception error) { ShowStatus("Der Vorgang konnte nicht abgeschlossen werden. " + LocalError(error), true); }
        finally { _busy = false; UpdateControls(); }
    }

    private static DataTemplate AccountTemplate()
    {
        var element = new FrameworkElementFactory(typeof(TextBlock));
        element.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var name = new MultiBinding { StringFormat = "{0} · {1}" };
        name.Bindings.Add(new Binding(nameof(AccountConfig.DisplayName)));
        name.Bindings.Add(new Binding(nameof(AccountConfig.Email)));
        element.SetBinding(TextBlock.TextProperty, name);
        element.SetBinding(ToolTipService.ToolTipProperty, new Binding(nameof(AccountConfig.Email)));
        return new DataTemplate(typeof(AccountConfig)) { VisualTree = element };
    }

    private static Border Card(UIElement child, Thickness padding) => new()
    {
        Child = child, Padding = padding, CornerRadius = new CornerRadius(10),
        Background = AppearanceTheme.Brush("Panel"), BorderBrush = ComposeUi.Brush("Line"), BorderThickness = new Thickness(1)
    };

    private static Grid EditorField(string label, Control field)
    {
        var row = ComposeUi.Field(label, field);
        row.Margin = new Thickness(0, 0, 0, 3);
        field.MinHeight = 26;
        return row;
    }


    private void ToggleRecipientRow(Grid row, TextBox field)
    {
        _completion.IsOpen = false;
        row.Visibility = row.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateControls();
        if (row.Visibility == Visibility.Visible) field.Focus();
    }

    private static void UpdateRecipientToggle(Button button, Grid row, TextBox field, string label)
    {
        var visible = row.Visibility == Visibility.Visible;
        button.Content = label + (visible ? " −" : string.IsNullOrWhiteSpace(field.Text) ? " +" : " · belegt");
        button.ToolTip = visible
            ? $"{label} einklappen. Eingetragene Adressen bleiben erhalten und werden in der Freigabe angezeigt."
            : $"{label} einblenden und eingetragene Adressen prüfen.";
        AutomationProperties.SetName(button, visible ? $"{label} einklappen" : $"{label} einblenden");
    }

    private void LoadKnownRecipients()
    {
        _completion.IsOpen = false;
        try { _knownRecipients = Account is { } account ? _store.KnownRecipients(account.Id) : []; }
        catch (Exception) { _knownRecipients = []; }
    }

    private void ConfigureCompletion()
    {
        AutomationProperties.SetName(_suggestions, "Lokale Adressvorschläge");
        _suggestions.DisplayMemberPath = nameof(AddressSuggestion.Label);
        _suggestions.ToolTip = "Mit Pfeiltasten auswählen und mit Eingabe übernehmen. Esc schließt die Liste.";
        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(FocusableProperty, false));
        _suggestions.ItemContainerStyle = itemStyle;
        _completion.Child = Card(_suggestions, new Thickness(4));
        foreach (var field in new[] { _to, _cc, _bcc })
        {
            LocalContextMenu.TextEditing(field);
            var target = field == _to ? ContactRecipientField.To : field == _cc ? ContactRecipientField.Cc : ContactRecipientField.Bcc;
            var pick = LocalContextMenu.Action("Aus Adressbuch wählen …", "Empfänger aus diesem Adressbuch ausdrücklich für das angezeigte Feld übernehmen.", () => OpenRecipientBook(target), true);
            field.ContextMenu.Items.Add(pick);
            field.ContextMenuOpening += (_, _) => pick.IsEnabled = !_busy && !field.IsReadOnly && Account is not null;
            field.TextChanged += (_, _) => ShowCompletions(field);
            field.SelectionChanged += (_, _) => ShowCompletions(field);
            field.GotKeyboardFocus += (_, _) => ShowCompletions(field);
            field.LostKeyboardFocus += (_, _) => _completion.IsOpen = false;
            field.PreviewKeyDown += (_, e) => OnCompletionKey(field, e);
        }
        _suggestions.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_completion.PlacementTarget is TextBox field && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(_suggestions, source) is ListBoxItem { Content: AddressSuggestion selected })
            {
                CompleteAddress(field, selected);
                e.Handled = true;
            }
        };
    }

    private void ShowCompletions(TextBox field)
    {
        if (_loading || _busy || field.IsReadOnly || !field.IsKeyboardFocused || field.SelectionLength != 0)
        {
            if (_completion.PlacementTarget == field) _completion.IsOpen = false;
            return;
        }
        var contacts = PlatformServices.AddressBook;
        var matches = contacts.Unavailable ? new ContactIndex([]).Suggest(field.Text, field.CaretIndex, Account?.Id, _knownRecipients) :
            contacts.Index.Suggest(field.Text, field.CaretIndex, Account?.Id, _knownRecipients);
        if (matches.Length == 0) { _completion.IsOpen = false; return; }
        if (_completion.PlacementTarget != field || _suggestions.ItemsSource is not AddressSuggestion[] previous ||
            !matches.SequenceEqual(previous))
        {
            _completion.PlacementTarget = field;
            _suggestions.ItemsSource = matches;
        }
        _completion.IsOpen = true;
    }

    private void OnCompletionKey(TextBox field, KeyEventArgs e)
    {
        if (!_completion.IsOpen || _completion.PlacementTarget != field) return;
        if (e.Key is Key.Up or Key.Down)
        {
            _suggestions.SelectedIndex = Math.Clamp(_suggestions.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, _suggestions.Items.Count - 1);
            _suggestions.ScrollIntoView(_suggestions.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _suggestions.SelectedItem is AddressSuggestion selected)
        {
            CompleteAddress(field, selected);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _completion.IsOpen = false;
            e.Handled = true;
        }
    }

    private void CompleteAddress(TextBox field, AddressSuggestion selected)
    {
        var replacement = RecipientCompletion.Insert(field.Text, field.CaretIndex, selected.Address);
        if (replacement.Text.Length <= field.MaxLength)
        {
            if (selected.StoredContact && Account is { } account && !PlatformServices.AddressBook.Current.Contacts.Any(contact =>
                contact.AccountId is null && contact.Emails.Contains(selected.Address, StringComparer.OrdinalIgnoreCase)))
                _privateRecipients[selected.Address] = account.Id;
            field.Text = replacement.Text;
            field.CaretIndex = replacement.Caret;
        }
        _completion.IsOpen = false;
    }

    private void ConfigureSpellingMenu()
    {
        foreach (var field in new[] { _to, _cc, _bcc, _subject }) LocalContextMenu.TextEditing(field);
        var attachmentMenu = new ContextMenu();
        _files.ContextMenu = attachmentMenu;
        LocalContextMenu.SelectUnderPointer(_files);
        _files.ContextMenuOpening += (_, _) =>
        {
            attachmentMenu.Items.Clear();
            attachmentMenu.Items.Add(LocalContextMenu.Action("Dateien hinzufügen …", "Lokale Dateien zum Entwurf auswählen.",
                async () => await AddAttachmentsAsync(), _addFiles.IsEnabled));
            attachmentMenu.Items.Add(LocalContextMenu.Action("Anhang aus Entwurf entfernen", "Den Anhangsverweis entfernen. Die Datei bleibt erhalten.",
                RemoveAttachment, _removeFile.IsEnabled && _files.SelectedIndex >= 0));
        };
        var menu = new ContextMenu();
        _body.ContextMenu = menu;
        _body.ContextMenuOpening += (_, e) =>
        {
            menu.Items.Clear();
            var position = e.CursorLeft < 0 ? _body.CaretIndex : _body.GetCharacterIndexFromPoint(new Point(e.CursorLeft, e.CursorTop), false);
            var spelling = _body.SpellCheck.IsEnabled && position >= 0 && position < _body.Text.Length && !_body.IsReadOnly
                ? _body.GetSpellingError(position) : null;
            if (spelling is not null)
            {
                var proposed = new MenuItem { Header = "Rechtschreibvorschläge", ToolTip = "Lokale Vorschläge für das markierte Wort." };
                foreach (var suggestion in spelling.Suggestions.Take(8))
                {
                    var option = new MenuItem { Header = suggestion, ToolTip = "Das Wort durch diesen Vorschlag ersetzen." };
                    option.Click += (_, _) => spelling.Correct(suggestion);
                    proposed.Items.Add(option);
                }
                if (proposed.Items.Count == 0) proposed.Items.Add(new MenuItem { Header = "Keine Vorschläge vorhanden", IsEnabled = false });
                menu.Items.Add(proposed);
                menu.Items.Add(new Separator());
            }
            Add("Rückgängig", "Die letzte Texteingabe rückgängig machen.", ApplicationCommands.Undo);
            Add("Ausschneiden", "Den markierten Text ausschneiden.", ApplicationCommands.Cut);
            Add("Kopieren", "Den markierten Text kopieren.", ApplicationCommands.Copy);
            Add("Einfügen", "Text aus der Zwischenablage einfügen.", ApplicationCommands.Paste);
            Add("Alles markieren", "Den gesamten Nachrichtentext markieren.", ApplicationCommands.SelectAll);
        };

        void Add(string label, string tip, RoutedUICommand command) =>
            menu.Items.Add(new MenuItem { Header = label, ToolTip = tip, Command = command, CommandTarget = _body });
    }

    private static string LocalError(Exception error) => error is InvalidOperationException
        ? "Prüfe den Entwurfszustand und die Eingabegrenzen. Öffne einen gespeicherten Entwurf bei Bedarf erneut."
        : "Prüfe Zugriff und freien Platz für die lokale Ablage.";
}
