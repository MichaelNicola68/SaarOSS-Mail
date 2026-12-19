// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private OutgoingDraftStore _composeStore = null!;
    private (MailSummary Header, SafeMessageContent Content, MessageSafetyReport? Evidence)? _composeSource;
    private Button? _composeNew, _composeReply, _composeReplyAll, _composeForward, _composeDrafts, _composeSignatures;

    private void AddComposeTools()
    {
        _composeStore = new(_profile);
        _composeNew = Button("Neue Nachricht", "Den Nachrichteneditor öffnen. Entwürfe können auch offline erstellt werden.", () => OpenComposerAsync(CompositionKind.New));
        _composeNew.Classes.Add("primary");
        _composeReply = Button("Antworten", "Einen Antwortentwurf für die geladene Nachricht öffnen.", () => OpenComposerAsync(CompositionKind.Reply));
        _composeReplyAll = Button("Allen antworten", "Die Antwortadresse und sichtbare An- und CC-Empfänger vorbefüllen.", () => OpenComposerAsync(CompositionKind.Reply, all: true));
        _composeForward = Button("Weiterleiten", "Die ursprüngliche Nachricht als Nurtextzitat in einen neuen Entwurf übernehmen.", () => OpenComposerAsync(CompositionKind.Forward));
        _composeDrafts = Button("Lokale Entwürfe …", "Geschützte Entwürfe und frühere Versandzustände öffnen.", async () =>
        {
            if (await PickDraftAsync(this) is { } draft) await ShowComposerAsync(draft);
        });
        _composeSignatures = Button("Signaturen …", "Gemeinsame und kontobezogene Signaturen samt Standardzuordnungen verwalten.", () => ManageSignaturesAsync(this));
        KeyDown += async (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.N && _composeNew.IsEnabled)
            {
                e.Handled = true;
                await OpenComposerAsync(CompositionKind.New);
            }
        };
        RefreshComposeActions();
    }

    private bool CanRespondTo(MessageIdentity? identity = null) =>
        _profileLoaded && !_hasProfileFailure && !_closing && _archive is null && _composeSource is { } source &&
        _displayedLiveIdentity == source.Header.Identity && (identity is null || identity == source.Header.Identity);

    private void AddComposeContextMenu(ContextMenu menu, MessageIdentity identity)
    {
        menu.Items.Add(new Separator());
        foreach (var (title, kind, all) in new[] { ("Antworten", CompositionKind.Reply, false),
            ("Allen antworten", CompositionKind.Reply, true), ("Weiterleiten", CompositionKind.Forward, false) })
        {
            var entry = new MenuItem { Header = title };
            entry.Click += async (_, _) => { if (CanRespondTo(identity)) await OpenComposerAsync(kind, all); };
            menu.Items.Add(entry);
            menu.Opening += (_, _) =>
            {
                entry.IsEnabled = CanRespondTo(identity);
                Configure(entry, title, entry.IsEnabled ? "Einen Entwurf für diese geöffnete Nachricht erstellen." :
                    "Öffne zuerst den lesbaren Inhalt dieser Nachricht im Lesebereich.");
            };
        }
    }

    private void RefreshComposeActions()
    {
        if (_composeNew is null) return;
        var usable = _profileLoaded && !_hasProfileFailure && !_closing;
        _composeNew.IsEnabled = usable;
        _composeDrafts!.IsEnabled = usable;
        _composeSignatures!.IsEnabled = usable;
        var source = CanRespondTo();
        foreach (var button in new[] { _composeReply!, _composeReplyAll!, _composeForward! }) button.IsEnabled = source;
        const string missingSource = "Öffne zuerst eine Nachricht, deren Inhalt gelesen werden kann.";
        ToolTip.SetTip(_composeReply!, source ? "Die Antwortadresse prüfen und einen Entwurf öffnen." : missingSource);
        ToolTip.SetTip(_composeReplyAll!, source ? "Sichtbare An- und CC-Empfänger übernehmen. Eigene Adressen werden ausgelassen." : missingSource);
        ToolTip.SetTip(_composeForward!, source ? "Den sicheren Nurtext weiterleiten. Originalanhänge werden separat ausgewählt." :
            missingSource);
    }

    private Task OpenComposerAsync(CompositionKind kind, bool all = false)
    {
        if (!_profileLoaded || _hasProfileFailure || _closing) return Task.CompletedTask;
        var account = AccountManagement.DefaultSender(_liveAccounts) ?? _liveAccounts.FirstOrDefault(entry => entry.Id == _selectedAccountId && !entry.Paused)
            ?? _liveAccounts.FirstOrDefault(entry => !entry.Paused);
        var draft = new OutgoingDraft { AccountId = account?.Id ?? "", ExpectedAccountId = account?.Id ?? "" };
        if (kind == CompositionKind.New) return ShowComposerAsync(draft);
        if (_archive is not null || _composeSource is not { } source || _displayedLiveIdentity != source.Header.Identity) return Task.CompletedTask;
        return ShowComposerAsync(ComposeResponse(draft, kind, all, source.Header, source.Content, source.Evidence, _liveAccounts));
    }

    internal static OutgoingDraft ComposeResponse(OutgoingDraft draft, CompositionKind kind, bool all, MailSummary source,
        SafeMessageContent content, MessageSafetyReport? evidence, IReadOnlyList<AccountConfig> accounts)
    {
        var forward = kind == CompositionKind.Forward;
        var (reply, notice) = forward ? ("", "") : ReplyAddress(source.SenderAddress, evidence);
        var to = new List<string>();
        var cc = new List<string>();
        if (reply.Length != 0)
        {
            to.Add(reply);
            if (all)
            {
                var seen = accounts.Select(account => AddressBookRules.CanonicalEmail(account.Email)).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                seen.Add(AddressBookRules.CanonicalEmail(reply) ?? reply);
                var incomplete = false;
                AddVisible(source.LiveTo ?? source.Recipients.Split(';', StringSplitOptions.TrimEntries), to);
                AddVisible(source.LiveCc ?? [], cc);
                if (incomplete || string.Join("; ", to).Length > 8192 || string.Join("; ", cc).Length > 8192)
                {
                    notice = (notice.Length == 0 ? "" : notice + " ") +
                        "Die sichtbare Empfängerliste konnte nicht vollständig übernommen werden. Prüfe An und CC anhand der Originalnachricht.";
                    if (string.Join("; ", to).Length > 8192 || string.Join("; ", cc).Length > 8192)
                    {
                        to.Clear();
                        to.Add(reply);
                        cc.Clear();
                    }
                }
                void AddVisible(IEnumerable<string> addresses, List<string> field)
                {
                    foreach (var address in addresses)
                    {
                        if (!OutgoingReviewer.TryMailbox(address, out _) || AddressBookRules.CanonicalEmail(address) is not { } key)
                        { incomplete = true; continue; }
                        if (seen.Add(key)) field.Add(address);
                    }
                }
            }
        }
        var prefix = forward ? "Fwd:" : "Re:";
        var subject = source.Subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? source.Subject : prefix + " " + source.Subject;
        var originalSubject = string.Concat(source.Subject.Take(512).Where(character => !char.IsControl(character)));
        var senderLabel = OutgoingReviewer.TryMailbox(source.SenderAddress, out _) ? source.SenderAddress : "Unbekannt";
        var caption = (forward ? "Weitergeleitete Nachricht" : "Ursprüngliche Nachricht") +
            $" · Nurtext\nVon: {senderLabel}\nBetreff: {originalSubject}";
        if (source.Date != DateTimeOffset.MinValue) caption += $"\nDatum: {source.Date.ToLocalTime():dd.MM.yyyy HH:mm}";
        var quote = ComposeQuote.Capture(caption, content, notice, !forward && reply.Length == 0,
            Math.Max(source.Attachments.Length, source.AttachmentNames.Length));
        return draft with
        {
            Kind = kind, AccountId = accounts.Any(account => account.Id == source.AccountId && !account.Paused) ? source.AccountId : draft.AccountId,
            ExpectedAccountId = source.AccountId, To = string.Join("; ", to), Cc = string.Join("; ", cc), Bcc = "",
            Subject = string.Concat(subject.Take(512).Where(character => !char.IsControl(character))), Body = "", Document = null,
            Quote = quote, Attachments = [], AttachmentsToReselect = 0, PrivateContactScopes = null
        };
    }

    private static (string Address, string Notice) ReplyAddress(string sender, MessageSafetyReport? evidence)
    {
        const string manual = "Die Antwortadresse konnte nicht eindeutig geprüft werden. Trage unter „An“ eine unabhängig bestätigte Adresse ein.";
        if (evidence is null || evidence.AmbiguousReplyTo || !ValidAddress(sender))
            return ("", manual);
        var header = evidence.ReplyToHeader;
        if (header.Length == 0)
            return SingleMailbox(evidence.FromHeader) is { } from && StringComparer.OrdinalIgnoreCase.Equals(from, sender)
                ? (sender, "") : ("", manual);
        if (SingleMailbox(header) is not { } target) return ("", manual);
        if (StringComparer.OrdinalIgnoreCase.Equals(target, sender)) return (target, "");
        return (target, $"Abweichende Antwortadresse · Absender {sender} · Antwort an {target}. Prüfe die Zieladresse vor dem Versand.");

        static bool ValidAddress(string address) =>
            !OutgoingReviewer.HasUnusualCharacters(address) && OutgoingReviewer.TryMailbox(address, out _);
        static string? SingleMailbox(string header) =>
            header.Length <= 4096 && InternetAddressList.TryParse(header, out var addresses) &&
            addresses.Count == 1 && addresses[0] is MailboxAddress address && ValidAddress(address.Address) ? address.Address : null;
    }

    private async Task ShowComposerAsync(OutgoingDraft draft)
    {
        try { await new ComposeWindow(this, draft).ShowAsync(); }
        catch (Exception error) when (ComposeProblem(error)) { _activity.Text = "Der geschützte Nachrichteneditor konnte nicht geöffnet werden."; }
    }

    private async Task<OutgoingDraft?> PickDraftAsync(Window owner)
    {
        try
        {
            var items = await Task.Run(_composeStore.List);
            var window = ComposeDialog("SaarOSS Mail · Entwürfe und Versandstatus", 690, 445);
            var entries = new ListBox { ItemsSource = items.Select(item => $"{item.ModifiedAt.ToLocalTime():dd.MM.yyyy HH:mm} · {item.StateLabel} · " +
                (string.IsNullOrWhiteSpace(item.Subject) ? "(Ohne Betreff)" : item.Subject)).ToArray(), SelectedIndex = items.Length == 0 ? -1 : 0 };
            Configure(entries, "Lokale Entwürfe", "Entwurf oder gesicherten Versandzustand auswählen.");
            var open = Button("Auswahl öffnen", "Den gespeicherten Stand im Editor öffnen.", () => Run(() =>
            {
                if (entries.SelectedIndex is var index && index >= 0) window.Close(items[index]);
            }));
            open.IsEnabled = items.Length > 0;
            open.IsDefault = true;
            var note = Text(items.Length == 0 ? "Es sind keine lokalen Entwürfe gespeichert." :
                "Automatisch gesicherte Entwürfe sind hier verfügbar. Ein unklarer Versandstatus bleibt gesperrt.", wrap: true);
            window.Content = StackGrid("Auto,*,Auto", note, entries, Actions(Cancel(window), open));
            ((Control)window.Content).Margin = new Thickness(15);
            return await window.ShowDialog<OutgoingDraft?>(owner);
        }
        catch (Exception error) when (ComposeProblem(error))
        {
            await ComposeMessageAsync(owner, "Geschützte Entwürfe", "Die lokale Entwurfsablage ist nicht verfügbar oder konnte nicht entschlüsselt werden.");
            return null;
        }
    }

    private Window ComposeDialog(string title, double width, double height)
    {
        var dialog = CreateDialog(title, width);
        dialog.CanResize = true;
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = height;
        dialog.MinWidth = Math.Min(width, 420);
        dialog.MinHeight = Math.Min(height, 235);
        return dialog;
    }

    private async Task<bool> ComposeConfirmAsync(Window owner, string title, string explanation, string confirm)
    {
        var dialog = ComposeDialog("SaarOSS Mail · " + title, 540, 255);
        var cancel = Cancel(dialog);
        cancel.IsDefault = true;
        var accept = Button(confirm, "Die beschriebene Änderung ausdrücklich bestätigen.", () => Run(() => dialog.Close(true)));
        dialog.Content = StackGrid("*,Auto", ComposeScroll(Text(explanation, wrap: true)), Actions(cancel, accept));
        ((Control)dialog.Content).Margin = new Thickness(15);
        return await dialog.ShowDialog<bool>(owner);
    }

    private async Task ComposeMessageAsync(Window owner, string title, string text)
    {
        var dialog = ComposeDialog("SaarOSS Mail · " + title, 535, 260);
        var close = Button("Schließen", "Diese Meldung schließen.", () => Run(dialog.Close));
        close.IsCancel = close.IsDefault = true;
        dialog.Content = StackGrid("*,Auto", ComposeScroll(Text(text, wrap: true)), Actions(close));
        ((Control)dialog.Content).Margin = new Thickness(15);
        await dialog.ShowDialog(owner);
    }

    private static ScrollViewer ComposeScroll(Control content) =>
        new() { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private static bool ComposeProblem(Exception error) => error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or
        ArgumentException or FormatException or CryptographicException or JsonException or NotSupportedException or
        System.ComponentModel.Win32Exception or System.Xml.XmlException or EntryPointNotFoundException or DllNotFoundException;

    private sealed record ComposeAccount(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed partial class ComposeWindow
    {
        private readonly ArchiveWindow _host;
        private readonly Window _window;
        private readonly ComboBox _from;
        private readonly TextBox _to = ComposeInput("Empfänger", 8192, "Mehrere Adressen mit Semikolon trennen.");
        private readonly TextBox _cc = ComposeInput("CC", 8192, "Adressen für sichtbare Kopien eingeben.");
        private readonly TextBox _bcc = ComposeInput("BCC", 8192, "Adressen für verdeckte Kopien eingeben.");
        private readonly TextBox _subject = ComposeInput("Betreff", 512, "Betreff der Nachricht eingeben.");
        private readonly TextBlock _notice = Text("", 12, "Info", wrap: true);
        private readonly TextBlock _watch = Text("Versand-Wächter · Wartet auf lokale Prüfung", 12, "Info", wrap: true);
        private readonly ListBox _fileList = new() { MaxHeight = 84, MinHeight = 31 };
        private readonly CheckBox _auto = new() { Content = "Automatisch verschlüsselt sichern", IsChecked = true };
        private readonly CheckBox _include = new() { Content = "Signatur anhängen", IsChecked = true };
        private readonly ComboBox _signature = new() { MinWidth = 155, MaxWidth = 260 };
        private readonly ComboBox _pgp = new() { ItemsSource = new[] { "Ohne OpenPGP", "Signieren", "Verschlüsseln", "Verschlüsseln und signieren" } };
        private static readonly OpenPgpMode[] PgpModes = [OpenPgpMode.None, OpenPgpMode.Sign, OpenPgpMode.Encrypt, OpenPgpMode.EncryptAndSign];
        private readonly List<OutgoingAttachment> _files = [];
        private readonly Button _review, _save, _add, _remove, _openDraft, _verifyAttachment;
        private readonly ComposeRecipients _recipients;
        private readonly Expander _attachments;
        private readonly TextBlock _replyNotice = Text("", 12, "Attention", wrap: true);
        private readonly TextBlock _signatureHint = Text("", 12, "Muted");
        private readonly TextBlock _originalFiles = Text("", 12, "Muted", wrap: true);
        private readonly TextBox _quoteText = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        private readonly Expander _quote;
        private readonly Button _quoteLinks;
        private readonly ComposeDocument _document;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };
        private OutgoingDraft _draft;
        private bool _busy, _changed, _loading, _allowClose, _resolvingClose;
        private int _signatureRevision;
        private DateTimeOffset _changedAt;

        private sealed record SignatureOption(string Label, SignatureSelection? Selection, bool Include)
        {
            public override string ToString() => Label;
        }

        internal ComposeWindow(ArchiveWindow host, OutgoingDraft draft)
        {
            _host = host;
            _draft = draft;
            _window = host.ComposeDialog("SaarOSS Mail · Nachricht verfassen", 920, 790);
            _window.MinWidth = 490;
            _window.MinHeight = 590;
            _from = new ComboBox
            {
                ItemsSource = host._liveAccounts.Where(account => !account.Paused).Select(account =>
                    new ComposeAccount(account.Id, account.DisplayName + " · " + account.Email)).ToArray()
            };
            Configure(_from, "Absenderkonto", "Absenderkonto mit Name und vollständiger E-Mail-Adresse auswählen.");
            Configure(_auto, "Automatische Entwurfssicherung", "Geänderte Entwürfe nach kurzer Pause verschlüsselt in diesem Profil speichern.");
            Configure(_include, "Signatur anhängen", "Signatur aus der aktuellen Auswahl oder der Standardzuordnung einmalig anhängen.");
            Configure(_pgp, "OpenPGP-Schutz", "Signieren oder Ende-zu-Ende-Verschlüsselung für diesen Entwurf wählen.");
            Configure(_fileList, "Dateianhänge", "Lokale Dateinamen und Größen prüfen. Eine Datei zum Entfernen auswählen.");
            _document = new(host, _window, _notice);
            _document.Changed += Changed;
            _contactsButton = Button("Adressbuch …", "Lokale Kontakte und Verteiler für An, CC oder BCC auswählen.", PickRecipientsAsync);
            _recipients = new(_from, _to, _cc, _bcc, _subject, _contactsButton);
            foreach (var input in new[] { _to, _cc, _bcc }) AttachContactCompletion(input);
            _review = Button("Prüfen & senden", "Versand-Wächter und ausdrückliche Versandbestätigung öffnen.", ReviewAsync);
            _review.Classes.Add("primary");
            _save = Button("Entwurf speichern", "Den aktuellen Entwurf verschlüsselt im Avalonia-Profil sichern.", async () => { await SaveAsync(false); });
            _openDraft = Button("Entwürfe …", "Einen gespeicherten Entwurf oder Versandzustand öffnen.", OpenDraftAsync);
            Configure(_signature, "Signaturauswahl", "Standardsignatur, gemeinsame Signatur oder Signatur des ausgewählten Kontos wählen.");
            _add = Button("Dateien anhängen …", "Lokale Dateien nach Prüfung einzeln zur Anhangsliste hinzufügen.", PickFilesAsync);
            _remove = Button("Anhang entfernen", "Den markierten Anhang aus der Nachricht entfernen.", () => Run(() =>
            {
                if (_fileList.SelectedIndex is var index && index >= 0 && index < _files.Count)
                { _files.RemoveAt(index); UpdateFiles(); Changed(); }
            }));
            _verifyAttachment = Button("Wiederhergestellte Anhänge bestätigen", "Nach Wiederherstellung nur die ausdrücklich ausgewählte Anhangsliste verwenden.", async () =>
            {
                if (!await host.ComposeConfirmAsync(_window, "Anhänge bestätigen",
                    "Prüfe, ob die angezeigte Liste die gewünschten Dateien vollständig enthält.", "Anhangsliste übernehmen")) return;
                _draft = _draft with { AttachmentsToReselect = 0 };
                Changed();
                Refresh();
            });
            var close = Button("Schließen", "Den Editor schließen und bei Änderungen eine sichere Auswahl anbieten.", () => Run(_window.Close));
            var toolbar = ComposeBar(_review, _add, _save, _openDraft,
                Button("Kontakt-Wächter …", "Die eingegebenen Empfänger mit dem lokalen Adressbuch vergleichen.", ShowRecipientFindingsAsync), close);
            var signatureBar = ComposeBar(_signature, _include, _pgp, Button("Signaturvorschau …", "Die wirksame Signatur lokal anzeigen.", PreviewSignatureAsync),
                Button("Signaturen verwalten …", "Gemeinsame und kontobezogene Signaturen bearbeiten.", async () =>
                {
                    await host.ManageSignaturesAsync(_window);
                    await LoadSignaturesAsync();
                }));
            var attachmentPanel = new StackPanel { Spacing = 5, Children = {
                _originalFiles, _fileList, ComposeBar(_remove, _verifyAttachment)
            } };
            _attachments = Section("Anhänge", attachmentPanel);
            Configure(_quoteText, "Ursprünglicher Nachrichteninhalt",
                "Geschütztes Zitat in Nurtext. Du kannst Text markieren und kopieren.");
            AddComposeTextMenu(_quoteText);
            ScrollViewer.SetHorizontalScrollBarVisibility(_quoteText, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(_quoteText, ScrollBarVisibility.Auto);
            _quoteLinks = Button("Linkziele prüfen …", "Vollständige Adressen lokal anzeigen. Es werden keine Internetseiten aufgerufen.", ShowQuoteLinksAsync);
            _quote = Section("Ursprüngliche Nachricht", StackGrid("Auto,*", _quoteLinks, _quoteText));
            _quote.IsExpanded = false;
            DragDrop.SetAllowDrop(_window, true);
            DragDrop.AddDragOverHandler(_window, (_, e) =>
            {
                if (!e.DataTransfer.Formats.Contains(DataFormat.File)) return;
                e.DragEffects = Editable && !_busy ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            });
            DragDrop.AddDropHandler(_window, async (_, e) =>
            {
                if (!e.DataTransfer.Formats.Contains(DataFormat.File)) return;
                var files = e.DataTransfer.Items.Select(item => item.TryGetValue(DataFormat.File)?.TryGetLocalPath()).OfType<string>().ToArray();
                e.Handled = true;
                if (Editable && !_busy) await AddFilesAsync(files);
            });
            var fields = new StackPanel { Spacing = 3, Children = { _recipients.View, _replyNotice, signatureBar, _signatureHint } };
            var editor = StackGrid("*,Auto", _document.View, _quote);
            editor.SizeChanged += (_, e) => _quoteText.MaxHeight = Math.Clamp(e.NewSize.Height * 0.28, 38, 190);
            _window.Content = StackGrid("Auto,Auto,*,Auto,Auto", toolbar, fields, editor, _attachments,
                new StackPanel { Spacing = 4, Children = { ComposeBar(_auto, _watch), _notice } });
            ((Control)_window.Content).Margin = new Thickness(14);

            // TextChanged kann erst nach dem Laden zugestellt werden. Die Eigenschaft
            // ändert sich synchron, solange die Initialisierung noch erkennbar ist.
            foreach (var input in new[] { _to, _cc, _bcc, _subject })
                input.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Changed(); };
            _from.SelectionChanged += async (_, _) =>
            {
                if (_loading) return;
                Changed();
                await LoadSignaturesAsync();
            };
            _signature.SelectionChanged += (_, _) =>
            {
                if (_loading || !Editable || _signature.SelectedItem is not SignatureOption option) return;
                _draft = _draft with { Signature = option.Selection };
                _include.IsChecked = option.Include;
                Changed();
                _ = UpdateSignatureHintAsync();
            };
            _include.IsCheckedChanged += (_, _) =>
            {
                Changed();
                if (!_loading) _ = UpdateSignatureHintAsync();
            };
            _pgp.SelectionChanged += (_, _) => Changed();
            _fileList.SelectionChanged += (_, _) => Refresh();
            _timer.Tick += async (_, _) =>
            {
                if (_auto.IsChecked == true && _changed && !_busy && DateTimeOffset.UtcNow - _changedAt >= TimeSpan.FromSeconds(10))
                    await SaveAsync(true);
            };
            _window.Opened += async (_, _) =>
            {
                _timer.Start();
                if (_draft.Kind == CompositionKind.New) _to.Focus();
                else if (Editable) _document.FocusStart();
                await LoadSignaturesAsync();
                await _host.LoadContactIndexAsync();
            };
            _window.Closed += (_, _) => _timer.Stop();
            _window.Closing += async (_, e) =>
            {
                if (_allowClose) return;
                if (_busy || _changed) e.Cancel = true;
                if (_busy || !_changed || _resolvingClose) return;
                _resolvingClose = true;
                try
                {
                    if (await ResolveUnsavedAsync()) { _allowClose = true; _window.Close(); }
                }
                finally { _resolvingClose = false; }
            };
            _window.KeyDown += async (_, e) =>
            {
                if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.S)
                { e.Handled = true; await SaveAsync(false); }
                else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Enter && _review.IsEnabled)
                { e.Handled = true; await ReviewAsync(); }
            };
            Load(draft);
        }

        internal Task ShowAsync() => _window.ShowDialog(_host);
        private bool Editable => _draft.State == OutgoingState.Editable;
        private string AccountId => (_from.SelectedItem as ComposeAccount)?.Id ?? "";
        private AccountConfig? Account => _host._liveAccounts.FirstOrDefault(account => account.Id == AccountId && !account.Paused);

        private static TextBox ComposeInput(string label, int limit, string help)
        {
            var input = new TextBox { MaxLength = limit };
            Configure(input, label, help);
            AddComposeTextMenu(input);
            return input;
        }

        private void Load(OutgoingDraft draft)
        {
            _loading = true;
            try
            {
                _document.Load(draft.Body, draft.Document, visualForNew: draft.Revision == Guid.Empty);
                _draft = draft;
                _window.Title = draft.Kind switch
                {
                    CompositionKind.Reply => "SaarOSS Mail · Antwort verfassen",
                    CompositionKind.Forward => "SaarOSS Mail · Nachricht weiterleiten",
                    _ => "SaarOSS Mail · Nachricht verfassen"
                };
                DisplayQuote(draft.Quote);
                _privateContacts.Clear();
                foreach (var binding in draft.PrivateContactScopes ?? []) _privateContacts[binding.Key] = binding.Value;
                _from.SelectedItem = (_from.ItemsSource as ComposeAccount[])?.FirstOrDefault(item => item.Id == draft.AccountId);
                _to.Text = draft.To; _cc.Text = draft.Cc; _bcc.Text = draft.Bcc; _subject.Text = draft.Subject;
                _include.IsChecked = draft.IncludeSignature;
                _pgp.SelectedIndex = Array.IndexOf(PgpModes, draft.OpenPgp);
                _recipients.ResetVisibility();
                _files.Clear();
                _files.AddRange(draft.Attachments);
                _attachments.IsExpanded = _files.Count > 0;
                UpdateFiles();
                _changed = false;
                _watch.Text = Editable ? "Versand-Wächter · Wartet auf lokale Prüfung" : draft.StateLabel;
                _notice.Text = draft.MessageId.Length > 0 ? "Nachrichtenkennung · " + draft.MessageId : draft.Revision == Guid.Empty ? "" :
                    draft.AutomaticallySaved ? "Automatisch gesicherter Entwurf geöffnet." : "Lokal gespeicherter Stand geöffnet.";
            }
            finally { _loading = false; Refresh(); }
            if (_window.IsVisible) _ = LoadSignaturesAsync();
        }

        private void DisplayQuote(OutgoingQuote? quote)
        {
            _quote.IsVisible = quote is not null;
            _quote.IsExpanded = false;
            _replyNotice.Text = quote?.ReplyAddressNotice ?? "";
            _replyNotice.IsVisible = _replyNotice.Text.Length > 0;
            _quoteText.Text = quote is null ? "" : ComposeQuote.PlainText(quote);
            _quoteLinks.IsEnabled = quote is not null && (quote.Links.Length > 0 ||
                LocalMessageSecurityAnalyzer.VisibleAddresses(quote.OriginalText).Length > 0);
            _quote.Header = (_draft.Kind == CompositionKind.Forward ? "Weitergeleitete Nachricht" : "Ursprüngliche Nachricht") +
                (quote?.Limited == true ? " · möglicherweise unvollständig" : " · Nurtextzitat");
            _originalFiles.IsVisible = quote is { OriginalAttachmentCount: > 0 };
            _originalFiles.Text = quote is null ? "" : _draft.Kind == CompositionKind.Forward
                ? $"Anhänge im Original: {quote.OriginalAttachmentCount}. Wähle die Dateien, die du weiterleiten möchtest, ausdrücklich aus."
                : $"Anhänge im Original: {quote.OriginalAttachmentCount}. Sie werden der Antwort nicht automatisch beigefügt.";
        }

        private async Task ShowQuoteLinksAsync()
        {
            if (_draft.Quote is not { } quote) return;
            var entries = ComposeQuote.Inspect(quote);
            var dialog = _host.ComposeDialog("SaarOSS Mail · Linkziele im Zitat", 720, 470);
            var options = new ListBox { ItemsSource = entries.Select(check => Text(
                (check.Domain.Length == 0 ? "Internetadresse" : check.Domain) + " · " + VisibleLinkText(check.VisibleText),
                tone: check.Risk == LinkRisk.None ? "Ink" : "Attention")).ToArray() };
            Configure(options, "Erkannte Linkziele", "Eine Adresse auswählen, um das vollständige Ziel zu prüfen.");
            ScrollViewer.SetHorizontalScrollBarVisibility(options, ScrollBarVisibility.Disabled);
            var address = new TextBox { IsReadOnly = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxHeight = 145 };
            ScrollViewer.SetHorizontalScrollBarVisibility(address, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(address, ScrollBarVisibility.Auto);
            Configure(address, "Vollständige Zieladresse", "Vollständige Adresse markieren und kopieren. Unsichtbare Zeichen erscheinen als Unicode-Code.");
            AddComposeTextMenu(address);
            var findings = Text("", 12, "Info", wrap: true);
            options.SelectionChanged += (_, _) =>
            {
                if (options.SelectedIndex < 0) return;
                var check = entries[options.SelectedIndex];
                address.Text = VisibleLinkText(check.OriginalAddress);
                findings.Text = check.Findings.Length == 0 ? "Die lokale Prüfung hat keine Auffälligkeit gemeldet." : string.Join(" · ", check.Findings);
            };
            options.SelectedIndex = entries.Count == 0 ? -1 : 0;
            var close = Button("Schließen", "Zur Nachricht zurückkehren.", () => Run(dialog.Close));
            close.IsCancel = true;
            dialog.Content = StackGrid("Auto,*,Auto,Auto,Auto",
                Text("Die Prüfung erfolgt lokal. Enthaltene Ziele und Weiterleitungen werden nicht aufgerufen.", wrap: true),
                options, address, findings, ComposeBar(close));
            ((Control)dialog.Content).Margin = new Thickness(14);
            await dialog.ShowDialog(_window);
        }

        private static string VisibleLinkText(string value) => string.Concat(value.EnumerateRunes().Select(rune =>
            System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                ? $"[U+{rune.Value:X4}]" : rune.ToString()));

        private void Changed()
        {
            if (_loading || !Editable) return;
            _changed = true;
            _changedAt = DateTimeOffset.UtcNow;
            _watch.Text = "Versand-Wächter · Wartet auf Prüfung";
            Refresh();
        }

        private void Refresh()
        {
            var canEdit = Editable && !_busy;
            _document.ReadOnly(!canEdit);
            _from.IsEnabled = _include.IsEnabled = _save.IsEnabled = _add.IsEnabled = _signature.IsEnabled = _pgp.IsEnabled = canEdit;
            _contactsButton.IsEnabled = canEdit;
            _openDraft.IsEnabled = !_busy;
            _to.IsReadOnly = _cc.IsReadOnly = _bcc.IsReadOnly = _subject.IsReadOnly = !canEdit;
            _remove.IsEnabled = canEdit && _fileList.SelectedIndex >= 0;
            _verifyAttachment.IsVisible = _draft.AttachmentsToReselect > 0;
            _verifyAttachment.IsEnabled = canEdit;
            _review.IsEnabled = canEdit && _host.CanConnect && Account is { Authentication: not AccountAuthentication.OAuth } &&
                _host._transport is ReadOnlyMailTransport && _pgp.SelectedIndex >= 0;
            ToolTip.SetTip(_review, _review.IsEnabled ? "Lokale Prüfung öffnen und den Versand danach ausdrücklich bestätigen." :
                !Editable ? "Dieser Versandzustand sperrt eine erneute Übergabe." : _busy ? "Warte, bis der laufende Vorgang abgeschlossen ist." :
                _pgp.SelectedIndex < 0 ? "Wähle einen gültigen OpenPGP-Modus." :
                !_host.CanConnect ? "Wechsle im Hauptfenster ausdrücklich in den Online-Modus. Dein Entwurf kann offline gespeichert werden." :
                "Wähle ein verfügbares Absenderkonto mit unterstützter SMTP-Anmeldung.");
        }

        private OutgoingDraft Snapshot()
        {
            var (body, rich) = _document.Snapshot();
            return _draft with { AccountId = AccountId.Length == 0 ? _draft.AccountId : AccountId, To = _to.Text ?? "", Cc = _cc.Text ?? "", Bcc = _bcc.Text ?? "",
                Subject = _subject.Text ?? "", Body = body, Document = rich, IncludeSignature = _include.IsChecked == true, Attachments = [.. _files],
                PrivateContactScopes = SelectedContactScopes(),
                OpenPgp = _pgp.SelectedIndex >= 0 ? PgpModes[_pgp.SelectedIndex] : _draft.OpenPgp };
        }

        private async Task<bool> SaveAsync(bool automatically)
        {
            if (_busy || !Editable) return false;
            _busy = true;
            Refresh();
            try
            {
                var copy = Snapshot() with { AutomaticallySaved = automatically };
                _draft = await Task.Run(() => _host._composeStore.Save(copy));
                _changed = false;
                _notice.Text = automatically ? "Entwurf automatisch verschlüsselt gesichert." : "Entwurf verschlüsselt gespeichert.";
                return true;
            }
            catch (Exception error) when (ComposeProblem(error))
            {
                _notice.Text = "Der Entwurf konnte nicht sicher gespeichert werden. Prüfe den lokalen Schlüsselspeicher und die Größenlimits.";
                _changedAt = DateTimeOffset.UtcNow;
                return false;
            }
            finally { _busy = false; Refresh(); }
        }

        private async Task OpenDraftAsync()
        {
            if (_busy || _changed && !await ResolveUnsavedAsync()) return;
            if (await _host.PickDraftAsync(_window) is { } draft)
            {
                try { Load(draft); }
                catch (Exception error) when (ComposeProblem(error)) { _notice.Text = "Der gespeicherte Entwurf konnte nicht sicher geladen werden."; }
            }
        }

        private async Task<bool> ResolveUnsavedAsync()
        {
            var prompt = _host.ComposeDialog("SaarOSS Mail · Geänderter Entwurf", 520, 265);
            var save = Button("Verschlüsselt speichern", "Den bearbeiteten Stand verschlüsselt im lokalen Profil speichern.", () => Run(() => prompt.Close(1)));
            var discard = Button("Änderungen verwerfen", "Nur die seit der letzten Sicherung ungespeicherten Änderungen verwerfen.", () => Run(() => prompt.Close(2)));
            var cancel = Cancel(prompt);
            cancel.IsDefault = true;
            prompt.Content = StackGrid("*,Auto", Text("Der Entwurf enthält ungespeicherte Änderungen.", wrap: true), ComposeBar(cancel, save, discard));
            ((Control)prompt.Content).Margin = new Thickness(15);
            return (await prompt.ShowDialog<int>(_window)) switch { 1 => await SaveAsync(false), 2 => true, _ => false };
        }

        private async Task PickFilesAsync()
        {
            if (!Editable || _busy) return;
            try
            {
                var files = await _window.StorageProvider.OpenFilePickerAsync(new() { Title = "Lokale Anhänge auswählen", AllowMultiple = true });
                if (files.Count > 0) await AddFilesAsync(files.Select(item => item.TryGetLocalPath()).OfType<string>());
            }
            catch (Exception error) when (ComposeProblem(error)) { _notice.Text = "Die lokale Dateiauswahl konnte nicht geöffnet werden."; }
        }

        private async Task AddFilesAsync(IEnumerable<string> paths)
        {
            _busy = true;
            Refresh();
            var skipped = 0;
            try
            {
                foreach (var path in paths.Take(OutgoingReviewer.MaxFiles + 1))
                {
                    if (_files.Count >= OutgoingReviewer.MaxFiles) { skipped++; continue; }
                    try
                    {
                        var selected = await Task.Run(() => OutgoingReviewer.SelectFile(path));
                        if (_files.Any(file => file.Path == selected.Path) ||
                            _files.Sum(file => file.Size) + selected.Size > OutgoingReviewer.MaxTotalBytes) { skipped++; continue; }
                        _files.Add(selected);
                        _attachments.IsExpanded = true;
                        Changed();
                    }
                    catch (Exception error) when (ComposeProblem(error)) { skipped++; }
                }
                UpdateFiles();
                _notice.Text = skipped > 0 ? $"Anhänge geprüft. {skipped} Eintrag/Einträge wurden wegen Pfad, Größe oder Wiederholung ausgelassen." : "Anhangsliste aktualisiert.";
            }
            finally { _busy = false; Refresh(); }
        }

        private void UpdateFiles()
        {
            var label = _draft.Kind == CompositionKind.Forward ? "Anhänge zur Weiterleitung" : "Anhänge";
            _attachments.Header = $"{label} ({_files.Count})";
            _fileList.ItemsSource = _files.Select(file => $"{Path.GetFileName(file.Path)} · {FormatFileSize(file.Size)}").ToArray();
        }

        private static string FormatFileSize(long bytes) =>
            bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024d):N1} MiB" : bytes >= 1024 ? $"{bytes / 1024d:N1} KiB" : $"{bytes:N0} Byte";

        private async Task LoadSignaturesAsync()
        {
            var revision = ++_signatureRevision;
            var account = AccountId;
            try
            {
                var catalog = await Task.Run(_host._composeStore.SignatureCatalog);
                if (revision != _signatureRevision || !_window.IsVisible) return;
                var options = new List<SignatureOption>
                {
                    new("Standard für diese Nachrichtenart", null, true),
                    new("Ohne Signatur", new(Manual: true), false)
                };
                options.AddRange(catalog.Entries.Where(item => item.AccountId is null || item.AccountId == account)
                    .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(item => new SignatureOption(item.Name, new(item.Id, Manual: true), true)));
                var selected = _draft.Signature;
                var index = options.FindIndex(option => option.Selection == selected);
                if (index < 0)
                {
                    options.Add(new("Gespeicherte Signatur dieses Entwurfs", selected, true));
                    index = options.Count - 1;
                }
                _loading = true;
                try
                {
                    _signature.ItemsSource = options;
                    _signature.SelectedIndex = index;
                }
                finally { _loading = false; }
                await UpdateSignatureHintAsync();
            }
            catch (Exception error) when (ComposeProblem(error))
            {
                if (revision == _signatureRevision) _notice.Text = "Die geschützte Signaturauswahl konnte nicht geladen werden.";
            }
        }

        private int _signatureHintRevision;
        private async Task UpdateSignatureHintAsync()
        {
            var revision = ++_signatureHintRevision;
            if (_include.IsChecked != true)
            {
                _signatureHint.Text = "Diese Nachricht wird ohne Signatur vorbereitet.";
                return;
            }
            try
            {
                var draft = _draft;
                var account = AccountId;
                var (signature, legacy) = await Task.Run(() => ResolveSignature(draft, account));
                if (revision != _signatureHintRevision || !_window.IsVisible) return;
                _signatureHint.Text = signature is not null ? "Signatur unter dem neuen Text · " + signature.Name :
                    legacy.Length > 0 ? "Kontosignatur unter dem neuen Text" : "Für diese Nachrichtenart ist keine Signatur ausgewählt.";
                ToolTip.SetTip(_signatureHint, _signatureHint.Text);
            }
            catch (Exception error) when (ComposeProblem(error))
            {
                if (revision == _signatureHintRevision) _signatureHint.Text = "Die geschützte Signatur konnte nicht gelesen werden.";
            }
        }

        private async Task PreviewSignatureAsync()
        {
            try
            {
                var draft = _draft;
                var account = AccountId;
                var (signature, legacy) = await Task.Run(() => ResolveSignature(draft, account));
                await _host.ShowSignaturePreviewAsync(_window, signature, legacy);
            }
            catch (Exception error) when (ComposeProblem(error)) { _notice.Text = "Die ausgewählte Signatur konnte nicht sicher angezeigt werden."; }
        }

        private (MailSignature?, string) ResolveSignature(OutgoingDraft draft, string accountId)
        {
            var catalog = _host._composeStore.SignatureCatalog();
            var managed = catalog.Resolve(accountId, draft.Kind, draft.Signature);
            return (managed, managed is null && catalog.UseLegacy(accountId, draft.Signature) ? _host._composeStore.Signature(accountId) : "");
        }

        private async Task ReviewAsync()
        {
            if (!_review.IsEnabled || Account is not { } account || _host._transport is not ReadOnlyMailTransport transport) return;
            _busy = true;
            Refresh();
            try
            {
                var draft = Snapshot();
                var contacts = await _host.LoadContactIndexAsync();
                var review = await Task.Run(() =>
                {
                    var (managed, legacy) = ResolveSignature(draft, account.Id);
                    var review = OutgoingReviewer.Review(draft, account.Copy(), _host._composeStore.KnownRecipients(account.Id), legacy, managed);
                    var warnings = ReviewRecipients(contacts, account.Id, review.Recipients).Where(finding => finding.AttentionRequired || finding.Status == ContactStatus.Incomplete)
                        .Select(finding => new OutgoingFinding("Kontakt-Wächter · " + finding.Label, finding.Detail + " " + finding.Advice)
                            { Level = finding.AttentionRequired ? SecurityFindingLevel.Suspicion : SecurityFindingLevel.Information });
                    review = review with { Findings = [.. review.Findings, .. warnings], OpenPgp = draft.OpenPgp };
                    if (draft.OpenPgp == OpenPgpMode.None || !review.CanSend) return review;
                    try
                    {
                        return review with { KeyPlan = _host.OpenPgpStore.Plan(draft.OpenPgp, account.Email,
                            review.Recipients.Select(mailbox => mailbox.Address), review.Bcc.Length > 0) };
                    }
                    catch (InvalidDataException error)
                    {
                        return review with { Findings = [.. review.Findings, new("OpenPGP-Schlüsselauswahl blockiert", error.Message, true)] };
                    }
                    catch (Exception error) when (ComposeProblem(error))
                    {
                        return review with { Findings = [.. review.Findings, new("Geschützte Schlüsselablage nicht verfügbar",
                            "Prüfe den lokalen Schlüsselspeicher. Es ist kein ungeschützter Ersatzversand möglich.", true)] };
                    }
                });
                try
                {
                    _watch.Text = review.CanSend ? $"Versand-Wächter · {review.Findings.Length} Hinweise prüfen" : "Versand-Wächter · Versand blockiert";
                    if (!await ConfirmSendAsync(review)) return;
                    if (!_host.CanConnect) { _notice.Text = "Der Offline-Modus sperrt die Übergabe. Der Entwurf bleibt lokal."; return; }
                    char[]? secret = null;
                    ApprovedMail approved;
                    try
                    {
                        if (review.KeyPlan?.Signer is not null)
                        {
                            secret = await _host.PgpSecretAsync(_window, "Schlüssel zum Signieren entsperren", false);
                            if (secret is null) return;
                        }
                        approved = await Task.Run(() => OutgoingDelivery.Prepare(review, secret));
                    }
                    finally
                    {
                        if (secret is not null) Array.Clear(secret);
                    }
                    using var prepared = approved;
                    var result = await Task.Run(() => ComposeDelivery.SubmitAsync(draft, review with { Approved = approved },
                        _host._composeStore, transport, _host._network.Token, _host.CertificatePromptFor(_window, account.Email),
                        review.KeyPlan is null ? null : () => _host.OpenPgpStore.Revision));
                    _draft = result.Draft;
                    _watch.Text = result.State switch
                    {
                        OutgoingState.Accepted when result.CopySaved == true => "SMTP angenommen · Gesendet-Kopie gespeichert",
                        OutgoingState.Accepted => "SMTP angenommen · Gesendet-Kopie nicht bestätigt",
                        OutgoingState.Uncertain => "SMTP-Übergabe unklar · Entwurf gesperrt",
                        _ => "Keine SMTP-Übergabe"
                    };
                    _notice.Text = result.Detail + (_draft.MessageId.Length == 0 ? "" : "\nNachrichtenkennung · " + _draft.MessageId);
                    if (_draft.State != OutgoingState.Editable) _changed = false;
                    await _host.ComposeMessageAsync(_window, "Versandergebnis", result.Detail);
                }
                finally
                {
                    foreach (var file in review.Files) CryptographicOperations.ZeroMemory(file.Bytes);
                    if (review.KeyPlan?.Signer?.Private is { } signerData) CryptographicOperations.ZeroMemory(signerData);
                }
            }
            catch (Exception error) when (ComposeProblem(error)) { _notice.Text = "Der Versand konnte nicht abgeschlossen werden. Prüfe den lokalen Versandstatus im Entwurf."; }
            finally { _busy = false; Refresh(); }
        }

        private async Task<bool> ConfirmSendAsync(OutgoingReview review)
        {
            var dialog = _host.ComposeDialog("SaarOSS Mail · Versand verbindlich bestätigen", 700, 530);
            var cancel = Button("Versand abbrechen", "Ohne SMTP-Übergabe zum Editor zurückkehren.", () => Run(() => dialog.Close(false)));
            cancel.IsCancel = cancel.IsDefault = true;
            var edit = Button("Nachricht bearbeiten", "Empfänger, Text oder Anhänge im Editor korrigieren.", () => Run(() => dialog.Close(false)));
            var send = Button("Nachricht verbindlich senden", "Die angezeigte Nachricht an die aufgeführten Empfänger übergeben.", () => Run(() => dialog.Close(true)));
            send.IsEnabled = review.CanSend;
            send.Classes.Add("primary");
            var details = new StackPanel { Spacing = 7 };
            static string Addresses(IEnumerable<MimeKit.MailboxAddress> items) => string.Join("; ", items.Select(item => item.Address));
            details.Children.Add(Text($"Von {review.Account?.DisplayName} · {review.Account?.Email}\nAn: {Addresses(review.To)}\nCC: {Addresses(review.Cc)}\n" +
                $"BCC: {Addresses(review.Bcc)}\nBetreff: {review.Subject}\nAnhänge: {review.Files.Length} · {review.AttachmentBytes:N0} Byte", wrap: true));
            details.Children.Add(Text("OpenPGP · " + (review.OpenPgp switch
            {
                OpenPgpMode.Sign => "Signieren", OpenPgpMode.Encrypt => "Verschlüsseln",
                OpenPgpMode.EncryptAndSign => "Verschlüsseln und signieren", _ => "Kein Ende-zu-Ende-Schutz"
            }), wrap: true));
            if (review.KeyPlan is { } keys) details.Children.Add(Text("Bestätigte Schlüsselauswahl\n" + string.Join("\n", keys.Fingerprints), wrap: true));
            foreach (var finding in review.Findings)
                details.Children.Add(Text((finding.Blocking ? "Gesperrt · " : "Hinweis · ") + finding.Title + "\n" + finding.Advice,
                    tone: finding.Blocking ? "Attention" : "Ink", wrap: true));
            if (review.Findings.Length == 0) details.Children.Add(Text("Die lokale Prüfung hat keine Auffälligkeiten gemeldet.", wrap: true));
            dialog.Content = StackGrid("*,Auto", ComposeScroll(details), ComposeBar(cancel, edit, send));
            ((Control)dialog.Content).Margin = new Thickness(15);
            return await dialog.ShowDialog<bool>(_window);
        }
    }

    private static Control Field(string title, Control field)
    {
        var label = Text(title, 12, "Muted");
        Grid.SetColumn(field, 1);
        return new Grid { ColumnDefinitions = new("65,*"), Children = { label, field } };
    }

    private static WrapPanel ComposeBar(params Control[] controls)
    {
        var row = new WrapPanel { ItemSpacing = 5, LineSpacing = 4 };
        foreach (var item in controls) row.Children.Add(item);
        return row;
    }

    private static ContextMenu AddComposeTextMenu(TextBox input)
    {
        var cut = Menu("Ausschneiden", "Markierten Text ausschneiden. Tastatur Strg+X.", input.Cut);
        var copy = Menu("Kopieren", "Markierten Text in die Zwischenablage kopieren. Tastatur Strg+C.", input.Copy);
        var paste = Menu("Einfügen", "Text aus der Zwischenablage einfügen. Tastatur Strg+V.", input.Paste);
        var select = Menu("Alles auswählen", "Das gesamte Textfeld markieren. Tastatur Strg+A.", input.SelectAll);
        var menu = new ContextMenu { Items = { cut, copy, paste, new Separator(), select } };
        menu.Opening += (_, _) =>
        {
            copy.IsVisible = copy.IsEnabled = !string.IsNullOrEmpty(input.SelectedText);
            cut.IsVisible = cut.IsEnabled = copy.IsEnabled && !input.IsReadOnly;
            paste.IsVisible = paste.IsEnabled = !input.IsReadOnly;
        };
        SetContext(input, menu);
        return menu;
    }
}
