// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MimeKit;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

public sealed partial class ComposeWindow
{
    private readonly Dictionary<string, string> _privateRecipients = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<AccountConfig> ContactAccounts => (IReadOnlyList<AccountConfig>)_account.ItemsSource;

    private async Task LoadContactSuggestionsAsync()
    {
        try { await PlatformServices.AddressBook.ReadAsync(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { if (IsVisible) ShowStatus("Das geschützte Adressbuch ist gerade nicht verfügbar. Lokale Adressvorschläge aus dem Versandverlauf bleiben verfügbar.", true); }
    }

    private void OpenRecipientBook(ContactRecipientField field)
    {
        if (_busy || _draft.State != OutgoingState.Editable || Account is not { } account)
        { ShowStatus("Wähle zuerst ein Absenderkonto und öffne einen bearbeitbaren Entwurf.", true); return; }
        _completion.IsOpen = false;
        AddressBookWindow? book = null;
        book = new AddressBookWindow(ContactAccounts, contacts =>
        {
            var initial = contacts.Length > 1 ? ContactRecipientField.Bcc : field;
            var picker = new ContactRecipientsWindow(contacts, account, initial) { Owner = book };
            return picker.ShowDialog() == true && UseContactRecipients(picker.Field, picker.Addresses, contacts, account.Id);
        }, restricted: true, senderAccount: account.Id) { Owner = this, Icon = Icon };
        book.ShowDialog();
    }

    internal bool UseContactRecipients(ContactRecipientField selected, string[] addresses, MailContact[] contacts, string accountId)
    {
        if (_busy || _draft.State != OutgoingState.Editable || Account?.Id != accountId) return false;
        var target = selected == ContactRecipientField.To ? _to : selected == ContactRecipientField.Cc ? _cc : _bcc;
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var field in new[] { _to, _cc, _bcc })
        {
            foreach (var token in field.Text.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!MailboxAddress.TryParse(token, out var mailbox) || AddressBookRules.CanonicalEmail(mailbox.Address) is not { } address)
                { ShowStatus("Prüfe zuerst die vorhandenen Empfängerfelder. Es wurden keine Adressen übernommen.", true); return false; }
                existing.Add(address);
                count++;
            }
        }
        var fresh = addresses.Where(existing.Add).ToArray();
        if (fresh.Length == 0) { ShowStatus("Die Adressen stehen bereits in den Empfängerfeldern.", false); return true; }
        var addition = string.Join("; ", fresh);
        var newText = target.Text.TrimEnd() + (target.Text.Trim().Length == 0 ? "" : "; ") + addition;
        if (count + fresh.Length > 50 || newText.Length > target.MaxLength)
        { ShowStatus("Die Empfängergrenze würde überschritten. Wähle weniger Adressen aus.", true); return false; }
        foreach (var address in fresh)
            if (contacts.Any(contact => contact.AccountId == accountId && contact.Emails.Contains(address, StringComparer.OrdinalIgnoreCase)) &&
                !PlatformServices.AddressBook.Current.Contacts.Any(contact => contact.AccountId is null && contact.Emails.Contains(address, StringComparer.OrdinalIgnoreCase)))
                _privateRecipients[address] = accountId;

        if (target == _cc) _ccRow.Visibility = Visibility.Visible;
        if (target == _bcc) _bccRow.Visibility = Visibility.Visible;
        target.Text = newText;
        UpdateRecipientToggle(_showCc, _ccRow, _cc, "CC");
        UpdateRecipientToggle(_showBcc, _bccRow, _bcc, "BCC");
        ShowStatus($"{fresh.Length} Empfänger übernommen. {addresses.Length - fresh.Length} bereits eingetragene Adressen übersprungen.", false);
        return true;
    }

    private Dictionary<string, string>? SelectedPrivateScopes()
    {
        var parsed = new[] { _to.Text, _cc.Text, _bcc.Text }.SelectMany(field => field.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(token => MailboxAddress.TryParse(token, out var mailbox) ? AddressBookRules.CanonicalEmail(mailbox.Address) : null)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = _privateRecipients.Where(binding => parsed.Contains(binding.Key)).ToDictionary(binding => binding.Key, binding => binding.Value, StringComparer.OrdinalIgnoreCase);
        return selected.Count > 0 ? selected : null;
    }

    private ContactFinding[] ReviewContacts(OutgoingReview review, string? scope)
    {
        var addressBook = PlatformServices.AddressBook;
        if (addressBook.Unavailable)
            return [new(ContactStatus.Incomplete, "Das geschützte Adressbuch konnte nicht gelesen werden.", "", "Prüfe Empfängeradressen einzeln.")];
        return review.Recipients.Take(50).SelectMany(mailbox => ContactWatcher.Check(addressBook.Index, scope, mailbox.Name, mailbox.Address)).ToArray();
    }
}

