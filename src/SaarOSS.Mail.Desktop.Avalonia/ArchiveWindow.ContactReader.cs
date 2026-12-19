// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private MailSummary? _contactHeader;
    private MessageSafetyReport? _contactEvidence;

    private ContextMenu ReaderContacts(bool recipient)
    {
        var menu = new ContextMenu();
        foreach (var (caption, help, action) in new (string, string, Func<MailSummary, MailboxAddress, Task>)[]
        {
            ("Zum Adressbuch hinzufügen …", "Die Adresse als neuen Kontakt prüfen und nur auf Bestätigung speichern.", async (message, address) =>
            {
                if (AddressBookRules.CanonicalEmail(address.Address) is not { } valid) return;
                await OpenContactsAsync(this, new MailContact { AccountId = _liveAccounts.Any(account => account.Id == message.AccountId) ? message.AccountId : null,
                    DisplayName = address.Name ?? "", Emails = [valid], PreferredEmail = valid });
            }),
            ("Vorhandenen Kontakt öffnen …", "Eine Übereinstimmung im gemeinsamen oder passenden Kontoadressbuch öffnen.", OpenMatchingContactAsync),
            ("E-Mail-Adresse kopieren", "Nur die ausgewählte E-Mail-Adresse in die Zwischenablage kopieren.", async (_, address) =>
            {
                if (Clipboard is { } clipboard && AddressBookRules.CanonicalEmail(address.Address) is { } valid)
                    await clipboard.SetTextAsync(valid);
            }),
            ("Nachricht verfassen …", "Einen neuen lokalen Entwurf an die ausgewählte Adresse öffnen.", async (message, address) =>
            {
                if (AddressBookRules.CanonicalEmail(address.Address) is not { } valid) return;
                var account = _liveAccounts.FirstOrDefault(item => item.Id == message.AccountId && !item.Paused)
                    ?? AccountManagement.DefaultSender(_liveAccounts) ?? _liveAccounts.FirstOrDefault(item => !item.Paused);
                await ShowComposerAsync(new OutgoingDraft { AccountId = account?.Id ?? "", ExpectedAccountId = account?.Id ?? "", To = valid });
            }),
            ("Kontakt-Wächter öffnen …", "Adresse und sichtbare lokale Einträge vergleichen.", async (message, address) =>
            {
                var index = await LoadContactIndexAsync(reload: true);
                await ContactFindingDialogAsync(this, index is null ? ReviewRecipients(null, message.AccountId, []) :
                    ContactWatcher.Check(index, message.AccountId, address.Name, address.Address,
                        recipient ? null : ContactMailboxes(_contactEvidence?.ReplyToHeader).FirstOrDefault()?.Address, complete: _contactEvidence?.Limited != true));
            })
        })
        {
            var item = new MenuItem { Header = caption };
            menu.Items.Add(item);
            menu.Opening += (_, _) =>
            {
                item.IsEnabled = ReaderMailboxes(_contactHeader, recipient).Length > 0;
                Configure(item, caption, item.IsEnabled ? help : "Lade zuerst eine Nachricht mit einer lesbaren Adresse.");
            };
            item.Click += async (_, _) =>
            {
                if (_contactHeader is not { } message) return;
                try
                {
                    if (await PickReaderAddressAsync(ReaderMailboxes(message, recipient)) is { } address)
                        await action(message, address);
                }
                catch (Exception error) when (ComposeProblem(error))
                { await ComposeMessageAsync(this, "Adressbuch", "Die lokale Adressaktion konnte nicht abgeschlossen werden."); }
            };
        }
        return menu;
    }

    private static MailboxAddress[] ReaderMailboxes(MailSummary? item, bool recipient)
    {
        if (item is null) return [];
        if (recipient) return ContactMailboxes(item.Recipients);
        return MailboxAddress.TryParse(item.SenderAddress, out var address) ? [new MailboxAddress(item.Sender, address.Address)] : [];
    }

    private async Task<MailboxAddress?> PickReaderAddressAsync(MailboxAddress[] addresses)
    {
        if (addresses.Length <= 1) return addresses.FirstOrDefault();
        var dialog = ComposeDialog("SaarOSS Mail · Adresse wählen", 530, 380);
        var list = new ListBox { ItemsSource = addresses, SelectedIndex = 0 };
        Configure(list, "Adressen aus dem Nachrichtenkopf", "Die Adresse auswählen, auf die die Aktion angewendet werden soll.");
        var accept = Button("Adresse übernehmen", "Die markierte Adresse für die gewählte Aktion verwenden.", () => Run(() =>
            dialog.Close(list.SelectedItem as MailboxAddress)));
        dialog.Content = StackGrid("*,Auto", list, Actions(Cancel(dialog), accept));
        ((Control)dialog.Content).Margin = new Thickness(12);
        return await dialog.ShowDialog<MailboxAddress?>(this);
    }

    private async Task OpenMatchingContactAsync(MailSummary message, MailboxAddress address)
    {
        var normalized = AddressBookRules.CanonicalEmail(address.Address);
        var index = await LoadContactIndexAsync(reload: true);
        var matches = index?.AccountContacts(message.AccountId).Where(item =>
            item.Emails.Contains(normalized ?? "", StringComparer.OrdinalIgnoreCase)).Take(20).ToArray() ?? [];
        if (matches.Length == 1) { await OpenContactsAsync(this, selected: matches[0].Id); return; }
        if (matches.Length == 0)
        {
            await ComposeMessageAsync(this, "Kontakt öffnen", "Im gemeinsamen und im passenden Kontoadressbuch wurde kein eindeutiger Kontakt gefunden.");
            return;
        }
        var dialog = ComposeDialog("SaarOSS Mail · Kontakt auswählen", 560, 390);
        var list = new ListBox { ItemsSource = matches.Select(item => new ContactFilter<MailContact>(item,
            item.Name + " · " + ContactScopeName(item.AccountId))).ToArray(), SelectedIndex = 0 };
        Configure(list, "Übereinstimmende Kontakte", "Den gewünschten Kontakt ausdrücklich auswählen.");
        var accept = Button("Kontakt öffnen", "Den ausgewählten lokalen Kontakt anzeigen.", () => Run(() =>
            dialog.Close(list.SelectedItem is ContactFilter<MailContact> match ? match.Value : null)));
        dialog.Content = StackGrid("*,Auto", list, Actions(Cancel(dialog), accept));
        ((Control)dialog.Content).Margin = new Thickness(12);
        if (await dialog.ShowDialog<MailContact?>(this) is { } selected) await OpenContactsAsync(this, selected: selected.Id);
    }

    private static ContactFinding[] ReaderContactFindings(ContactIndex? index, MailSummary message, MessageSafetyReport? evidence)
    {
        if (index is null) return ReviewRecipients(null, message.AccountId, []);
        var source = ContactMailboxes(evidence?.FromHeader).FirstOrDefault();
        var reply = ContactMailboxes(evidence?.ReplyToHeader).FirstOrDefault()?.Address;
        return ContactWatcher.Check(index, message.AccountId, source?.Name ?? message.Sender,
            source?.Address ?? message.SenderAddress, reply, evidence is { Limited: false });
    }
}
