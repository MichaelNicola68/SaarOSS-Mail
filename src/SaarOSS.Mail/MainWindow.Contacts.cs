// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private ContactFinding[] _contactFindings = [];

    private void AddressBook_Click(object sender, RoutedEventArgs e) => OpenAddressBook();
    private void ContactWatcher_Click(object sender, RoutedEventArgs e) => OpenContactWatcher(this);

    private void OpenContactWatcher(Window owner) =>
        new ContactWatcherWindow(ActionReader is null ? [] : _contactFindings) { Owner = owner, Icon = Icon }.ShowDialog();

    private void OpenAddressBook(MailContact? create = null, Guid? open = null, string? scopedAccount = null, bool scoped = false)
    {
        AddressBookWindow? book = null;
        OutgoingDraft? draft = null;
        MailContact[]? accepted = null;
        ContactRecipientField target = default;
        string[] addresses = [];
        var candidates = _accounts.Where(account => !account.Paused).ToArray();
        book = new AddressBookWindow(_accounts.ToArray(), candidates.Length == 0 ? null : contacts =>
        {
            var privateScopes = contacts.Select(contact => contact.AccountId).OfType<string>().Distinct().ToArray();
            if (privateScopes.Length > 1)
            {
                MessageBox.Show(book!, "Wähle für eine Nachricht nur gemeinsame Kontakte und Kontakte des gleichen Absenderkontos.", "Absenderkonto wählen", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            var account = privateScopes.Length == 1 ? candidates.FirstOrDefault(candidate => candidate.Id == privateScopes[0]) :
                AccountManagement.DefaultSender(candidates) ?? candidates.FirstOrDefault(candidate => candidate.Id == _selectedAccount?.Id) ?? candidates.FirstOrDefault();
            if (account is null)
            {
                MessageBox.Show(book!, "Zum Verfassen braucht diese Auswahl ein eingerichtetes, aktives Absenderkonto. Kontakte eines ehemaligen Kontos kannst du bewusst in das gemeinsame Adressbuch übertragen.",
                    "Absenderkonto fehlt", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            var picker = new ContactRecipientsWindow(contacts, account, contacts.Length > 1 ? ContactRecipientField.Bcc : ContactRecipientField.To) { Owner = book, Icon = Icon };
            if (picker.ShowDialog() != true) return false;
            draft = new OutgoingDraft { AccountId = account.Id, ExpectedAccountId = account.Id };
            target = picker.Field;
            addresses = picker.Addresses;
            accepted = contacts;
            if (!scoped) book!.Close();
            return true;
        }, restricted: scoped, senderAccount: scopedAccount, create: create, open: open) { Owner = this, Icon = Icon };
        book.ShowDialog();
        if (draft is not null && accepted is not null)
        {
            var editor = new ComposeWindow(candidates, draft, _outgoingDraftStore, _mail) { Owner = this, Icon = Icon };
            editor.UseContactRecipients(target, addresses, accepted, draft.AccountId);
            editor.ShowDialog();
        }
    }

    private async Task<ContactFinding[]> AnalyzeMessageContactsAsync(MailSummary item, MessageSecurityAnalysis safety, bool headersAvailable)
    {
        var access = PlatformServices.AddressBook;
        try
        {
            await access.ReadAsync();
            var index = access.Index;
            var address = safety.ActualFromAddress.Contains('@') ? safety.ActualFromAddress : item.SenderAddress;
            var reply = safety.ReplyToAddress.Contains('@') || safety.ReplyToDiffers ? safety.ReplyToAddress : null;
            return await Task.Run(() => ContactWatcher.Check(index, item.AccountId, item.Sender, address, reply, headersAvailable));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return [new(ContactStatus.Incomplete, "Das geschützte Adressbuch konnte nicht gelesen werden.", "", "Prüfe Absender und Antwortadresse direkt im Nachrichtenkopf.")];
        }
    }

    private void AddressContext_Opening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not TextBlock text || text.ContextMenu is not { } menu || ActionReader is not { } message)
        { e.Handled = true; return; }
        menu.Items.Clear();
        var addresses = text == ReaderFrom ? SenderMailbox(message) is { } mailbox ? [mailbox] : Array.Empty<MailboxAddress>() :
            InternetAddressList.TryParse(message.Recipients, out var recipients) ? recipients.Mailboxes.Take(50).ToArray() : [];
        if (addresses.Length == 0 && text == ReaderRecipients)
            addresses = message.Recipients.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => MailboxAddress.TryParse(value, out var mailbox) ? mailbox : null).OfType<MailboxAddress>().Take(50).ToArray();
        if (addresses.Length == 0) { e.Handled = true; return; }
        if (addresses.Length == 1) AddAddressItems(menu.Items, message.AccountId, addresses[0]);
        else foreach (var address in addresses)
        {
            var item = new MenuItem { Header = address.Address, ToolTip = "Aktionen für diese tatsächliche Empfängeradresse." };
            AddAddressItems(item.Items, message.AccountId, address);
            menu.Items.Add(item);
        }
    }

    private static MailboxAddress? SenderMailbox(MailSummary message) =>
        AddressBookRules.CanonicalEmail(message.SenderAddress) is { } address ? new MailboxAddress(message.Sender, address) : null;

    private void AddMessageAddressMenu(ContextMenu menu, MessageIdentity? contextual)
    {
        var row = contextual is null ? ActionReader : _visibleMessages.FirstOrDefault(message => message.Identity == contextual);
        if (row is null || SenderMailbox(row) is not { } sender) return;
        var submenu = new MenuItem { Header = "Absender und Adressbuch", ToolTip = "Die tatsächliche Absenderadresse prüfen und Kontaktaktionen öffnen." };
        AddAddressItems(submenu.Items, row.AccountId, sender);
        menu.Items.Add(submenu);
    }

    private void AddAddressItems(ItemCollection menu, string accountId, MailboxAddress mailbox)
    {
        var address = AddressBookRules.CanonicalEmail(mailbox.Address);
        if (address is null) return;
        var known = PlatformServices.AddressBook.Unavailable ? null : PlatformServices.AddressBook.Index.AccountContacts(accountId)
            .FirstOrDefault(contact => contact.Emails.Contains(address, StringComparer.OrdinalIgnoreCase));
        menu.Add(LocalContextMenu.Action("Zum Adressbuch hinzufügen …", $"Adresse {address} im Kontaktformular prüfen und erst nach Bestätigung speichern.",
            () => OpenAddressBook(new MailContact { AccountId = accountId, DisplayName = mailbox.Name ?? "", Emails = [address], PreferredEmail = address },
                scopedAccount: accountId, scoped: true), true));
        menu.Add(LocalContextMenu.Action("Vorhandenen Kontakt öffnen", known is null ? "Im sichtbaren Adressbuch gibt es keine bestätigte Übereinstimmung." : "Die genau übereinstimmende gespeicherte Adresse anzeigen.",
            () => { if (known is not null) OpenAddressBook(open: known.Id, scopedAccount: accountId, scoped: true); }, known is not null));
        menu.Add(LocalContextMenu.Action("Adresse kopieren", "Die vollständige E-Mail-Adresse in die Windows-Zwischenablage kopieren.",
            () =>
            {
                try { Clipboard.SetText(address); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    MessageBox.Show(this, "Die Windows-Zwischenablage ist belegt. Versuche es erneut.", "Adresse kopieren", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }, true));
        menu.Add(LocalContextMenu.Action("Nachricht verfassen …", "Einen neuen Entwurf mit dieser Adresse und dem zugehörigen Ausgangskonto öffnen.", () => OpenCompose(address, originalAccountId: accountId), _accounts.Any(account => account.Id == accountId && !account.Paused)));
        menu.Add(LocalContextMenu.Action("Kontakt-Wächter öffnen", "Diese Adresse lokal mit dem passenden Adressbuch vergleichen.", () =>
        {
            var access = PlatformServices.AddressBook;
            var findings = access.Unavailable ? [] : ContactWatcher.Check(access.Index, accountId, mailbox.Name, address);
            new ContactWatcherWindow(findings) { Owner = this, Icon = Icon }.ShowDialog();
        }, true));
    }
}

