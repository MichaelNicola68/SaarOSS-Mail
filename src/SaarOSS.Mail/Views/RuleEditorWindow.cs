// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal static class RuleText
{
    internal static string Field(RuleField field) => field switch
    {
        RuleField.Sender => "Absenderadresse", RuleField.SenderDomain => "Absenderdomain", RuleField.Recipient => "Empfängeradresse",
        RuleField.Subject => "Betreff", RuleField.Body => "Sicher verfügbarer Nurtext", RuleField.Date => "Nachrichtendatum (UTC)",
        RuleField.AgeDays => "Nachrichtenalter in Tagen", RuleField.Size => "Nachrichtengröße in Byte", RuleField.Read => "Gelesen",
        RuleField.Flagged => "Gekennzeichnet", RuleField.HasAttachment => "Anhang vorhanden", RuleField.AttachmentName => "Anhangsname",
        RuleField.AttachmentType => "Gemeldeter Anhangstyp", RuleField.Account => "Konto", RuleField.Folder => "Tatsächlicher Ordner",
        RuleField.KnownContact => "Bekannter Kontakt", RuleField.ContactGroup => "Kontaktgruppe", RuleField.OpenPgpEncrypted => "PGP/MIME-verschlüsselt",
        RuleField.Signature => "OpenPGP-Signaturstatus", _ => "Lokaler Phishing-Befund"
    };

    internal static string Comparison(RuleComparison value) => value switch
    {
        RuleComparison.Contains => "Enthält", RuleComparison.NotContains => "Enthält nicht", RuleComparison.Equal => "Ist gleich",
        RuleComparison.NotEqual => "Ist nicht gleich", RuleComparison.StartsWith => "Beginnt mit", RuleComparison.EndsWith => "Endet mit",
        RuleComparison.Greater => "Größer als", RuleComparison.Less => "Kleiner als", _ => "Von bis einschließlich"
    };

    internal static string Action(RuleActionKind value) => value switch
    {
        RuleActionKind.Read => "Als gelesen markieren", RuleActionKind.Unread => "Als ungelesen markieren", RuleActionKind.Flag => "Kennzeichnen",
        RuleActionKind.Unflag => "Kennzeichnung entfernen", RuleActionKind.Move => "In einen anderen Ordner verschieben", RuleActionKind.Archive => "Archivieren",
        RuleActionKind.Notice => "Lokalen Sicherheitshinweis anzeigen", RuleActionKind.Stop => "Weitere Regeln für diese Nachricht beenden",
        RuleActionKind.Spam => "In den Spamordner verschieben", _ => "In den Papierkorb verschieben"
    };

    internal static string Status(RuleActionState value) => value switch
    {
        RuleActionState.Pending => "Begonnen · Ausgang ungeklärt", RuleActionState.Confirmed => "Bestätigt", RuleActionState.Conflict => "Konflikt",
        RuleActionState.Uncertain => "Serverantwort unklar", RuleActionState.Failed => "Fehlgeschlagen", RuleActionState.Cancelled => "Abgebrochen", _ => "Rückgängig gemacht"
    };

    internal static string Signature(OpenPgpSignatureStatus status) => status switch
    {
        OpenPgpSignatureStatus.None => "Keine Signatur", OpenPgpSignatureStatus.UnknownKey => "Schlüssel unbekannt",
        OpenPgpSignatureStatus.Unconfirmed => "Identität unbestätigt", OpenPgpSignatureStatus.Confirmed => "Signatur und Zuordnung bestätigt",
        OpenPgpSignatureStatus.Invalid => "Signatur ungültig", OpenPgpSignatureStatus.Expired => "Schlüssel abgelaufen",
        OpenPgpSignatureStatus.Revoked => "Schlüssel widerrufen", _ => "Nicht unterstützt"
    };

    internal static Choice<T>[] Choices<T>(IEnumerable<T> values, Func<T, string> label) => values.Select(value => new Choice<T>(value, label(value))).ToArray();
    internal sealed record Choice<T>(T Value, string Label);

    internal static ComboBox Pick<T>(IEnumerable<Choice<T>> items, string tip) => new()
    { ItemsSource = items.ToArray(), DisplayMemberPath = "Label", SelectedValuePath = "Value", SelectedIndex = 0, ToolTip = tip, MinWidth = 140 };
}

internal sealed class RuleEditorWindow : Window
{
    private readonly TextBox _name = new() { MaxLength = 90, ToolTip = "Eindeutiger Name der Regel." };
    private readonly ListBox _accounts = new() { SelectionMode = SelectionMode.Multiple, MaxHeight = 120, DisplayMemberPath = "Label",
        ToolTip = "Keine Auswahl gilt für alle aktiven Konten. Klicke, um einzelne Konten ein- oder auszuschließen." };
    private readonly ComboBox _source;
    private readonly ComboBox _smart;
    private readonly CheckBox _inbox = new() { Content = "Nur bestätigte Posteingänge", ToolTip = "Ausschließlich als Posteingang bestätigte Ordner prüfen." };
    private readonly CheckBox _special = new() { Content = "Spam und Papierkorb in manuelle Prüfung einbeziehen", ToolTip = "Diese Ordner bewusst in den manuellen Regelbereich aufnehmen." };
    private readonly ComboBox _join = RuleText.Pick(RuleText.Choices(new[] { true, false }, all => all ? "Alle Bedingungen (UND)" : "Mindestens eine Bedingung (ODER)"),
        "Festlegen, wie mehrere Bedingungen verbunden werden.");
    private readonly ListBox _conditions = new() { MinHeight = 55, MaxHeight = 145, ToolTip = "Bedingung auswählen, um sie zu bearbeiten oder zu entfernen." };
    private readonly ListBox _actions = new() { MinHeight = 55, MaxHeight = 145, ToolTip = "Aktion auswählen, um sie zu bearbeiten, zu verschieben oder zu entfernen." };
    private readonly List<RuleCondition> _conditionItems = [];
    private readonly List<RuleAction> _actionItems = [];
    private readonly TextBlock _error = ComposeUi.Text("", 12, true);
    private readonly MailRule? _previous;
    private readonly AccountConfig[] _knownAccounts;
    private readonly string[] _knownPaths;
    private readonly string[] _groupNames;
    internal MailRule? Rule { get; private set; }

    internal RuleEditorWindow(Window owner, MailRule? previous, AccountConfig[] accounts, string[] paths, SmartFolderDefinition[] smartFolders, string[] groups)
    {
        Owner = owner; Icon = owner.Icon; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 775; Height = 735; MinWidth = 570; MinHeight = 420; ShowInTaskbar = false;
        Background = ComposeUi.Brush("Canvas");
        Title = previous is null ? "Nachrichtenregel erstellen" : "Nachrichtenregel bearbeiten";
        _previous = previous;
        _knownAccounts = accounts;
        _knownPaths = paths;
        _groupNames = groups;
        var choices = accounts.Select(account => new RuleText.Choice<string>(account.Id, account.DisplayName +
            (account.Paused ? " (pausiert)" : ""))).Concat((previous?.Scope.Accounts ?? []).Where(id => !accounts.Any(account => account.Id == id))
            .Select(id => new RuleText.Choice<string>(id, "Nicht verfügbares Konto (bestehende Zuordnung)"))).ToArray();
        _accounts.ItemsSource = choices;
        foreach (var choice in choices.Where(choice => previous?.Scope.Accounts.Contains(choice.Value) == true)) _accounts.SelectedItems.Add(choice);
        _source = new ComboBox { IsEditable = true, ItemsSource = paths, ToolTip = "Optionalen tatsächlichen Serverordner auswählen oder exakt eingeben. Leer gilt für alle zulässigen Ordner." };
        var savedSmart = smartFolders.Select(item => new RuleText.Choice<Guid?>(item.Id, item.Name)).ToList();
        if (previous?.Scope.SmartFolder is { } oldSmart && savedSmart.All(item => item.Value != oldSmart))
            savedSmart.Add(new(oldSmart, "Nicht verfügbarer Smart-Ordner"));
        _smart = RuleText.Pick(new[] { new RuleText.Choice<Guid?>(null, "Kein Smart-Ordner") }.Concat(savedSmart), "Optional eine virtuelle Ansicht als Auswahlbereich festlegen.");

        var shell = new DockPanel { Margin = new(16) };
        var footer = new StackPanel();
        footer.Children.Add(_error);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Die Änderungen verwerfen.", Close);
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(ComposeUi.Button("Regel speichern", "Als deaktivierte Regel speichern. Die Aktivierung erfolgt im Regel-Zentrum.", Save, primary: true));
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom); shell.Children.Add(footer);
        var body = new StackPanel();
        body.Children.Add(ComposeUi.Text(Title, 21, true));
        body.Children.Add(ComposeUi.Field("Name", _name));
        body.Children.Add(ComposeUi.Field("Konten", _accounts));
        body.Children.Add(ComposeUi.Field("Quellordner", _source));
        body.Children.Add(ComposeUi.Field("Virtueller Auswahlbereich", _smart));
        body.Children.Add(_inbox); body.Children.Add(_special);
        body.Children.Add(ComposeUi.Field("Verknüpfung", _join));
        AddList(body, "Bedingungen", _conditions, () => EditCondition(false), () => EditCondition(true), index => _conditionItems.RemoveAt(index));
        AddList(body, "Aktionen", _actions, () => EditAction(false), () => EditAction(true), index => _actionItems.RemoveAt(index));
        var order = new WrapPanel();
        order.Children.Add(ComposeUi.Button("Aktion nach oben", "Die ausgewählte Aktion nach vorn verschieben.", () => MoveAction(-1)));
        order.Children.Add(ComposeUi.Button("Aktion nach unten", "Die ausgewählte Aktion nach hinten verschieben.", () => MoveAction(1)));
        body.Children.Add(order);
        shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = shell;
        if (previous is not null)
        {
            _name.Text = previous.Name;
            _source.Text = previous.Scope.Folder ?? "";
            _smart.SelectedValue = previous.Scope.SmartFolder;
            _inbox.IsChecked = previous.Scope.InboxOnly;
            _special.IsChecked = previous.Scope.IncludeSpamAndTrash;
            _join.SelectedValue = previous.AllConditions;
            _conditionItems.AddRange(previous.Conditions);
            _actionItems.AddRange(previous.Actions);
        }
        Refresh();
        Loaded += (_, _) => _name.Focus();
    }

    private void AddList(Panel body, string title, ListBox list, Action add, Action edit, Action<int> remove)
    {
        AutomationProperties.SetName(list, title);
        body.Children.Add(ComposeUi.Text(title, 14, true));
        body.Children.Add(list);
        var row = new WrapPanel();
        row.Children.Add(ComposeUi.Button(title == "Bedingungen" ? "Bedingung hinzufügen …" : "Aktion hinzufügen …", "Einen Eintrag hinzufügen.", add));
        row.Children.Add(ComposeUi.Button("Auswahl bearbeiten …", "Den ausgewählten Eintrag ändern.", edit));
        row.Children.Add(ComposeUi.Button("Auswahl entfernen", "Den ausgewählten Eintrag aus der Regel entfernen.", () =>
        { if (list.SelectedIndex >= 0) { remove(list.SelectedIndex); Refresh(); } }));
        body.Children.Add(row);
    }

    private void EditCondition(bool edit)
    {
        var index = edit ? _conditions.SelectedIndex : -1;
        if (edit && index < 0 || !edit && _conditionItems.Count >= 20) return;
        var previous = edit ? _conditionItems[index] : null;
        var fields = RuleText.Pick(RuleText.Choices(Enum.GetValues<RuleField>(), RuleText.Field), "Nachrichteneigenschaft auswählen.");
        var operators = new ComboBox { DisplayMemberPath = "Label", SelectedValuePath = "Value", ToolTip = "Vergleichsart für dieses Feld auswählen." };
        var values = new ComboBox { IsEditable = true, DisplayMemberPath = "Label", SelectedValuePath = "Value", ToolTip = "Suchwert oder verfügbaren Status wählen." };
        var until = new TextBox { MaxLength = 32, ToolTip = "Inklusiven Endwert für einen Bereich eingeben." };
        var guidance = ComposeUi.Text("", 12);
        fields.SelectionChanged += (_, _) => Fill();
        operators.SelectionChanged += (_, _) => until.IsEnabled = Equals(operators.SelectedValue, RuleComparison.Between);
        fields.SelectedValue = previous?.Field ?? RuleField.Subject;
        Fill();
        if (previous is not null)
        {
            operators.SelectedValue = previous.Comparison;
            if (values.IsEditable) values.Text = previous.Value; else values.SelectedValue = previous.Value;
            until.Text = previous.Until ?? "";
        }
        if (!Prompt("Bedingung für Nachrichtenregel", ("Eigenschaft", fields), ("Vergleich", operators), ("Wert", values), ("Bis einschließlich", until), ("Eingabehilfe", guidance))) return;
        if (fields.SelectedValue is not RuleField field || operators.SelectedValue is not RuleComparison comparison) return;
        var condition = new RuleCondition(field, comparison, values.IsEditable ? values.Text.Trim() : (string)(values.SelectedValue ?? ""),
            comparison == RuleComparison.Between ? until.Text.Trim() : null);
        if (edit) _conditionItems[index] = condition; else _conditionItems.Add(condition);
        Refresh();

        void Fill()
        {
            if (fields.SelectedValue is not RuleField field) return;
            operators.ItemsSource = RuleText.Choices(MailRuleEngine.Comparisons(field), RuleText.Comparison);
            operators.SelectedIndex = 0;
            var fixedChoices = field switch
            {
                RuleField.Read or RuleField.Flagged or RuleField.HasAttachment or RuleField.KnownContact or RuleField.OpenPgpEncrypted =>
                    new RuleText.Choice<string>[] { new("ja", "Ja"), new("nein", "Nein") },
                RuleField.Signature => Enum.GetValues<OpenPgpSignatureStatus>().Select(item => new RuleText.Choice<string>(item.ToString(), RuleText.Signature(item))).ToArray(),
                RuleField.SecurityStatus => Enum.GetValues<PhishingStatus>().Where(item => item is not (PhishingStatus.NotChecked or PhishingStatus.Incomplete))
                    .Select(item => new RuleText.Choice<string>(item.ToString(), new PhishingAssessment(item, [], []).Label)).ToArray(),
                RuleField.Account => _knownAccounts.Select(item => new RuleText.Choice<string>(item.Id, item.DisplayName)).ToArray(),
                _ => null
            };
            values.IsEditable = fixedChoices is null;
            values.ItemsSource = fixedChoices ?? (field == RuleField.Folder ? _knownPaths : field == RuleField.ContactGroup ? _groupNames : [])
                .Select(value => new RuleText.Choice<string>(value, value)).ToArray();
            values.SelectedIndex = fixedChoices is null ? -1 : 0;
            guidance.Text = field switch
            {
                RuleField.Date => "Datum in UTC im Format JJJJ-MM-TT, zum Beispiel 2026-12-10.",
                RuleField.Size or RuleField.AgeDays => "Eine nicht negative Ganzzahl eingeben.",
                RuleField.Body or RuleField.SecurityStatus or RuleField.Signature => "Nur tatsächlich verfügbare lokale Prüfdaten werden verglichen.",
                _ => "Fehlende Angaben gelten als unbekannt."
            };
        }
    }

    private void EditAction(bool edit)
    {
        var index = edit ? _actions.SelectedIndex : -1;
        if (edit && index < 0 || !edit && _actionItems.Count >= 8) return;
        var previous = edit ? _actionItems[index] : null;
        var kind = RuleText.Pick(RuleText.Choices(Enum.GetValues<RuleActionKind>(), RuleText.Action), "Gewünschte Regelaktion auswählen.");
        kind.SelectedValue = previous?.Kind ?? RuleActionKind.Notice;
        var target = new ComboBox { IsEditable = true, ItemsSource = _knownPaths, Text = previous?.Target ?? "",
            IsEnabled = Equals(kind.SelectedValue, RuleActionKind.Move), ToolTip = "Exakten Zielordner innerhalb desselben Kontos wählen." };
        kind.SelectionChanged += (_, _) => target.IsEnabled = Equals(kind.SelectedValue, RuleActionKind.Move);
        if (!Prompt("Aktion für Nachrichtenregel", ("Aktion", kind), ("Zielordner", target))) return;
        if (kind.SelectedValue is not RuleActionKind selected) return;
        var value = new RuleAction(selected, selected == RuleActionKind.Move ? target.Text.Trim() : null);
        if (edit) _actionItems[index] = value; else _actionItems.Add(value);
        Refresh();
    }

    private bool Prompt(string title, params (string Label, FrameworkElement Element)[] fields)
    {
        var dialog = ComposeUi.Dialog(this, title, 590, Math.Max(255, 110 + fields.Length * 57));
        var panel = new StackPanel { Margin = new(14) };
        foreach (var (label, element) in fields) panel.Children.Add(element is Control control ? ComposeUi.Field(label, control) : element);
        panel.Children.Add(ComposeUi.Button("Übernehmen", "Die gewählten Angaben in den Regeleditor übernehmen.", () => dialog.DialogResult = true));
        var cancel = ComposeUi.Button("Abbrechen", "Den Eintrag unverändert lassen.", dialog.Close);
        cancel.IsCancel = true;
        panel.Children.Add(cancel);
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return dialog.ShowDialog() == true;
    }

    private void MoveAction(int delta)
    {
        var index = _actions.SelectedIndex;
        if (index < 0 || index + delta < 0 || index + delta >= _actionItems.Count) return;
        (_actionItems[index], _actionItems[index + delta]) = (_actionItems[index + delta], _actionItems[index]);
        Refresh(); _actions.SelectedIndex = index + delta;
    }

    private void Refresh()
    {
        _conditions.ItemsSource = _conditionItems.Select(item => $"{RuleText.Field(item.Field)} · {RuleText.Comparison(item.Comparison)} · {ValueLabel(item)}" +
            (item.Until is { } until ? " – " + until : "")).ToArray();
        _actions.ItemsSource = _actionItems.Select(item => RuleText.Action(item.Kind) + (item.Target is { } target ? " · " + target : "")).ToArray();
    }

    private string ValueLabel(RuleCondition value) => value.Field switch
    {
        RuleField.Signature when Enum.TryParse<OpenPgpSignatureStatus>(value.Value, out var signature) => RuleText.Signature(signature),
        RuleField.SecurityStatus when Enum.TryParse<PhishingStatus>(value.Value, out var status) => new PhishingAssessment(status, [], []).Label,
        RuleField.Account => _knownAccounts.FirstOrDefault(item => item.Id == value.Value)?.DisplayName ?? "Nicht verfügbares Konto",
        _ => value.Value
    };

    private void Save()
    {
        try
        {
            var result = new MailRule(_previous?.Id ?? Guid.NewGuid(), checked((_previous?.Revision ?? 0) + 1), _name.Text.Trim(),
                new(_accounts.SelectedItems.Cast<RuleText.Choice<string>>().Select(choice => choice.Value).ToArray(),
                    _source.Text is { Length: > 0 } source ? source : null, _inbox.IsChecked == true, _smart.SelectedValue as Guid?, _special.IsChecked == true),
                Equals(_join.SelectedValue, true), _conditionItems.ToArray(), _actionItems.ToArray());
            MailRuleFormat.Validate(new(1, [result]));
            Rule = result;
            DialogResult = true;
        }
        catch (InvalidDataException error) { _error.Text = error.Message; }
    }
}
