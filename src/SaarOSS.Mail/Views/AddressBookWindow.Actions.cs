// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed partial class AddressBookWindow
{
    private async void Edit(MailContact? contact, MailContact? preset = null)
    {
        if (!_ready || _saving) return;
        var scope = contact?.AccountId ?? preset?.AccountId ?? CurrentScope.Account;
        if (contact is not null) scope = contact.AccountId;
        if (_restricted && !AddressBookRules.VisibleInAccount(scope, _senderAccount)) return;
        var editor = new ContactEditorWindow(contact ?? preset ?? new MailContact { AccountId = scope }, _book.Groups,
            ScopeName(scope), contact is null) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not { } result) return;
        var duplicates = _index.FindDuplicates(result).Where(candidate => !_restricted ||
            AddressBookRules.VisibleInAccount(candidate.Contact.AccountId, _senderAccount)).ToArray();
        if (duplicates.Length > 0 && !Confirm("Mögliche doppelte Kontakte",
            string.Join("\n", duplicates.Take(7).Select(candidate => $"{candidate.Contact.Name} · {candidate.Reason}")) + "\n\nDiesen Kontakt trotzdem separat speichern?")) return;
        var contacts = contact is null ? _book.Contacts.Append(result).ToArray() : _book.Contacts.Select(item => item.Id == result.Id ? result : item).ToArray();
        if (await SaveAsync(_book with { Contacts = contacts }) && _list.Items.Contains(result)) { _list.SelectedItem = result; _list.ScrollIntoView(result); }
    }

    private async void Favorite()
    {
        var ids = Selected.Select(contact => contact.Id).ToHashSet();
        var mark = Selected.Any(contact => !contact.Favorite);
        await SaveAsync(_book with { Contacts = _book.Contacts.Select(contact => ids.Contains(contact.Id)
            ? contact with { Favorite = mark, Modified = DateTimeOffset.UtcNow } : contact).ToArray() });
    }

    private async void Remove()
    {
        var ids = Selected.Select(contact => contact.Id).ToHashSet();
        if (ids.Count == 0 || !Confirm("Kontakte entfernen", $"{ids.Count} ausgewählte Kontakte aus dem lokalen Adressbuch entfernen?")) return;
        await SaveAsync(_book with { Contacts = _book.Contacts.Where(contact => !ids.Contains(contact.Id)).ToArray() });
    }

    private async void Transfer()
    {
        var selection = Selected;
        if (selection.Length == 0) return;
        var destination = new ComboBox { ItemsSource = Scopes(destinations: true).ToArray(), SelectedIndex = 0, ToolTip = "Zieladressbuch wählen." };
        var move = new CheckBox { Content = "Verschieben statt kopieren", ToolTip = "Nach erfolgreicher Übernahme die Originale entfernen." };
        if (!Prompt("Kontakte übertragen", "Beim Wechsel des Adressbuchs entfallen die bisherigen Gruppenzuordnungen. Gemeinsame Kontakte sind in allen Konten auswählbar.",
                [ComposeUi.Field("Zieladressbuch", destination), move], "Übertragen") || destination.SelectedItem is not Scope target) return;
        var source = selection.Where(contact => move.IsChecked != true || contact.AccountId != target.Account).ToArray();
        if (source.Length == 0) return;
        var ids = source.Select(contact => contact.Id).ToHashSet();
        var duplicates = source.Count(contact => _index.FindDuplicates(contact with { Id = Guid.Empty, AccountId = target.Account })
            .Any(candidate => candidate.Contact.AccountId == target.Account && !ids.Contains(candidate.Contact.Id) ||
                move.IsChecked != true && candidate.Contact.Id == contact.Id && contact.AccountId == target.Account));
        if (duplicates > 0 && !Confirm("Mögliche Dubletten", $"Für {duplicates} Kontakte gibt es mögliche Dubletten im Ziel. Als getrennte Einträge übernehmen?")) return;
        var placed = source.Select(contact => contact with { Id = move.IsChecked == true ? contact.Id : Guid.NewGuid(), AccountId = target.Account,
            GroupIds = contact.AccountId == target.Account ? contact.GroupIds : [], Modified = DateTimeOffset.UtcNow,
            Created = move.IsChecked == true ? contact.Created : DateTimeOffset.UtcNow });
        var kept = _book.Contacts.Where(contact => move.IsChecked != true || !ids.Contains(contact.Id));
        await SaveAsync(_book with { Contacts = kept.Concat(placed).ToArray() });
    }

    private async void EditGroup(Guid? id)
    {
        var previous = _book.Groups.FirstOrDefault(group => group.Id == id);
        var scope = previous is null ? CurrentScope.Account : previous.AccountId;
        var name = new TextBox { Text = previous?.Name ?? "", MaxLength = 80, ToolTip = "Name der Gruppe in diesem Adressbuch." };
        var color = new ComboBox { ItemsSource = AccountManagement.Colors, DisplayMemberPath = "Value", SelectedValuePath = "Key", SelectedValue = previous?.Color ?? "",
            ToolTip = "Farbe der Gruppe auswählen." };
        var distribution = new CheckBox { Content = "Als Verteiler verwenden", IsChecked = previous?.Distribution == true,
            ToolTip = "Die Gruppe zur Kontrolle und Übernahme mehrerer Empfänger anbieten." };
        if (!Prompt(previous is null ? "Gruppe anlegen" : "Gruppe bearbeiten", ScopeName(scope),
            [ComposeUi.Field("Gruppenname", name), ComposeUi.Field("Farbe", color), distribution], "Gruppe speichern")) return;
        var updated = new ContactGroup(id ?? Guid.NewGuid(), scope, name.Text.Trim(),
            color.SelectedValue as string ?? "", distribution.IsChecked == true);
        await SaveAsync(_book with { Groups = _book.Groups.Where(group => group.Id != id).Append(updated).ToArray() });
    }

    private async void AssignGroup()
    {
        var selection = Selected;
        if (selection.Length == 0 || selection.Any(contact => contact.AccountId != selection[0].AccountId)) return;
        var available = _book.Groups.Where(group => group.AccountId == selection[0].AccountId).ToArray();
        var choices = new ComboBox { ItemsSource = available, DisplayMemberPath = nameof(ContactGroup.Name), SelectedIndex = available.Length == 0 ? -1 : 0,
            ToolTip = "Gruppe im selben Adressbuch auswählen." };
        if (available.Length == 0 || !Prompt("Gruppenzuordnung", $"{selection.Length} ausgewählte Kontakte", [ComposeUi.Field("Gruppe", choices)], "Zuordnen") ||
            choices.SelectedItem is not ContactGroup group) return;
        var ids = selection.Select(contact => contact.Id).ToHashSet();
        await SaveAsync(_book with { Contacts = _book.Contacts.Select(contact => ids.Contains(contact.Id) && !contact.GroupIds.Contains(group.Id)
            ? contact with { GroupIds = [.. contact.GroupIds, group.Id], Modified = DateTimeOffset.UtcNow } : contact).ToArray() });
    }

    private async void RemoveGroup()
    {
        if (CurrentGroup() is not { } group || !Confirm("Gruppe entfernen", $"„{group.Name}“ entfernen? Alle Kontakte bleiben erhalten.")) return;
        await SaveAsync(ContactChanges.RemoveGroup(_book, group.Id));
    }

    private void FindDuplicates()
    {
        if (Selected is not [var contact]) return;
        var same = _index.FindDuplicates(contact);
        if (same.Length == 0) { _status.Text = "Keine Übereinstimmung bei Name, E-Mail-Adresse oder Telefonnummer gefunden."; return; }
        var pick = new ComboBox { ItemsSource = same.Select(candidate => $"{candidate.Contact.Name} · {ScopeName(candidate.Contact.AccountId)} · {candidate.Reason}").ToArray(),
            SelectedIndex = 0, IsTextSearchEnabled = false, ToolTip = "Einen möglichen doppelten Kontakt zur Gegenüberstellung auswählen." };
        if (!Prompt("Mögliche doppelte Kontakte", "Namensgleichheit kann unterschiedliche Personen betreffen.", [pick], "Gegenüberstellen")) return;
        var second = same[pick.SelectedIndex].Contact;
        if (contact.AccountId == second.AccountId) MergeContacts(contact, second);
        else MessageBox.Show(this, $"{contact.Name} · {ScopeName(contact.AccountId)}\n{string.Join(", ", contact.Emails)}\n\n{second.Name} · {ScopeName(second.AccountId)}\n{string.Join(", ", second.Emails)}\n\nVerschiebe die gewünschten Einträge ausdrücklich in dasselbe Adressbuch, bevor du sie zusammenführst.",
            "Kontakte in unterschiedlichen Adressbüchern", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Merge() { if (Selected is [var first, var second]) MergeContacts(first, second); }

    private async void MergeContacts(MailContact first, MailContact second)
    {
        (ContactField Field, string Label, Func<MailContact, string> Value)[] definitions =
        [
            (ContactField.GivenName,"Vorname", x=>x.GivenName), (ContactField.Surname,"Nachname", x=>x.Surname),
            (ContactField.DisplayName,"Anzeigename", x=>x.DisplayName), (ContactField.Title,"Titel", x=>x.Title),
            (ContactField.Company,"Firma", x=>x.Company), (ContactField.Department,"Abteilung", x=>x.Department),
            (ContactField.JobTitle,"Berufsbezeichnung", x=>x.JobTitle), (ContactField.Email,"E-Mail-Adressen", x=>string.Join(", ",x.Emails) + (x.PreferredEmail.Length == 0 ? "" : $" · Bevorzugt: {x.PreferredEmail}")),
            (ContactField.PrivatePhone,"Telefon privat", x=>x.PrivatePhone), (ContactField.BusinessPhone,"Telefon geschäftlich", x=>x.BusinessPhone),
            (ContactField.Mobile,"Mobiltelefon", x=>x.Mobile), (ContactField.Postal,"Postanschriften", x=>string.Join("\n",x.PostalAddresses.Select(address=>$"{(address.Kind==ContactAddressKind.Business?"Geschäftlich":"Privat")}: {address}"))),
            (ContactField.Website,"Internetseite", x=>x.Website), (ContactField.Birthday,"Geburtstag", x=>x.Birthday?.ToString("dd.MM.yyyy")??""),
            (ContactField.Notes,"Notizen", x=>x.Notes), (ContactField.Photo,"Foto", x=>x.Photo is null?"Keines":"Vorhanden"),
            (ContactField.Categories,"Kategorien", x=>string.Join(", ",x.Categories)),
            (ContactField.Groups,"Gruppen", x=>string.Join(", ",_book.Groups.Where(group=>x.GroupIds.Contains(group.Id)).Select(group=>group.Name))),
            (ContactField.Favorite,"Favorit", x=>x.Favorite?"Ja":"Nein")
        ];
        var choices = definitions.Select(definition => (definition.Field, Choice: new CheckBox
        {
            Content = ComposeUi.Text($"{definition.Label}\n1 · {definition.Value(first)}\n2 · {definition.Value(second)}", 12),
            Margin = new(0, 0, 0, 7), ToolTip = "Aktivieren, um das Feld von Kontakt 2 zu übernehmen. Sonst bleibt der Wert aus Kontakt 1."
        })).ToArray();
        var photos = new WrapPanel();
        photos.Children.Add(new Image { Width = 48, Height = 48, Source = ContactPhotoAdapter.Display(first.Photo), ToolTip = "Foto aus Kontakt 1" });
        photos.Children.Add(new Image { Width = 48, Height = 48, Source = ContactPhotoAdapter.Display(second.Photo), ToolTip = "Foto aus Kontakt 2" });
        var both = new CheckBox { Content = "E-Mail-Adressen beider Kontakte übernehmen", ToolTip = "Identische Adressen nur einmal behalten. Die bevorzugte Adresse folgt der Feldauswahl." };
        if (!Prompt("Kontakte zusammenführen",
            $"1 · {first.Name} · Erstellt {first.Created.ToLocalTime():g}, geändert {first.Modified.ToLocalTime():g}\n2 · {second.Name} · Erstellt {second.Created.ToLocalTime():g}, geändert {second.Modified.ToLocalTime():g}\nAktiviere die Werte aus Kontakt 2. Der zweite Eintrag wird mit der Bestätigung entfernt.",
            new UIElement[] { photos, both }.Concat(choices.Select(choice => choice.Choice)), "Bestätigt zusammenführen", height: 630)) return;
        try { await SaveAsync(ContactChanges.Merge(_book, first, second, choices.Where(item => item.Choice.IsChecked == true).Select(item => item.Field).ToHashSet(), both.IsChecked == true)); }
        catch (InvalidDataException ex) { _status.Text = ex.Message; }
    }

    private async void Import()
    {
        if (_importing || !_ready || _saving) return;
        var scope = CurrentScope.Account;
        if (CurrentScope.All)
        {
            var target = new ComboBox { ItemsSource = Scopes(destinations: true).ToArray(), SelectedIndex = 0,
                ToolTip = "Gemeinsames oder kontobezogenes Zieladressbuch wählen." };
            if (!Prompt("Zieladressbuch wählen", "Wähle, in welchem Adressbuch die importierten Kontakte gespeichert werden sollen.",
                [ComposeUi.Field("Zieladressbuch", target)], "Datei auswählen") || target.SelectedItem is not Scope chosen) return;
            scope = chosen.Account;
        }
        var dialog = new OpenFileDialog { Filter = "vCard (*.vcf)|*.vcf|CSV (*.csv)|*.csv", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        _importing = true;
        UpdateActions();
        _status.Text = "Importdatei wird lokal gelesen …";
        try
        {
            var importPath = dialog.FileName;
            var bytes = await Task.Run(() => ContactTransferFiles.ReadLocalFile(importPath));
            ContactImportResult imported;
            switch (Path.GetExtension(importPath).ToLowerInvariant())
            {
                case ".vcf":
                    imported = await Task.Run(() => ContactTransferFiles.ImportVCard(bytes, scope));
                    break;
                case ".csv":
                    var table = await Task.Run(() => ContactTransferFiles.ReadCsv(bytes));
                    var fields = ContactTransferFiles.Headers.Select(pair => (Field: pair.Key, Caption: pair.Value)).Prepend((Field: ContactCsvField.Ignore, Caption: "Überspringen")).ToArray();
                    var map = table.Headers.Select(header => new ComboBox { ItemsSource = fields.Select(field => field.Caption).ToArray(),
                        SelectedIndex = Array.FindIndex(fields, field => field.Field == ContactTransferFiles.GuessColumn(header)), ToolTip = "Zielfeld für diese CSV-Spalte wählen." }).ToArray();
                    if (!Prompt("CSV-Felder zuordnen", "Lege fest, welche Spalten übernommen werden.",
                        map.Select((box, index) => ComposeUi.Field(table.Headers[index], box)), "Vorschau", height: 560)) return;
                    var mapping = map.Select(box => fields[Math.Max(0, box.SelectedIndex)].Field).ToArray();
                    imported = await Task.Run(() => ContactTransferFiles.MapCsv(table, mapping));
                    break;
                default: throw new InvalidDataException("Wähle eine VCF- oder CSV-Datei.");
            }
            var candidates = imported.Rows.Where(row => row.Contact.Name != "Unbenannter Kontakt" || row.Contact.Emails.Length > 0 ||
                row.Contact.Notes.Length + row.Contact.PrivatePhone.Length + row.Contact.BusinessPhone.Length + row.Contact.Mobile.Length +
                row.Contact.Website.Length + row.Contact.PostalAddresses.Length + row.Contact.Categories.Length > 0 || row.ImportedPhoto is not null).ToArray();
            if (candidates.Length == 0) { _status.Text = $"Keine importierbaren Kontakte. Abgewiesen: {imported.Rejected}."; return; }
            var known = _book.Contacts.Where(contact => contact.AccountId == scope).ToArray();
            var emails = known.SelectMany(contact => contact.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var names = known.Select(contact => contact.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            var preview = candidates.Select((row, index) =>
            {
                var reasons = new List<string>();
                if (!names.Add(row.Contact.Name)) reasons.Add("Name bereits vorhanden");
                if (row.Contact.Emails.Any(email => emails.Contains(email))) reasons.Add("Adresse bereits vorhanden");
                emails.UnionWith(row.Contact.Emails);
                return new ImportChoice(index, $"{row.Contact.Name} · {string.Join(", ", row.Contact.Emails)}" + (reasons.Count == 0 ? "" : $" · {string.Join(", ", reasons)}"), reasons.Count == 0);
            }).ToArray();
            var list = new ListBox { ItemsSource = preview, MaxHeight = 475, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            var template = new FrameworkElementFactory(typeof(CheckBox));
            template.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding(nameof(ImportChoice.Caption)));
            template.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new System.Windows.Data.Binding(nameof(ImportChoice.Include)) { Mode = System.Windows.Data.BindingMode.TwoWay });
            template.SetValue(ToolTipProperty, "Aktiviert übernimmt diesen Kontakt als eigenständigen Eintrag.");
            list.ItemTemplate = new DataTemplate { VisualTree = template };
            if (!Prompt("Importvorschau", $"Ziel: {ScopeName(scope)}\n{preview.Length} Einträge · {imported.Rejected} abgewiesen · {imported.IgnoredImages} Fotos übersprungen.\nMögliche Dubletten sind abgewählt. Bestehende Einträge bleiben erhalten.",
                [list], "Auswahl importieren", height: 630)) return;
            var skippedPhotos = 0;
            var contacts = new List<MailContact>();
            foreach (var choice in preview.Where(item => item.Include))
            {
                var row = candidates[choice.Index];
                byte[]? photo = null;
                if (row.ImportedPhoto is not null)
                {
                    try { photo = ContactPhotoAdapter.Normalize(row.ImportedPhoto); }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or FormatException or NotSupportedException) { skippedPhotos++; }
                }
                contacts.Add(row.Contact with { AccountId = scope, Photo = photo });
            }
            if (contacts.Count > 0 && await SaveAsync(_book with { Contacts = [.. _book.Contacts, .. contacts] }))
                _status.Text = $"{contacts.Count} Kontakte importiert. {skippedPhotos + imported.IgnoredImages} Fotos übersprungen.";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { _status.Text = ex is InvalidDataException ? ex.Message : "Der Import konnte nicht geöffnet oder verarbeitet werden."; }
        finally { _importing = false; UpdateActions(updateCount: false); }
    }

    private sealed class ImportChoice(int index, string caption, bool include)
    {
        public int Index { get; } = index;
        public string Caption { get; } = caption;
        public bool Include { get; set; } = include;
    }

    private void Export()
    {
        var selected = Selected;
        var visible = _list.Items.Cast<MailContact>().ToArray();
        var choices = new List<(string Name, MailContact[] Contacts)>();
        if (selected.Length > 0) choices.Add(($"Ausgewählte Kontakte ({selected.Length})", selected));
        choices.Add(($"Sichtbare Kontakte ({visible.Length})", visible));
        if (GroupId is { } group)
        {
            var members = ScopedContacts().Where(contact => contact.GroupIds.Contains(group)).ToArray();
            choices.Add(($"Ganze Gruppe ({members.Length})", members));
        }
        var whole = ScopedContacts().ToArray();
        choices.Add(($"Ganzes Adressbuch ohne Filter ({whole.Length})", whole));
        var target = new ComboBox { ItemsSource = choices.Select(choice => choice.Name).ToArray(), SelectedIndex = 0, ToolTip = "Den genauen Umfang des Exports auswählen." };
        if (!Prompt("Unverschlüsselter Export", "VCF und CSV enthalten persönliche Daten im Klartext. Wähle einen geschützten Speicherort. Für eine verschlüsselte Datei nutze das Datenschutz-Zentrum.",
            [ComposeUi.Field("Umfang", target)], "Export bestätigen")) return;
        var list = choices[target.SelectedIndex].Contacts;
        if (list.Length == 0) { _status.Text = "Die gewählte Exportauswahl ist leer."; return; }
        var dialog = new SaveFileDialog { FileName = "SaarOSS-Kontakte", Filter = "vCard (*.vcf)|*.vcf|CSV für Tabellen (*.csv)|*.csv", AddExtension = true, OverwritePrompt = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var csv = Path.GetExtension(dialog.FileName).Equals(".csv", StringComparison.OrdinalIgnoreCase);
            if (!csv && !Path.GetExtension(dialog.FileName).Equals(".vcf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Die Dateiendung muss .vcf oder .csv sein.");
            ContactTransferFiles.WriteNew(dialog.FileName, csv ? ContactTransferFiles.ExportCsv(list) : ContactTransferFiles.ExportVCard(list), bom: csv);
            _status.Text = $"{list.Length} Kontakte exportiert.";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { _status.Text = ex is InvalidDataException ? ex.Message : "Export nicht möglich. Prüfe den lokalen Ordner und verwende einen neuen Dateinamen."; }
    }

    private bool Prompt(string title, string explanation, IEnumerable<UIElement> fields, string accept, double height = 325)
    {
        var dialog = ComposeUi.Dialog(this, title, 620, Math.Min(height, SystemParameters.WorkArea.Height));
        dialog.MinWidth = 435;
        dialog.MinHeight = 245;
        var layout = new DockPanel { Margin = new(15) };
        var intro = ComposeUi.Text(explanation, 12);
        DockPanel.SetDock(intro, Dock.Top);
        layout.Children.Add(intro);
        var buttons = new WrapPanel();
        var cancel = ComposeUi.Button("Abbrechen", "Die Auswahl verwerfen und zum Adressbuch zurückkehren.", () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ComposeUi.Button(accept, "Die angezeigte Auswahl ausdrücklich bestätigen.", () => dialog.DialogResult = true, primary: true));
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        var content = new StackPanel();
        foreach (var field in fields) content.Children.Add(field);
        if (content.Children.Count == 1 && content.Children[0] is ListBox single)
        { content.Children.Clear(); layout.Children.Add(single); }
        else layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = layout;
        return dialog.ShowDialog() == true;
    }
}

