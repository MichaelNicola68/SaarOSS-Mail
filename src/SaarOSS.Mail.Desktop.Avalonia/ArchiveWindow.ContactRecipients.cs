// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private async Task<ContactIndex?> LoadContactIndexAsync(bool reload = false)
    {
        try
        {
            if (reload || _contacts.Current.Revision == Guid.Empty || _contacts.Unavailable) await _contacts.ReadAsync();
            return _contacts.Index;
        }
        catch (Exception error) when (ComposeProblem(error)) { return null; }
    }

    private static MailboxAddress[] ContactMailboxes(string? value) =>
        InternetAddressList.TryParse(value ?? "", out var parsed) ? parsed.Mailboxes.Take(50).ToArray() : SplitContactValues(value)
            .Select(token => MailboxAddress.TryParse(token, out var mailbox) ? mailbox : null).OfType<MailboxAddress>().Take(50).ToArray();

    private static ContactFinding[] ReviewRecipients(ContactIndex? index, string? scope, IEnumerable<MailboxAddress> recipients) =>
        index is null ? [new(ContactStatus.Incomplete, "Das geschützte Adressbuch war für den Vergleich nicht verfügbar.", "", "Prüfe die vollständigen Adressen einzeln.")]
            : recipients.Take(50).SelectMany(mailbox => ContactWatcher.Check(index, scope, mailbox.Name, mailbox.Address)).Take(100).ToArray();

    private Task ContactFindingDialogAsync(Window owner, ContactFinding[] findings) =>
        ComposeMessageAsync(owner, "Kontakt-Wächter", ContactWatcher.Limits + "\n\n" + (findings.Length == 0 ? "Keine Adresse ausgewählt." :
            string.Join("\n\n", findings.Select(finding => $"{finding.Label}\n{finding.Detail}\n{finding.Compared}\n{finding.Advice}"))));

    private sealed partial class ComposeWindow
    {
        private readonly Button _contactsButton;
        private readonly Dictionary<string, string> _privateContacts = new(StringComparer.OrdinalIgnoreCase);
        private bool _recipientPickerOpen;

        private MailboxAddress[] CurrentMailboxes() => ContactMailboxes(_to.Text).Concat(ContactMailboxes(_cc.Text)).Concat(ContactMailboxes(_bcc.Text)).ToArray();

        private Dictionary<string, string>? SelectedContactScopes()
        {
            var current = CurrentMailboxes().Select(item => AddressBookRules.CanonicalEmail(item.Address)).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var scopes = _privateContacts.Where(item => current.Contains(item.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            return scopes.Count == 0 ? null : scopes;
        }

        private async Task ShowRecipientFindingsAsync()
        {
            var scope = AccountId;
            var recipients = CurrentMailboxes();
            var index = await _host.LoadContactIndexAsync(reload: true);
            var findings = await Task.Run(() => ReviewRecipients(index, scope, recipients));
            await _host.ContactFindingDialogAsync(_window, findings);
        }

        private sealed record RecipientChoice(MailContact Contact, string Address, string Label)
        {
            public override string ToString() => Label;
        }

        private async Task PickRecipientsAsync()
        {
            if (!Editable || _busy || _recipientPickerOpen) return;
            _recipientPickerOpen = true;
            try
            {
                if (await _host.LoadContactIndexAsync(reload: true) is not { } index)
                { _notice.Text = "Das geschützte Adressbuch ist nicht verfügbar."; return; }
                var account = AccountId;
                var dialog = _host.ComposeDialog("SaarOSS Mail · Empfänger wählen", 700, 555);
                var field = new ComboBox { ItemsSource = new[] { "An", "CC", "BCC" }, SelectedIndex = 0 };
                Configure(field, "Empfängerfeld", "Ziel für die ausgewählten Adressen festlegen.");
                var search = new TextBox { PlaceholderText = "Nach Name, Firma oder Adresse suchen", MaxLength = 256 };
                Configure(search, "Kontakte suchen", "Lokal nach Name, Firma oder E-Mail-Adresse filtern.");
                var groups = _host._contacts.Current.Groups.Where(group => AddressBookRules.VisibleInAccount(group.AccountId, account))
                    .Select(group => new ContactFilter<ContactGroup?>(group, group.Name + (group.Distribution ? " · Verteiler" : "") +
                        " · " + _host.ContactScopeName(group.AccountId))).Prepend(new(null, "Alle Gruppen")).ToArray();
                var groupPicker = new ComboBox { ItemsSource = groups, SelectedIndex = 0 };
                Configure(groupPicker, "Kontaktgruppe oder Verteiler", "Mitglieder einer sichtbaren Gruppe anzeigen und vor Übernahme prüfen.");
                var list = new ListBox { SelectionMode = SelectionMode.Multiple };
                Configure(list, "Auswählbare Adressen", "Mehrere Adressen mit Strg-Klick, Umschalt-Klick oder Strg+A auswählen.");
                ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
                var info = Text("", 12, "Info", wrap: true);
                RecipientChoice[] chosen = [];
                var accept = Button("Auswahl übernehmen", "Die markierten Adressen dem gewählten Feld hinzufügen.", () => Run(() =>
                {
                    chosen = list.SelectedItems?.OfType<RecipientChoice>().ToArray() ?? [];
                    if (chosen.Length > 0) dialog.Close(true);
                }));
                accept.Classes.Add("primary");
                var selectGroup = Button("Bevorzugte Adressen markieren", "Pro sichtbarem Kontakt nur die bevorzugte Adresse zur Übernahme markieren.", () => Run(() =>
                {
                    list.SelectedItems?.Clear();
                    foreach (var item in ((IEnumerable<RecipientChoice>?)list.ItemsSource ?? []).Where(item => item.Address == item.Contact.MainEmail))
                        list.SelectedItems?.Add(item);
                }));
                list.SelectionChanged += (_, _) => accept.IsEnabled = list.SelectedItems?.Count > 0;
                list.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control) { list.SelectAll(); e.Handled = true; }
                };
                void Filter()
                {
                    var contacts = index.Search(search.Text ?? "", account, group: (groupPicker.SelectedItem as ContactFilter<ContactGroup?>)?.Value?.Id);
                    list.ItemsSource = contacts.SelectMany(contact => contact.Emails.OrderByDescending(address => address == contact.MainEmail)
                        .Select(address => new RecipientChoice(contact, address, $"{contact.Name} · {address} · {_host.ContactScopeName(contact.AccountId)}"))).ToArray();
                    info.Text = contacts.Length == 0 ? "Keine passenden Kontakte mit Zugang über dieses Absenderkonto." : $"{contacts.Length:N0} passende Kontakte.";
                    accept.IsEnabled = false;
                }
                search.TextChanged += (_, _) => Filter();
                groupPicker.SelectionChanged += (_, _) => Filter();
                Filter();
                dialog.Content = StackGrid("Auto,Auto,*,Auto", ComposeBar(field, groupPicker, selectGroup), search, list,
                    ComposeBar(accept, Cancel(dialog), info));
                ((Control)dialog.Content).Margin = new Thickness(12);
                if (!await dialog.ShowDialog<bool>(_window) || AccountId != account || !Editable) return;
                var (addresses, repeated) = ContactChanges.Recipients(chosen.Select(item => item.Address), account, chosen.Select(item => item.Contact));
                var current = CurrentMailboxes();
                var known = current.Select(item => AddressBookRules.CanonicalEmail(item.Address)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                var fresh = addresses.Where(known.Add).ToArray();
                var target = field.SelectedIndex switch { 1 => _cc, 2 => _bcc, _ => _to };
                var input = string.Join("; ", new[] { target.Text?.Trim() ?? "" }.Where(value => value.Length > 0).Concat(fresh));
                if (current.Length + fresh.Length > 50 || input.Length > target.MaxLength)
                { _notice.Text = "Die Empfängergrenze würde überschritten. Wähle weniger Adressen aus."; return; }
                foreach (var address in fresh) RememberPrivateContact(address, account);
                if (fresh.Length > 0) target.Text = input;
                target.Focus();
                _notice.Text = $"{fresh.Length} Empfänger hinzugefügt. {repeated + addresses.Length - fresh.Length} bereits enthaltene Adressen übersprungen.";
            }
            catch (Exception error) when (ComposeProblem(error)) { _notice.Text = "Kontakte konnten nicht übernommen werden."; }
            finally { _recipientPickerOpen = false; }
        }

        private void RememberPrivateContact(string address, string account)
        {
            var relevant = _host._contacts.Current.Contacts.Where(item => item.Emails.Contains(address, StringComparer.OrdinalIgnoreCase));
            if (!relevant.Any(item => item.AccountId is null) && relevant.Any(item => item.AccountId == account))
                _privateContacts[address] = account;
        }

        private void AttachContactCompletion(TextBox input)
        {
            var items = new StackPanel();
            var popup = new Popup { PlacementTarget = input, Placement = PlacementMode.Bottom, Child = Panel(items, "Raised"), IsHitTestVisible = true };
            ((Panel)_recipients.View).Children.Add(popup);
            var shown = Array.Empty<AddressSuggestion>();
            var highlighted = -1;
            var applying = false;
            void AcceptSuggestion(AddressSuggestion suggestion)
            {
                if (!Editable || _busy || input.IsReadOnly || CurrentMailboxes().Any(item =>
                    string.Equals(AddressBookRules.CanonicalEmail(item.Address), suggestion.Address, StringComparison.OrdinalIgnoreCase))) return;
                var text = input.Text ?? "";
                var caret = Math.Clamp(input.CaretIndex, 0, text.Length);
                if (caret < text.Length && text[caret] is not (';' or ',') || CurrentMailboxes().Length >= 50) return;
                var change = RecipientCompletion.Insert(text, caret, suggestion.Address);
                if (change.Text.Length > input.MaxLength) return;
                RememberPrivateContact(suggestion.Address, AccountId);
                applying = true;
                input.Text = change.Text;
                input.CaretIndex = change.Caret;
                popup.IsOpen = false;
                input.Focus();
                applying = false;
            }
            void RenderChoices()
            {
                items.Children.Clear();
                for (var index = 0; index < shown.Length; index++)
                {
                    var suggestion = shown[index];
                    items.Children.Add(Button((index == highlighted ? "› " : "") + suggestion.Label,
                        "Diesen Vorschlag ausdrücklich in das Empfängerfeld übernehmen.", () => Run(() => AcceptSuggestion(suggestion))));
                }
            }
            input.TextChanged += (_, _) =>
            {
                if (applying || !input.IsFocused || !Editable || _busy || _host._contacts.Unavailable) { popup.IsOpen = false; return; }
                var value = input.Text ?? "";
                var caret = Math.Clamp(input.CaretIndex, 0, value.Length);
                shown = _host._contacts.Index.Suggest(value, caret, AccountId, []);
                highlighted = -1;
                RenderChoices();
                popup.IsOpen = shown.Length > 0;
            };
            input.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (!popup.IsOpen || shown.Length == 0 || e.KeyModifiers != KeyModifiers.None) return;
                switch (e.Key)
                {
                    case Key.Down: highlighted = (highlighted + 1) % shown.Length; RenderChoices(); break;
                    case Key.Up: highlighted = highlighted <= 0 ? shown.Length - 1 : highlighted - 1; RenderChoices(); break;
                    case Key.Enter when highlighted >= 0: AcceptSuggestion(shown[highlighted]); break;
                    case Key.Escape: popup.IsOpen = false; break;
                    default: return;
                }
                e.Handled = true;
            }, RoutingStrategies.Tunnel);
            input.LostFocus += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!input.IsFocused && !items.IsKeyboardFocusWithin) popup.IsOpen = false;
            });
            _window.Closed += (_, _) => popup.IsOpen = false;
        }
    }
}
