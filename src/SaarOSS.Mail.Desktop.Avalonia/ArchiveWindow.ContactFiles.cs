// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static readonly FilePickerFileType ContactsVcf = new("vCard") { Patterns = ["*.vcf"] };
    private static readonly FilePickerFileType ContactsCsv = new("CSV-Kontakte") { Patterns = ["*.csv"] };
    private static readonly FilePickerFileType ContactsBackup = new("Verschlüsselte SaarOSS-Sicherung") { Patterns = ["*.saarbak"] };

    private sealed partial class ContactBookWindow
    {
        private sealed record TransferChoice(MailContact Contact, byte[]? Photo, string Description, CheckBox Include);

        private async Task ImportAsync()
        {
            var scopes = _host.ContactScopes();
            var target = new ComboBox { ItemsSource = scopes, SelectedItem = scopes.FirstOrDefault(scope => scope.Account == Target) ?? scopes[0] };
            Configure(target, "Zieladressbuch", "Das Ziel für alle ausgewählten importierten Kontakte wählen.");
            if (!await PromptAsync("Importziel", "Wähle das gemeinsame oder ein kontobezogenes Adressbuch.", [target], "Datei auswählen") ||
                target.SelectedItem is not ContactScope scope ||
                await PickContactPathAsync(_window, "Lokale Kontakte importieren", ContactsVcf, ContactsCsv) is not { } path) return;
            var bytes = await Task.Run(() => ContactTransferFiles.ReadLocalFile(path));
            ContactImportResult result;
            if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var table = await Task.Run(() => ContactTransferFiles.ReadCsv(bytes));
                var fields = ContactTransferFiles.Headers.Select(item => new ContactFilter<ContactCsvField>(item.Key, item.Value))
                    .Prepend(new(ContactCsvField.Ignore, "Überspringen")).ToArray();
                var mappings = table.Headers.Select(header =>
                {
                    var box = new ComboBox { ItemsSource = fields, SelectedItem = fields.FirstOrDefault(item =>
                        item.Value == ContactTransferFiles.GuessColumn(header)) ?? fields[0] };
                    Configure(box, "Zielfeld für " + header, "Passendes Kontaktfeld auswählen.");
                    return (Box: box, Row: StackGrid("Auto,Auto", Text(header, wrap: true), box));
                }).ToArray();
                if (!await PromptAsync("CSV-Felder zuordnen", "Lege fest, welche Spalten übernommen werden.",
                    mappings.Select(item => item.Row), "Vorschau öffnen")) return;
                var mapping = mappings.Select(item => ((ContactFilter<ContactCsvField>?)item.Box.SelectedItem)?.Value ?? ContactCsvField.Ignore).ToArray();
                result = await Task.Run(() => ContactTransferFiles.MapCsv(table, mapping));
            }
            else if (Path.GetExtension(path).Equals(".vcf", StringComparison.OrdinalIgnoreCase))
                result = await Task.Run(() => ContactTransferFiles.ImportVCard(bytes, scope.Account));
            else throw new InvalidDataException("Wähle eine lokale VCF- oder CSV-Datei.");
            var existing = _book.Contacts.Where(item => item.AccountId == scope.Account).ToArray();
            var names = existing.Select(item => item.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            var emails = existing.SelectMany(item => item.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var rows = result.Rows.Select(row =>
            {
                var sameName = row.Contact.Name != "Unbenannter Kontakt" && !names.Add(row.Contact.Name);
                var sameEmail = row.Contact.Emails.Any(emails.Contains);
                emails.UnionWith(row.Contact.Emails);
                var label = row.Contact.Name + " · " + row.Contact.MainEmail + (sameEmail ? " · Adresse vorhanden" : sameName ? " · Name vorhanden" : "");
                var check = ContactCheck(label, "Als eigenen Kontakt übernehmen.", !sameName && !sameEmail);
                check.Content = Text(label, wrap: true);
                return new TransferChoice(row.Contact, row.ImportedPhoto, label, check);
            }).ToArray();
            if (rows.Length == 0) { _info.Text = $"Keine importierbaren Kontakte. Abgewiesen: {result.Rejected}."; return; }
            var list = new ListBox { ItemsSource = rows, MaxHeight = 370,
                ItemTemplate = new FuncDataTemplate<TransferChoice>((item, _) => item?.Include ?? new CheckBox()) };
            Configure(list, "Importvorschau", "Aktivierte Einträge werden als neue Kontakte gespeichert.");
            if (!await PromptAsync("Importvorschau", $"{scope.Label} · {rows.Length} Kontakte · {result.Rejected} abgewiesen. Mögliche Dubletten sind abgewählt.",
                [list], "Auswahl importieren")) return;
            var selected = rows.Where(row => row.Include.IsChecked == true).ToArray();
            var imported = await Task.Run(() =>
            {
                var skipped = result.IgnoredImages;
                var contacts = new List<MailContact>();
                foreach (var row in selected)
                {
                    byte[]? photo = null;
                    if (row.Photo is { } input)
                    {
                        try { photo = NormalizeContactPhoto(input); }
                        catch (Exception error) when (ComposeProblem(error)) { skipped++; }
                    }
                    contacts.Add(row.Contact with { AccountId = scope.Account, Photo = photo });
                }
                return (Contacts: contacts, Skipped: skipped);
            });
            if (imported.Contacts.Count == 0) return;
            await SaveAsync(_book with { Contacts = [.. _book.Contacts, .. imported.Contacts] });
            _info.Text = $"{imported.Contacts.Count:N0} Kontakte importiert. {imported.Skipped:N0} Fotos übersprungen.";
        }

        private async Task<MailContact[]?> TransferSelectionAsync(bool allowSelection)
        {
            var selection = Selected;
            var ranges = new List<ContactFilter<MailContact[]>>();
            if (allowSelection && selection.Length > 0) ranges.Add(new(selection, $"{selection.Length:N0} ausgewählte Kontakte"));
            ranges.Add(new(_book.Contacts.Where(item => Scope.All || item.AccountId == Target).ToArray(), Scope.Label));
            if (GroupSelection is { } group)
                ranges.Add(new(_book.Contacts.Where(item => item.GroupIds.Contains(group.Id)).ToArray(), "Gruppe · " + group.Name));
            var range = new ComboBox { ItemsSource = ranges, SelectedIndex = 0 };
            Configure(range, "Umfang", "Ausgewählte Kontakte, ganze Adressbücher oder die aktive Gruppe verwenden.");
            return await PromptAsync("Kontaktumfang wählen", "Bestätige die Kontakte, die in die Datei aufgenommen werden sollen.", [range], "Weiter") &&
                range.SelectedItem is ContactFilter<MailContact[]> choice ? choice.Value : null;
        }

        private async Task ExportAsync()
        {
            if (await TransferSelectionAsync(true) is not { Length: > 0 } selected) return;
            var format = new ComboBox { ItemsSource = new[] { "vCard (VCF)", "Tabelle (CSV)" }, SelectedIndex = 0 };
            Configure(format, "Exportformat", "vCard oder CSV wählen.");
            if (!await PromptAsync("Unverschlüsselte Kontakte exportieren",
                "Diese Datei enthält persönliche Daten im Klartext. Wähle die Empfänger und den Speicherort bewusst.", [format], "Speicherort auswählen")) return;
            var csv = format.SelectedIndex == 1;
            if (await SaveContactPathAsync(_window, "Kontakte exportieren", "SaarOSS-Kontakte", csv ? "csv" : "vcf", csv ? ContactsCsv : ContactsVcf) is not { } path) return;
        await Task.Run(() => ContactTransferFiles.WriteNewExport(path, csv ? ContactTransferFiles.ExportCsv(selected) :
                ContactTransferFiles.ExportVCard(selected), bom: csv));
            _info.Text = $"{selected.Length:N0} Kontakte exportiert.";
        }

        private async Task BackupAsync()
        {
            var mode = new ComboBox { ItemsSource = new[] { "Verschlüsselte Sicherung erstellen", "Selektiv wiederherstellen" }, SelectedIndex = 0 };
            Configure(mode, "Sicherungsaktion", "Eine neue Kontaktsicherung erstellen oder Kontakte aus einer Datei übernehmen.");
            if (!await PromptAsync("Kontaktsicherung", "SaarOSS-Sicherungen sind verschlüsselt und lassen sich mit dem Sicherungskennwort plattformübergreifend öffnen.",
                [mode], "Weiter")) return;
            var restore = mode.SelectedIndex == 1;
            var path = restore
                ? await PickContactPathAsync(_window, "SaarOSS-Sicherung auswählen", ContactsBackup)
                : await SaveContactPathAsync(_window, "Kontakte verschlüsselt sichern", "SaarOSS-Kontakte", "saarbak", ContactsBackup);
            if (path is null) return;
            path = ContactTransferFiles.CheckedLocalPath(path);
            var password = new TextBox { PasswordChar = '●', MaxLength = 256 };
            Configure(password, "Sicherungskennwort", "Eigenständiges Kennwort für die verschlüsselte Sicherungsdatei.");
            var confirmation = new TextBox { PasswordChar = '●', MaxLength = 256 };
            Configure(confirmation, "Sicherungskennwort wiederholen", "Kennwort bestätigen. Es wird nur für diesen Vorgang verwendet.");
            if (!await PromptAsync("Sicherungskennwort", restore ? "Gib das Kennwort dieser Sicherungsdatei ein." :
                "Verwende ein eigenes Kennwort mit mindestens zwölf Zeichen und bewahre es getrennt von der Datei auf.",
                restore ? [password] : [password, confirmation], restore ? "Sicherung prüfen" : "Verschlüsselt speichern")) return;
            if (!restore && (password.Text is not { Length: >= 12 } || password.Text != confirmation.Text))
                throw new InvalidDataException("Das Kennwort muss mindestens zwölf Zeichen haben und mit der Wiederholung übereinstimmen.");
            var secret = Encoding.UTF8.GetBytes(password.Text ?? "");
            password.Text = confirmation.Text = "";
            try
            {
                if (restore) await RestoreAsync(await Task.Run(() => ProfileBackupFile.Read(path, secret)));
                else
                {
                    var snapshot = _book;
                    var bindings = _host._liveAccounts.ToDictionary(account => account.Id, account => account.Email, StringComparer.Ordinal);
                    await Task.Run(() => ProfileBackupFile.SaveNew(path, new ProfileBackup(DateTimeOffset.UtcNow)
                        { Contacts = snapshot, AccountBindings = bindings }, secret));
                    _info.Text = "Kontakte und Gruppen wurden verschlüsselt gesichert und die Sicherungsdatei wurde geprüft.";
                }
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }

        private async Task RestoreAsync(ProfileBackup backup)
        {
            var contacts = backup.Contacts ?? throw new InvalidDataException("Die Sicherungsdatei enthält kein Adressbuch.");
            var local = _host._liveAccounts.ToArray();
            string Bound(string id)
            {
                if (backup.AccountBindings?.GetValueOrDefault(id) is { } email)
                {
                    var matches = local.Where(account => account.Email.Equals(email, StringComparison.OrdinalIgnoreCase)).ToArray();
                    return matches.Length == 1 ? matches[0].Id : "";
                }
                return local.Any(account => account.Id == id) ? id : "";
            }
            var scopes = contacts.Contacts.Select(item => item.AccountId).Concat(contacts.Groups.Select(group => group.AccountId)).Distinct().ToArray();
            var choices = scopes.Select(scope => (Scope: scope, Check: ContactCheck(scope is null ? "Gemeinsames Adressbuch" :
                Bound(scope).Length > 0 ? _host.ContactScopeName(Bound(scope)) : "Gesichertes Adressbuch ohne passende Kontozuordnung",
                "Kontakte, Gruppen und Fotos dieses Adressbuchs in die Vorschau einbeziehen.", scope is null || Bound(scope).Length > 0))).ToArray();
            if (!await PromptAsync("Adressbücher auswählen", "Wähle die wiederherzustellenden Adressbücher.",
                choices.Select(item => item.Check), "Konflikte prüfen")) return;
            var selected = choices.Where(item => item.Check.IsChecked == true).Select(item => item.Scope).ToHashSet();
            var partial = contacts with { Contacts = contacts.Contacts.Where(item => selected.Contains(item.AccountId)).ToArray(),
                Groups = contacts.Groups.Where(group => selected.Contains(group.AccountId)).ToArray() };
            var merge = await Task.Run(() => ContactRestore.Merge(_book, partial, Bound));
            if (merge.Added + merge.GroupsAdded == 0)
            {
                _info.Text = $"Keine Ergänzungen. Konflikte: {merge.Conflicts}, ohne passende Kontozuordnung: {merge.Unassigned}.";
                return;
            }
            if (!await _host.ComposeConfirmAsync(_window, "Wiederherstellung bestätigen",
                $"{merge.Added} neue Kontakte und {merge.GroupsAdded} neue Gruppen. {merge.Conflicts} Konflikte werden übersprungen. " +
                $"{merge.Unassigned} Einträge haben keine passende Kontozuordnung. Bestehende Kontakte werden erhalten.", "Auswahl ergänzen")) return;
            await SaveAsync(merge.Book);
            _info.Text = $"{merge.Added} Kontakte und {merge.GroupsAdded} Gruppen wiederhergestellt.";
        }
    }
}
