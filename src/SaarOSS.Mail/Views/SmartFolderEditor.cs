// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal sealed class SmartFolderEditor : Window
{
    private readonly TextBox _name = new() { MaxLength = 64 };
    private readonly TextBox _sender = new() { MaxLength = 160 }, _recipient = new() { MaxLength = 160 }, _subject = new() { MaxLength = 160 };
    private readonly ComboBox _read = new(), _folder = new() { IsEditable = true, IsTextSearchEnabled = false };
    private readonly DatePicker _from = new(), _to = new();
    private readonly CheckBox _flag = new() { Content = "Nur gekennzeichnete Nachrichten", ToolTip = "Nachrichten mit gesetzter Wichtigkeitskennzeichnung anzeigen." };
    private readonly CheckBox _attachments = new() { Content = "Nur Nachrichten mit Anhängen", ToolTip = "Filtert nach den Anhangsangaben der Übersicht." };
    private readonly CheckBox _all = new() { Content = "Alle Konten einbeziehen", ToolTip = "Verwendet alle in der Ansicht berücksichtigten aktiven Konten." };
    private readonly Dictionary<string, CheckBox> _accounts = new(StringComparer.Ordinal);
    private readonly TextBlock _error = ComposeUi.Text("", 13);
    public SmartFolderDefinition? Definition { get; private set; }
    public SmartCriteria? Filter { get; private set; }

    internal SmartFolderEditor(IReadOnlyList<AccountConfig> accounts, IEnumerable<string> folders, SmartFolderDefinition? existing = null,
        SmartCriteria? filter = null, bool searchOnly = false)
    {
        Title = searchOnly ? "Suche und Kontenfilter" : existing is null ? "Smart-Ordner erstellen" : "Smart-Ordner bearbeiten";
        Width = 620; Height = 670; MinWidth = 460; MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");

        var root = new DockPanel { Margin = new Thickness(15) };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Eingaben verwerfen.", () => DialogResult = false);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ComposeUi.Button(searchOnly ? "Lokal anwenden" : "Smart-Ordner speichern",
            searchOnly ? "Geladene Nachrichten filtern. Die Mailserver werden dafür nicht kontaktiert." : "Die virtuelle Ansicht im Profil speichern.",
            () => Save(existing?.Id ?? Guid.NewGuid(), searchOnly), primary: true));
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        DockPanel.SetDock(_error, Dock.Bottom); root.Children.Add(_error);
        var panel = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;

        var criterion = existing?.Criteria ?? filter ?? new();
        _name.Text = existing?.Name ?? "";
        panel.Children.Add(ComposeUi.Text(Title, 20, true));
        if (!searchOnly) panel.Children.Add(AccountEditorWindow.Field("Name", _name, "Anzeigename des virtuellen Ordners."));
        _sender.Text = criterion.Sender; _recipient.Text = criterion.Recipient; _subject.Text = criterion.Subject;
        panel.Children.Add(AccountEditorWindow.Field("Absender enthält", _sender, "Name oder Mailadresse des Absenders."));
        panel.Children.Add(AccountEditorWindow.Field("Empfänger enthält", _recipient, "Adresse aus An oder CC."));
        panel.Children.Add(AccountEditorWindow.Field("Betreff enthält", _subject, "Text aus der Betreffzeile."));
        _from.SelectedDate = criterion.FromDate?.ToDateTime(TimeOnly.MinValue); _to.SelectedDate = criterion.ToDate?.ToDateTime(TimeOnly.MinValue);
        panel.Children.Add(AccountEditorWindow.Field("Datum ab", _from, "Frühester Tag einschließlich. Leer lässt den Zeitraum offen."));
        panel.Children.Add(AccountEditorWindow.Field("Datum bis", _to, "Spätester Tag einschließlich. Leer lässt den Zeitraum offen."));
        _read.ItemsSource = new[] { "Beliebig", "Ungelesen", "Gelesen" }; _read.SelectedIndex = (int)criterion.Read;
        panel.Children.Add(AccountEditorWindow.Field("Lesestatus", _read, "Gelesene oder ungelesene Nachrichten filtern."));
        _folder.ItemsSource = new[] { "" }.Concat(folders.Where(path => path.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture));
        _folder.Text = criterion.FolderPath;
        panel.Children.Add(AccountEditorWindow.Field("Tatsächlicher Ordner", _folder, "Exakter Serverordnerpfad. Leer berücksichtigt die Ordner des gewählten Smart-Ordners."));
        _flag.IsChecked = criterion.Flagged; _attachments.IsChecked = criterion.Attachments;
        panel.Children.Add(_flag); panel.Children.Add(_attachments);
        panel.Children.Add(ComposeUi.Text("Konten", 15, true));
        _all.IsChecked = criterion.AccountIds is null;
        panel.Children.Add(_all);
        var choices = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        foreach (var account in accounts)
        {
            var choice = new CheckBox { Content = ComposeUi.Text($"{account.DisplayName} · {account.Email}" +
                (account.Paused ? " · Pausiert" : ""), 12), IsChecked = criterion.AccountIds?.Contains(account.Id) == true,
                ToolTip = "Dieses Konto in die Filterauswahl aufnehmen." };
            choices.Children.Add(choice);
            _accounts.Add(account.Id, choice);
        }
        foreach (var id in criterion.AccountIds ?? [])
        {
            if (_accounts.ContainsKey(id)) continue;
            var missing = new CheckBox { Content = "Nicht verfügbares Konto", IsChecked = true, ToolTip = "Diese Kontozuordnung ist derzeit nicht verfügbar." };
            choices.Children.Add(missing); _accounts.Add(id, missing);
        }
        choices.IsEnabled = _all.IsChecked != true;
        _all.Checked += (_, _) => choices.IsEnabled = false;
        _all.Unchecked += (_, _) => choices.IsEnabled = true;
        panel.Children.Add(choices);
    }

    private void Save(Guid id, bool searchOnly)
    {
        if (!ReadDate(_from, out var from) || !ReadDate(_to, out var to))
        {
            _error.Text = "Gib ein gültiges Datum ein, zum Beispiel 09.12.2026.";
            return;
        }
        var filter = new SmartCriteria
        {
            AccountIds = _all.IsChecked == true ? null : _accounts.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray(),
            Sender = _sender.Text.Trim(), Recipient = _recipient.Text.Trim(), Subject = _subject.Text.Trim(),
            FromDate = from, ToDate = to, Read = (SmartReadStatus)_read.SelectedIndex, Flagged = _flag.IsChecked == true,
            Attachments = _attachments.IsChecked == true, FolderPath = _folder.Text.Trim()
        };
        var definition = new SmartFolderDefinition(id, _name.Text.Trim(), filter);
        if (!filter.IsValid() || !searchOnly && !definition.IsValid())
        {
            _error.Text = "Prüfe Namen, Zeitraum, Konten und Filterwerte.";
            return;
        }
        Filter = filter; Definition = searchOnly ? null : definition;
        DialogResult = true;
    }

    private static bool ReadDate(DatePicker picker, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(picker.Text)) return true;
        if (!DateOnly.TryParse(picker.Text, System.Globalization.CultureInfo.GetCultureInfo("de-DE"), out var date)) return false;
        value = date;
        return true;
    }
}

