// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class ContactEditorWindow : Window
{
    internal MailContact? Result { get; private set; }

    internal ContactEditorWindow(MailContact original, IEnumerable<ContactGroup> groups, string scope, bool isNew)
    {
        Title = isNew ? "SaarOSS Adressbuch – Neuer Kontakt" : "SaarOSS Adressbuch – Kontakt bearbeiten";
        Width = 690;
        Height = 720;
        MinWidth = 495;
        MinHeight = 370;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");
        var root = new DockPanel { Margin = new(16) };
        var header = new StackPanel();
        header.Children.Add(ComposeUi.Text(isNew ? "Neuer Kontakt" : "Kontakt bearbeiten", 22, true));
        header.Children.Add(ComposeUi.Text($"Adressbuch: {scope} · Alle Felder sind freiwillig.", 12));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var bottom = new StackPanel();
        var error = ComposeUi.Text("", 12);
        error.Foreground = ComposeUi.Brush("Danger");
        bottom.Children.Add(error);
        var actions = new WrapPanel();
        bottom.Children.Add(actions);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        var fields = new StackPanel { Margin = new(0, 6, 12, 4) };
        root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;

        var given = Field("Vorname", original.GivenName, 120);
        var surname = Field("Nachname", original.Surname, 120);
        var name = Field("Anzeigename", original.DisplayName, 180);
        var title = Field("Titel", original.Title, 80);
        var company = Field("Firma", original.Company, 180);
        var department = Field("Abteilung", original.Department, 120);
        var job = Field("Berufsbezeichnung", original.JobTitle, 120);
        var emails = Field("E-Mail-Adressen (eine je Zeile)", string.Join("\n", original.Emails), 8192, true);
        var preferred = Field("Bevorzugte E-Mail-Adresse", original.PreferredEmail, 512);
        var personalPhone = Field("Telefon privat", original.PrivatePhone, 80);
        var workPhone = Field("Telefon geschäftlich", original.BusinessPhone, 80);
        var mobile = Field("Mobiltelefon", original.Mobile, 80);
        var site = Field("Internetseite", original.Website, 512);
        var birthday = Field("Geburtstag (TT.MM.JJJJ)", original.Birthday?.ToString("dd.MM.yyyy") ?? "", 10);
        var categories = Field("Kategorien (durch Semikolon getrennt)", string.Join("; ", original.Categories), 1500);
        var notes = Field("Persönliche Notizen", original.Notes, 4096, true);
        var favorite = new CheckBox { Content = "Als Favorit anzeigen", IsChecked = original.Favorite, Margin = new(0, 6, 0, 6), ToolTip = "Den Kontakt im Favoritenfilter des Adressbuchs anzeigen." };
        fields.Children.Add(favorite);
        var photo = original.Photo;
        var image = new Image { Width = 62, Height = 62, Source = ContactPhotoAdapter.Display(photo) };
        var photoRow = new WrapPanel();
        photoRow.Children.Add(image);
        photoRow.Children.Add(ComposeUi.Button("Foto wählen …", "Eine lokale JPG- oder PNG-Datei prüfen und als kleines Bild ohne Metadaten speichern.", () =>
        {
            var dialog = new OpenFileDialog { Filter = "Kontaktbilder (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                photo = ContactPhotoAdapter.Normalize(ContactTransferFiles.ReadLocalFile(dialog.FileName, ContactPhotoRules.MaximumInput),
                    Path.GetExtension(dialog.FileName).ToLowerInvariant());
                image.Source = ContactPhotoAdapter.Display(photo);
                error.Text = "";
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
            { error.Text = "Das Bild konnte nicht übernommen werden. Prüfe Dateiformat, Größe und Leserechte."; }
        }));
        photoRow.Children.Add(ComposeUi.Button("Foto entfernen", "Das Foto aus diesem Kontakt entfernen, sobald du speicherst.", () => { photo = null; image.Source = null; }));
        fields.Children.Add(photoRow);
        var options = groups.Where(group => group.AccountId == original.AccountId).Select(group =>
            (group.Id, Control: new CheckBox { Content = group.Name, IsChecked = original.GroupIds.Contains(group.Id), Margin = new(0, 4, 0, 0),
                ToolTip = "Kontakt dieser Gruppe im gleichen Adressbuch zuordnen." })).ToArray();
        var groupPanel = new WrapPanel();
        foreach (var option in options) groupPanel.Children.Add(option.Control);
        if (options.Length > 0) fields.Children.Add(new Expander { Header = "Gruppen und Verteiler", Content = groupPanel, IsExpanded = true });
        var postal = new StackPanel();
        var addressFields = new List<(ComboBox Kind, TextBox Street, TextBox Code, TextBox City, TextBox Country, StackPanel Panel)>();
        foreach (var address in original.PostalAddresses) AddAddress(address);
        fields.Children.Add(new Expander { Header = "Postanschriften", Content = postal, IsExpanded = true });
        fields.Children.Add(ComposeUi.Button("Postanschrift hinzufügen", "Eine weitere private oder geschäftliche Postanschrift hinzufügen.", () => AddAddress(null)));
        var commit = ComposeUi.Button("Kontakt übernehmen", "Die bearbeiteten Daten prüfen und zur Speicherung übernehmen.", () =>
        {
            try
            {
                DateOnly? date = null;
                if (birthday.Text.Trim().Length != 0)
                {
                    if (!DateOnly.TryParseExact(birthday.Text.Trim(), "dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var value)) throw new InvalidDataException("Bitte gib den Geburtstag als TT.MM.JJJJ ein.");
                    date = value;
                }
                Result = AddressBookRules.Prepare(original with
                {
                    GivenName = given.Text.Trim(), Surname = surname.Text.Trim(), DisplayName = name.Text.Trim(), Title = title.Text.Trim(),
                    Company = company.Text.Trim(), Department = department.Text.Trim(), JobTitle = job.Text.Trim(),
                    Emails = emails.Text.Split(['\r', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    PreferredEmail = preferred.Text.Trim(), PrivatePhone = personalPhone.Text.Trim(), BusinessPhone = workPhone.Text.Trim(),
                    Mobile = mobile.Text.Trim(), Website = site.Text.Trim(), Birthday = date, Notes = notes.Text, Photo = photo,
                    Categories = categories.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray(),
                    Favorite = favorite.IsChecked == true, GroupIds = options.Where(option => option.Control.IsChecked == true).Select(option => option.Id).ToArray(),
                    PostalAddresses = addressFields.Select(address => new PostalContactAddress(address.Kind.SelectedIndex == 1 ? ContactAddressKind.Business : ContactAddressKind.Private,
                        address.Street.Text.Trim(), address.Code.Text.Trim(), address.City.Text.Trim(), address.Country.Text.Trim()))
                        .Where(address => address.ToString().Length != 0).ToArray(), Modified = DateTimeOffset.UtcNow
                });
                DialogResult = true;
            }
            catch (InvalidDataException ex) { error.Text = ex.Message; }
        }, primary: true);
        actions.Children.Add(commit);
        var cancel = ComposeUi.Button("Abbrechen", "Das Fenster schließen und die vorgenommenen Änderungen verwerfen.", () => DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);

        TextBox Field(string caption, string value, int max, bool multiline = false, Panel? panel = null)
        {
            var input = new TextBox { Text = value, MaxLength = max, Margin = new(0, 1, 0, 5), Padding = new(5, 3, 5, 3),
                AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap, MinHeight = multiline ? 52 : 25, ToolTip = caption };
            AutomationProperties.SetName(input, caption);
            panel ??= fields;
            panel.Children.Add(ComposeUi.Text(caption, 12, true));
            panel.Children.Add(input);
            return input;
        }

        void AddAddress(PostalContactAddress? address)
        {
            if (addressFields.Count >= 16) { error.Text = "Es sind höchstens 16 Postanschriften je Kontakt möglich."; return; }
            var part = new StackPanel { Margin = new(0, 5, 0, 5) };
            var kind = new ComboBox { ItemsSource = new[] { "Privat", "Geschäftlich" }, SelectedIndex = address?.Kind == ContactAddressKind.Business ? 1 : 0,
                ToolTip = "Art der Postanschrift auswählen." };
            AutomationProperties.SetName(kind, "Art der Postanschrift");
            part.Children.Add(kind);
            var row = (kind, Field("Straße und Hausnummer", address?.Street ?? "", 180, panel: part),
                Field("Postleitzahl", address?.PostalCode ?? "", 30, panel: part), Field("Ort", address?.City ?? "", 120, panel: part),
                Field("Land", address?.Country ?? "", 120, panel: part), part);
            addressFields.Add(row);
            part.Children.Add(ComposeUi.Button("Postanschrift entfernen", "Diese Postanschrift aus dem bearbeiteten Kontakt entfernen.", () =>
            { addressFields.Remove(row); postal.Children.Remove(part); }));
            postal.Children.Add(part);
        }
    }
}

