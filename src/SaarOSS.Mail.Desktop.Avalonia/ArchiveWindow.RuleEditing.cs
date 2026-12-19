// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private async Task<MailRule?> EditRuleAsync(Window owner, MailRule? existing, bool copy)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Nachrichtenregel bearbeiten", 800, 680);
        var notice = Text("", 12, "Attention", wrap: true);
        var name = new TextBox { Text = copy ? (existing?.Name ?? "") + " – Kopie" : existing?.Name ?? "", MaxLength = 90 };
        Configure(name, "Regelname", "Einen eindeutigen Namen vergeben.");
        var accountChoices = _liveAccounts.Select(account => new RuleChoice<string>(account.Id, account.DisplayName + " · " + account.Email)).ToArray();
        var selectedAccounts = new StackPanel { Spacing = 3 };
        var accounts = accountChoices.Select(item =>
        {
            var check = new CheckBox { Content = item.Label, IsChecked = existing?.Scope.Accounts.Contains(item.Value, StringComparer.Ordinal) == true };
            Configure(check, item.Label, "Dieses Konto in den Regelbereich einbeziehen. Ohne Auswahl gelten alle Konten.");
            selectedAccounts.Children.Add(check);
            return (Id: item.Value, Check: check);
        }).ToArray();
        var folder = new TextBox { Text = existing?.Scope.Folder ?? "", PlaceholderText = "Alle Ordner", MaxLength = 1024 };
        Configure(folder, "Tatsächlicher Ordnername", "Optional den genauen Ordnerpfad des Servers eingeben.");
        var onlyInbox = new CheckBox { Content = "Nur Posteingänge", IsChecked = existing?.Scope.InboxOnly == true };
        var includeSpam = new CheckBox { Content = "Spam und Papierkorb einschließen", IsChecked = existing?.Scope.IncludeSpamAndTrash == true };
        var all = new CheckBox { Content = "Alle Bedingungen müssen zutreffen", IsChecked = existing?.AllConditions != false };
        var automatic = new CheckBox { Content = "Automatisch ausschließlich lokale Hinweise anzeigen", IsChecked = !copy && existing?.Automatic == true };
        Configure(automatic, "Automatische lokale Hinweise", "Automatik darf keine Nachrichten oder Serverdaten verändern.");
        var conditions = new StackPanel { Spacing = 5 };
        var actions = new StackPanel { Spacing = 5 };
        var selectConditions = new List<Func<RuleCondition>>();
        var selectActions = new List<Func<RuleAction>>();

        void Condition(RuleCondition starting)
        {
            if (selectConditions.Count >= 20) return;
            var field = RuleOptions(Enum.GetValues<RuleField>(), RuleText.Field, starting.Field, "Bedingungsfeld");
            var comparisons = new ContentControl();
            var input = new TextBox { Text = starting.Value, MaxLength = 1024, PlaceholderText = "Vergleichswert" };
            var until = new TextBox { Text = starting.Until ?? "", MaxLength = 32, PlaceholderText = "Endwert bei „Von bis“" };
            Configure(input, "Vergleichswert", "Gewünschten Vergleichswert eingeben. Datum im Format JJJJ-MM-TT, Zahlen ohne Einheit.");
            Configure(until, "Endwert", "Bei einem Bereich die obere Grenze auswählen.");
            var values = new ContentControl { Content = input };
            ComboBox? choice = null;
            void Refresh(RuleComparison comparison, string value)
            {
                var kind = RuleValue<RuleField>(field);
                comparisons.Content = RuleOptions(MailRuleEngine.Comparisons(kind), RuleText.Comparison, comparison, "Vergleich");
                choice = kind switch
                {
                    RuleField.Signature => RuleOptions(Enum.GetNames<OpenPgpSignatureStatus>(), item => RuleText.Signature(Enum.Parse<OpenPgpSignatureStatus>(item)), value, "Signaturstatus"),
                    RuleField.SecurityStatus => RuleOptions(Enum.GetValues<PhishingStatus>().Where(item => item is not (PhishingStatus.NotChecked or PhishingStatus.Incomplete))
                        .Select(item => item.ToString()), item => new PhishingAssessment(Enum.Parse<PhishingStatus>(item), [], []).Label, value, "Lokaler Sicherheitsbefund"),
                    RuleField.Account when accountChoices.Length > 0 => RuleOptions(accountChoices.Select(item => item.Value), item => RuleAccountName(item), value, "Kontobedingung"),
                    RuleField.Read or RuleField.Flagged or RuleField.HasAttachment or RuleField.KnownContact or RuleField.OpenPgpEncrypted =>
                        RuleOptions(new[] { "ja", "nein" }, item => item == "ja" ? "Ja" : "Nein", value, "Erwarteter Zustand"),
                    _ => null
                };
                values.Content = choice is null ? input : choice;
                var selected = (ComboBox)comparisons.Content;
                void Update() => until.IsVisible = RuleValue<RuleComparison>(selected) == RuleComparison.Between;
                selected.SelectionChanged += (_, _) => Update();
                Update();
            }
            Refresh(starting.Comparison, starting.Value);
            field.SelectionChanged += (_, _) => Refresh(RuleComparison.Equal, "");
            RuleCondition Read()
            {
                var operation = RuleValue<RuleComparison>((ComboBox)comparisons.Content!);
                return new(RuleValue<RuleField>(field), operation, choice is null ? input.Text?.Trim() ?? "" : RuleValue<string>(choice),
                    operation == RuleComparison.Between ? until.Text?.Trim() ?? "" : null);
            }
            var section = new StackPanel { Spacing = 3, Children = { ComposeBar(field, comparisons), values, until } };
            var border = Panel(section);
            section.Children.Add(Button("Bedingung entfernen", "Nur diese Zeile aus der geöffneten Regel entfernen.", () =>
                Run(() => { selectConditions.Remove(Read); conditions.Children.Remove(border); })));
            selectConditions.Add(Read);
            conditions.Children.Add(border);
        }

        void ActionForm(RuleAction starting)
        {
            if (selectActions.Count >= 8) return;
            var kind = RuleOptions(Enum.GetValues<RuleActionKind>(), RuleText.Action, starting.Kind, "Vorgesehene Regelaktion");
            var target = new TextBox { Text = starting.Target ?? "", PlaceholderText = "Genauer serverseitiger Zielordner", MaxLength = 1024, IsVisible = starting.Kind == RuleActionKind.Move };
            Configure(target, "Zielordner der Regel", "Den unveränderten Serverordnerpfad eingeben. Er wird vor Änderungen geprüft.");
            kind.SelectionChanged += (_, _) => target.IsVisible = RuleValue<RuleActionKind>(kind) == RuleActionKind.Move;
            RuleAction Read()
            {
                var selected = RuleValue<RuleActionKind>(kind);
                return new(selected, selected == RuleActionKind.Move ? target.Text?.Trim() ?? "" : null);
            }
            var section = new StackPanel { Spacing = 3, Children = { kind, target } };
            var border = Panel(section);
            section.Children.Add(Button("Aktion entfernen", "Nur diese Aktion aus der geöffneten Regel entfernen.", () =>
                Run(() => { selectActions.Remove(Read); actions.Children.Remove(border); })));
            selectActions.Add(Read);
            actions.Children.Add(border);
        }

        foreach (var item in existing?.Conditions ?? [new(RuleField.Subject, RuleComparison.Contains, "")]) Condition(item);
        foreach (var item in existing?.Actions ?? [new(RuleActionKind.Notice)]) ActionForm(item);
        MailRule? result = null;
        var save = Button("Regel speichern", "Bedingungen und zulässige Aktionen prüfen und die Regel geschützt speichern.", () => Run(() =>
        {
            try
            {
                var hidden = existing?.Scope.Accounts.Where(id => accounts.All(item => item.Id != id)) ?? [];
                var scope = new RuleScope(accounts.Where(item => item.Check.IsChecked == true).Select(item => item.Id).Concat(hidden).ToArray(),
                    string.IsNullOrWhiteSpace(folder.Text) ? null : folder.Text.Trim(), onlyInbox.IsChecked == true, existing?.Scope.SmartFolder,
                    includeSpam.IsChecked == true);
                var next = new MailRule(copy || existing is null ? Guid.NewGuid() : existing.Id,
                    copy || existing is null ? 1 : existing.Revision + 1, name.Text?.Trim() ?? "", scope,
                    all.IsChecked == true, selectConditions.Select(read => read()).ToArray(), selectActions.Select(read => read()).ToArray(),
                    !copy && existing?.Enabled == true, automatic.IsChecked == true);
                MailRuleFormat.Validate(new(1, [next]));
                result = next;
                dialog.Close();
            }
            catch (InvalidDataException error) { notice.Text = error.Message; }
        }));
        save.Classes.Add("primary");
        var form = new StackPanel { Spacing = 7, Children =
        {
            name, Section("Betroffene Konten", selectedAccounts), folder, ComposeBar(onlyInbox, includeSpam),
            all, conditions, Button("Bedingung hinzufügen", "Eine zusätzliche verknüpfte Bedingung erfassen.", () =>
                Run(() => Condition(new(RuleField.Subject, RuleComparison.Contains, "")))),
            actions, Button("Aktion hinzufügen", "Eine weitere Aktion zur Regel hinzufügen.", () => Run(() => ActionForm(new(RuleActionKind.Notice)))), automatic
        } };
        dialog.Content = StackGrid("*,Auto,Auto", ComposeScroll(form), notice, Actions(Cancel(dialog), save));
        ((Control)dialog.Content).Margin = new Thickness(14);
        await dialog.ShowDialog(owner);
        return result;
    }

    private async Task ShowAutomaticRuleNoticesAsync()
    {
        try
        {
            var doc = await Task.Run(RulesStore.Load);
            if (!doc.Definitions.Rules.Any(rule => rule.Enabled && rule.Automatic) || _archive is not null || _closing || IsProgramLocked) return;
            var input = BuildRuleInputs(_rows.ToArray(), null);
            var folders = RuleFolders();
            var plan = await Task.Run(() => MailRuleEngine.Plan(doc, input, folders, DateTimeOffset.UtcNow, true, automatic: true));
            if (_closing || IsProgramLocked || _archive is not null) return;
            var notices = plan.Steps.Count(step => step.Key.Action == RuleActionKind.Notice);
            if (notices > 0) _activity.Text += $" · Regel-Zentrum: {notices:N0} lokale Hinweise zur geladenen Ansicht";
        }
        catch (Exception error) when (ComposeProblem(error)) { }
    }
}
