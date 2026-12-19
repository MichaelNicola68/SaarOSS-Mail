// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static (string Label, string Value)[] ContactFields(MailContact item, ContactGroup[] groups) =>
        ContactFieldValues(item, groups).Select(field => (field.Label, field.Value)).ToArray();

    private static (ContactField Field, string Label, string Value)[] ContactFieldValues(MailContact item, ContactGroup[] groups) =>
    [
        (ContactField.GivenName,"Vorname",item.GivenName), (ContactField.Surname,"Nachname",item.Surname),
        (ContactField.DisplayName,"Anzeigename",item.DisplayName), (ContactField.Title,"Titel",item.Title),
        (ContactField.Company,"Firma",item.Company), (ContactField.Department,"Abteilung",item.Department),
        (ContactField.JobTitle,"Beruf",item.JobTitle), (ContactField.Email,"E-Mail-Adressen",
            string.Join("; ",item.Emails) + (item.PreferredEmail.Length == 0 ? "" : Environment.NewLine + "Bevorzugt " + item.PreferredEmail)),
        (ContactField.PrivatePhone,"Telefon privat",item.PrivatePhone), (ContactField.BusinessPhone,"Telefon geschäftlich",item.BusinessPhone),
        (ContactField.Mobile,"Mobiltelefon",item.Mobile), (ContactField.Postal,"Anschriften",string.Join(Environment.NewLine,
            item.PostalAddresses.Select(address => (address.Kind == ContactAddressKind.Business ? "Geschäftlich · " : "Privat · ") + address))),
        (ContactField.Website,"Internetseite",item.Website), (ContactField.Birthday,"Geburtstag",item.Birthday?.ToString("dd.MM.yyyy") ?? ""),
        (ContactField.Notes,"Notizen",item.Notes), (ContactField.Photo,"Kontaktfoto",item.Photo is null ? "" : "Vorhanden"),
        (ContactField.Categories,"Kategorien",string.Join(", ",item.Categories)),
        (ContactField.Groups,"Gruppen und Verteiler",string.Join(", ", groups.Where(group => item.GroupIds.Contains(group.Id)).Select(group => group.Name))),
        (ContactField.Favorite,"Favorit",item.Favorite ? "Ja" : "")
    ];

    private static async Task<string?> PickContactPathAsync(Window owner, string title, params FilePickerFileType[] types)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new() { Title = title, AllowMultiple = false, FileTypeFilter = types });
        if (files.Count == 0) return null;
        return files[0].TryGetLocalPath() ?? throw new InvalidDataException("Wähle eine lokale Datei.");
    }

    private static async Task<string?> SaveContactPathAsync(Window owner, string title, string name, string extension, FilePickerFileType kind)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new()
            { Title = title, SuggestedFileName = name, DefaultExtension = extension, FileTypeChoices = [kind] });
        if (file is null) return null;
        return file.TryGetLocalPath() ?? throw new InvalidDataException("Wähle einen lokalen Speicherort.");
    }

    private static byte[] NormalizeContactPhoto(byte[] bytes)
    {
        var size = ContactPhotoRules.Inspect(bytes);
        using var source = new MemoryStream(bytes, writable: false);
        using var picture = Math.Max(size.Width, size.Height) <= ContactPhotoRules.AvatarSize ? new Bitmap(source) :
            size.Width >= size.Height ? Bitmap.DecodeToWidth(source, ContactPhotoRules.AvatarSize) : Bitmap.DecodeToHeight(source, ContactPhotoRules.AvatarSize);
        using var result = new MemoryStream();
        picture.Save(result, PngBitmapEncoderOptions.Default);
        var clean = result.ToArray();
        if (!ContactPhotoRules.IsNormalized(clean)) throw new InvalidDataException("Das normalisierte Kontaktfoto ist zu groß.");
        return clean;
    }

    private sealed partial class ContactBookWindow
    {
        private Task<bool> PromptAsync(string title, string label, IEnumerable<Control> fields, string accept)
        {
            var dialog = _host.ComposeDialog("SaarOSS Mail · " + title, 650, 540);
            var content = new StackPanel { Spacing = 6, Children = { Text(label, wrap: true) } };
            foreach (var field in fields) content.Children.Add(field);
            var apply = Button(accept, "Die angezeigte Auswahl ausdrücklich übernehmen.", () => Run(() => dialog.Close(true)));
            apply.Classes.Add("primary");
            dialog.Content = StackGrid("*,Auto", ComposeScroll(content), Actions(Cancel(dialog), apply));
            ((Control)dialog.Content).Margin = new Thickness(12);
            return dialog.ShowDialog<bool>(_window);
        }

        private async Task EditAsync(MailContact? contact = null, MailContact? preset = null)
        {
            var original = contact ?? preset ?? new MailContact { AccountId = Target };
            var dialog = _host.ComposeDialog(contact is null ? "SaarOSS Mail · Neuer Kontakt" : "SaarOSS Mail · Kontakt bearbeiten", 855, 630);
            var fields = new Dictionary<TextBox, Control>();
            var status = Text("", 12, "Attention", wrap: true);
            TextBox Input(string label, string value, int limit, bool multi = false)
            {
                var input = new TextBox { Text = value, MaxLength = limit, AcceptsReturn = multi };
                Configure(input, label, label + " für diesen Kontakt eingeben.");
                fields.Add(input, StackGrid("Auto,Auto", Text(label, 12, "Muted"), input));
                return input;
            }
            var given = Input("Vorname", original.GivenName, 120);
            var surname = Input("Nachname", original.Surname, 120);
            var name = Input("Anzeigename", original.DisplayName, 180);
            var title = Input("Titel", original.Title, 80);
            var company = Input("Firma", original.Company, 180);
            var department = Input("Abteilung", original.Department, 120);
            var job = Input("Beruf", original.JobTitle, 120);
            var email = Input("E-Mail-Adressen (mit Semikolon trennen)", string.Join("; ", original.Emails), 8192);
            var preferred = Input("Bevorzugte E-Mail-Adresse", original.PreferredEmail, 512);
            var privatePhone = Input("Telefon privat", original.PrivatePhone, 80);
            var businessPhone = Input("Telefon geschäftlich", original.BusinessPhone, 80);
            var mobile = Input("Mobiltelefon", original.Mobile, 80);
            var website = Input("Internetseite", original.Website, 512);
            var birthday = Input("Geburtstag (TT.MM.JJJJ)", original.Birthday?.ToString("dd.MM.yyyy") ?? "", 10);
            var notes = Input("Notizen", original.Notes, 4096, true);
            var categories = Input("Kategorien (mit Semikolon trennen)", string.Join("; ", original.Categories), 1300);
            var addresses = new StackPanel { Spacing = 6 };
            var postalForms = new List<(ComboBox Kind, TextBox Street, TextBox Zip, TextBox City, TextBox Country)>();
            void AddressForm(PostalContactAddress address)
            {
                if (postalForms.Count >= 16) { status.Text = "Bis zu 16 Anschriften sind möglich."; return; }
                var kind = new ComboBox { ItemsSource = new[] { "Privat", "Geschäftlich" }, SelectedIndex = (int)address.Kind };
                Configure(kind, "Art der Anschrift", "Private oder geschäftliche Anschrift wählen.");
                TextBox Postal(string label, string value, int maximum)
                {
                    var input = new TextBox { PlaceholderText = label, Text = value, MaxLength = maximum };
                    Configure(input, label, label + " dieser Anschrift eingeben.");
                    return input;
                }
                var row = (Kind: kind, Street: Postal("Straße", address.Street, 180), Zip: Postal("Postleitzahl", address.PostalCode, 30),
                    City: Postal("Ort", address.City, 120), Country: Postal("Land", address.Country, 120));
                postalForms.Add(row);
                var panel = new StackPanel { Spacing = 3, Children = { kind, row.Street, row.Zip, row.City, row.Country } };
                panel.Children.Add(Button("Anschrift entfernen", "Nur diese Anschrift aus dem geöffneten Kontaktformular entfernen.", () => Run(() =>
                    { postalForms.Remove(row); addresses.Children.Remove(panel); })));
                addresses.Children.Add(Panel(panel));
            }
            var addressForm = new StackPanel { Children = { addresses,
                Button("Anschrift hinzufügen", "Ein weiteres privates oder geschäftliches Adressfeld öffnen.", () => Run(() =>
                    AddressForm(new(ContactAddressKind.Private, "", "", "", "")))) } };
            foreach (var address in original.PostalAddresses) AddressForm(address);
            var groupChecks = _book.Groups.Where(group => group.AccountId == original.AccountId).Select(group =>
                (group.Id, Choice: ContactCheck(group.Name, "Kontakt dieser Gruppe zuordnen.", original.GroupIds.Contains(group.Id)))).ToArray();
            var favorite = ContactCheck("Favorit", "Kontakt in der Favoritenansicht anbieten.", original.Favorite);
            var photo = original.Photo;
            var photoStatus = Text(photo is null ? "Kein Foto" : "Kontaktfoto vorhanden", wrap: true);
            var photoActions = ComposeBar(Button("Foto auswählen …", "Lokales PNG oder JPEG prüfen und einbetten.", async () =>
            {
                try
                {
                    if (await PickContactPathAsync(dialog, "Kontaktfoto auswählen", new FilePickerFileType("PNG oder JPEG") { Patterns = ["*.png","*.jpg","*.jpeg"] }) is not { } path) return;
                    photo = await Task.Run(() => NormalizeContactPhoto(ContactTransferFiles.ReadLocalFile(path, ContactPhotoRules.MaximumInput)));
                    photoStatus.Text = "Kontaktfoto ausgewählt";
                }
                catch (Exception error) when (ComposeProblem(error)) { status.Text = "Das lokale Kontaktfoto konnte nicht verarbeitet werden."; }
            }), Button("Foto entfernen", "Das Foto aus diesem Kontaktformular entfernen.", () => Run(() =>
                { photo = null; photoStatus.Text = "Kein Foto"; })), photoStatus);
            TabItem Tab(string label, params Control[] children)
            {
                var content = new StackPanel { Spacing = 6, Margin = new Thickness(3, 10, 4, 1) };
                foreach (var child in children) content.Children.Add(child is TextBox input ? fields[input] : child);
                var tab = new TabItem { Header = label, Content = ComposeScroll(content) };
                Configure(tab, label, "Kontaktdaten im Bereich „" + label + "“ bearbeiten.");
                return tab;
            }
            var groupsView = Section("Gruppen und Verteiler", ComposeBar(groupChecks.Select(item => (Control)item.Choice).ToArray()));
            groupsView.IsVisible = groupChecks.Length > 0;
            var tabs = new TabControl
            {
                ItemsSource = new[]
                {
                    Tab("Allgemein", name, given, surname, title, birthday, favorite, groupsView),
                    Tab("E-Mail-Adressen", email, preferred), Tab("Telefon", privatePhone, businessPhone, mobile),
                    Tab("Anschriften", addressForm), Tab("Firma", company, department, job, website),
                    Tab("Notizen", notes, categories), Tab("Kontaktfoto", photoActions)
                },
                SelectedIndex = 0
            };
            MailContact? result = null;
            var apply = Button("Kontakt speichern", "Eingaben prüfen und den Kontakt verschlüsselt speichern.", async () =>
            {
                try
                {
                    DateOnly? date = null;
                    if (!string.IsNullOrWhiteSpace(birthday.Text))
                    {
                        if (!DateOnly.TryParseExact(birthday.Text, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                            throw new InvalidDataException("Gib den Geburtstag im Format TT.MM.JJJJ ein.");
                        date = value;
                    }
                    string Value(TextBox field) => field.Text?.Trim() ?? "";
                    var candidate = AddressBookRules.Prepare(original with
                    {
                        GivenName = Value(given), Surname = Value(surname), DisplayName = Value(name), Title = Value(title), Company = Value(company),
                        Department = Value(department), JobTitle = Value(job), Emails = SplitContactValues(email.Text), PreferredEmail = Value(preferred),
                        PrivatePhone = Value(privatePhone), BusinessPhone = Value(businessPhone), Mobile = Value(mobile), Website = Value(website),
                        Birthday = date, Notes = Value(notes), Categories = SplitContactValues(categories.Text), Favorite = favorite.IsChecked == true,
                        PostalAddresses = postalForms.Select(row => new PostalContactAddress((ContactAddressKind)row.Kind.SelectedIndex,
                            Value(row.Street), Value(row.Zip), Value(row.City), Value(row.Country)))
                            .Where(address => address.Street.Length + address.PostalCode.Length + address.City.Length + address.Country.Length > 0).ToArray(),
                        GroupIds = groupChecks.Where(item => item.Choice.IsChecked == true).Select(item => item.Id).ToArray(),
                        Photo = photo, Modified = DateTimeOffset.UtcNow
                    });
                    var duplicates = _index.FindDuplicates(candidate);
                    if (duplicates.Length > 0 && !await _host.ComposeConfirmAsync(dialog, "Mögliche Dubletten",
                        string.Join(Environment.NewLine, duplicates.Take(7).Select(item => item.Contact.Name + " · " + item.Reason)),
                        "Als eigenen Kontakt speichern")) return;
                    result = candidate;
                    dialog.Close(true);
                }
                catch (InvalidDataException error) { status.Text = error.Message; }
            });
            apply.Classes.Add("primary");
            dialog.Content = StackGrid("Auto,*,Auto,Auto", Text(_host.ContactScopeName(original.AccountId), 14, "Muted", wrap: true),
                tabs, status, Actions(Cancel(dialog), apply));
            ((Control)dialog.Content).Margin = new Thickness(12);
            if (await dialog.ShowDialog<bool>(_window) && result is not null)
                await SaveAsync(_book with { Contacts = [.. _book.Contacts.Where(item => item.Id != result.Id), result] });
        }

        private async Task TransferAsync(bool move)
        {
            var selected = Selected;
            var scope = new ComboBox { ItemsSource = _host.ContactScopes(), SelectedIndex = 0 };
            Configure(scope, "Zieladressbuch", "Gemeinsames oder kontobezogenes Ziel wählen.");
            if (!await PromptAsync(move ? "Kontakte verschieben" : "Kontakte kopieren",
                "Beim Wechsel entfallen bisherige Gruppenzuordnungen. Gemeinsame Kontakte sind in allen Konten auswählbar.",
                [scope], move ? "Auswahl verschieben" : "Auswahl kopieren") || scope.SelectedItem is not ContactScope destination) return;
            var source = selected.Where(item => !move || item.AccountId != destination.Account).ToArray();
            if (source.Length == 0) return;
            var ids = source.Select(item => item.Id).ToHashSet();
            var existing = _book.Contacts.Where(item => item.AccountId == destination.Account && (!move || !ids.Contains(item.Id))).ToArray();
            var emails = existing.SelectMany(item => item.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var names = existing.Select(item => item.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            var duplicates = 0;
            foreach (var item in source)
            {
                if (!names.Add(item.Name) || item.Emails.Any(emails.Contains)) duplicates++;
                emails.UnionWith(item.Emails);
            }
            if (duplicates > 0 && !await _host.ComposeConfirmAsync(_window, "Mögliche Dubletten",
                $"{duplicates} Kontakte haben vergleichbare Einträge im Ziel.", "Als getrennte Kontakte übernehmen")) return;
            var placed = source.Select(item => item with { Id = move ? item.Id : Guid.NewGuid(), AccountId = destination.Account,
                GroupIds = item.AccountId == destination.Account ? item.GroupIds : [], Modified = DateTimeOffset.UtcNow });
            await SaveAsync(_book with { Contacts = [.. _book.Contacts.Where(item => !move || !ids.Contains(item.Id)), .. placed] });
        }

        private async Task RemoveAsync()
        {
            var selection = Selected.Select(item => item.Id).ToHashSet();
            if (selection.Count > 0 && await _host.ComposeConfirmAsync(_window, "Kontakte entfernen",
                $"{selection.Count:N0} ausgewählte lokale Kontakte entfernen?", "Kontakte entfernen"))
                await SaveAsync(_book with { Contacts = _book.Contacts.Where(item => !selection.Contains(item.Id)).ToArray() });
        }

        private Task FavoriteAsync()
        {
            var selected = Selected;
            var ids = selected.Select(item => item.Id).ToHashSet();
            var mark = selected.Any(item => !item.Favorite);
            return SaveAsync(_book with { Contacts = _book.Contacts.Select(item => ids.Contains(item.Id)
                ? item with { Favorite = mark, Modified = DateTimeOffset.UtcNow } : item).ToArray() });
        }

        private async Task EditGroupAsync(ContactGroup? previous)
        {
            var scope = previous is null ? Target : previous.AccountId;
            var field = new TextBox { Text = previous?.Name, MaxLength = 80, PlaceholderText = "Gruppenname" };
            Configure(field, "Gruppenname", "Name der Gruppe in diesem Adressbuch.");
            var distribution = ContactCheck("Als Verteiler verwenden", "Die Gruppe bei der Empfängerauswahl als Verteiler anbieten.", previous?.Distribution == true);
            if (!await PromptAsync("Kontaktgruppe", _host.ContactScopeName(scope), [field, distribution], "Gruppe speichern")) return;
            var updated = new ContactGroup(previous?.Id ?? Guid.NewGuid(), scope, field.Text?.Trim() ?? "", previous?.Color ?? "", distribution.IsChecked == true);
            await SaveAsync(_book with { Groups = [.. _book.Groups.Where(group => group.Id != updated.Id), updated] });
        }

        private async Task AssignGroupAsync()
        {
            var selection = Selected;
            var scope = selection[0].AccountId;
            var groupChoice = new ComboBox
            {
                ItemsSource = _book.Groups.Where(group => group.AccountId == scope).Select(group => new ContactFilter<ContactGroup>(group, group.Name)).ToArray(),
                SelectedIndex = 0
            };
            Configure(groupChoice, "Gruppe", "Gruppe im selben Adressbuch auswählen.");
            if (!await PromptAsync("Gruppe zuordnen", $"{selection.Length} Kontakte", [groupChoice], "Zuordnen") ||
                groupChoice.SelectedItem is not ContactFilter<ContactGroup> group) return;
            var ids = selection.Select(contact => contact.Id).ToHashSet();
            await SaveAsync(_book with { Contacts = _book.Contacts.Select(item => ids.Contains(item.Id) && !item.GroupIds.Contains(group.Value.Id)
                ? item with { GroupIds = [.. item.GroupIds, group.Value.Id], Modified = DateTimeOffset.UtcNow } : item).ToArray() });
        }

        private async Task RemoveGroupAsync()
        {
            if (GroupSelection is { } group && await _host.ComposeConfirmAsync(_window, "Gruppe entfernen",
                $"„{group.Name}“ entfernen? Alle Kontakte bleiben erhalten.", "Gruppe entfernen"))
                await SaveAsync(ContactChanges.RemoveGroup(_book, group.Id));
        }

        private async Task FindDuplicatesAsync()
        {
            var first = Selected.Single();
            var matches = _index.FindDuplicates(first);
            if (matches.Length == 0) { _info.Text = "Keine möglichen Dubletten gefunden."; return; }
            var choice = new ComboBox { ItemsSource = matches.Select(item => new ContactFilter<MailContact>(item.Contact,
                item.Contact.Name + " · " + item.Reason + " · " + _host.ContactScopeName(item.Contact.AccountId))).ToArray(), SelectedIndex = 0 };
            Configure(choice, "Mögliche Dubletten", "Vergleichskontakt auswählen. Namensgleichheit kann unterschiedliche Personen betreffen.");
            if (await PromptAsync("Mögliche Dubletten", "Prüfe, ob die Einträge dieselbe Person betreffen.", [choice], "Gegenüberstellen") &&
                choice.SelectedItem is ContactFilter<MailContact> second)
            {
                if (first.AccountId == second.Value.AccountId) await MergeAsync(first, second.Value);
                else await _host.ComposeMessageAsync(_window, "Verschiedene Adressbücher", "Führe Kontakte nur innerhalb desselben Adressbuchs zusammen.");
            }
        }

        private async Task MergeAsync(MailContact first, MailContact second)
        {
            var left = ContactFieldValues(first, _book.Groups);
            var right = ContactFieldValues(second, _book.Groups);
            var choices = left.Zip(right).Select(pair =>
            {
                var check = ContactCheck(pair.First.Label, "Aktivieren, um dieses Feld aus Kontakt 2 zu übernehmen.");
                check.Content = Text($"{pair.First.Label}\n1 · {pair.First.Value}\n2 · {pair.Second.Value}", wrap: true);
                return (pair.First.Field, Check: check);
            }).ToArray();
            var combine = ContactCheck("E-Mail-Adressen beider Kontakte übernehmen", "Doppelte E-Mail-Adressen nur einmal behalten.");
            if (await PromptAsync("Kontakte zusammenführen",
                $"1 · {first.Name}\n2 · {second.Name}\nWähle die Felder aus Kontakt 2. Nach der Bestätigung bleibt Kontakt 1 mit den übernommenen Daten erhalten.",
                new Control[] { combine }.Concat(choices.Select(item => item.Check)), "Bestätigt zusammenführen"))
                await SaveAsync(ContactChanges.Merge(_book, first, second, choices.Where(item => item.Check.IsChecked == true)
                    .Select(item => item.Field).ToHashSet(), combine.IsChecked == true));
        }
    }

    private static string[] SplitContactValues(string? value) =>
        (value ?? "").Split([';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
