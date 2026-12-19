// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

internal enum RuleInputScope { Current, Checked, Visible, LoadedFolder, ConfirmedFolder, ConfirmedInboxes, LocalArchive }
internal sealed record RuleInput(RuleMessage[] Messages, IReadOnlyDictionary<string, MailboxFolder[]> Folders, bool Incomplete);

internal sealed class RuleCenterWindow : Window
{
    private readonly MailRuleStore _store;
    private readonly AccountConfig[] _accounts;
    private readonly SmartFolderDefinition[] _smart;
    private readonly string[] _paths, _groups;
    private readonly Func<RuleInputScope, CancellationToken, Task<RuleInput>> _capture;
    private readonly Func<RulePlan, HashSet<MessageIdentity>, RuleCenterWindow, CancellationToken, Task<int?>> _execute;
    private readonly Func<RuleLogEntry, CancellationToken, Task<RuleActionState>> _undo;
    private readonly ListBox _rules = new() { MinHeight = 125, MaxHeight = 240, DisplayMemberPath = "Label", ToolTip = "Eine Regel zur Bearbeitung oder Simulation auswählen." };
    private readonly ListBox _history = new() { MinHeight = 125, MaxHeight = 420, DisplayMemberPath = "Label", ToolTip = "Eine protokollierte Aktion mit Zeit, Konto und Zustand auswählen." };
    private readonly ListBox _preview = new() { MinHeight = 120, MaxHeight = 350, ToolTip = "Häkchen entfernen, um einzelne Nachrichten von der bestätigten Ausführung auszuschließen." };
    private readonly TextBlock _detail = ComposeUi.Text("", 13);
    private readonly TextBlock _status = ComposeUi.Text("", 12, true);
    private readonly TextBlock _summary = ComposeUi.Text("Noch keine Vorschau erstellt.", 13, true);
    private readonly TextBlock _conflicts = ComposeUi.Text("", 12);
    private readonly TabControl _tabs = new();
    private readonly ComboBox _scope;
    private readonly CheckBox _all = new() { Content = "Alle aktivierten Regeln in ihrer Reihenfolge prüfen", ToolTip = "Verwendet alle aktiven Regeln statt nur der ausgewählten Regel." };
    private readonly Button _cancel;
    private readonly Button _run;
    private RuleDocument _catalog = RuleDocument.Empty;
    private RulePlan? _plan;
    private Guid? _simulatedRule;
    private CancellationTokenSource? _work;
    private bool _changing;
    private readonly List<(Button Button, string Tip, Func<bool> Enabled, string Reason)> _gated = [];
    internal bool Changed { get; private set; }

    internal RuleCenterWindow(Window owner, MailRuleStore store, AccountConfig[] accounts, SmartFolderDefinition[] smartFolders,
        string[] paths, string[] groups, RuleInputScope scope,
        Func<RuleInputScope, CancellationToken, Task<RuleInput>> capture,
        Func<RulePlan, HashSet<MessageIdentity>, RuleCenterWindow, CancellationToken, Task<int?>> execute,
        Func<RuleLogEntry, CancellationToken, Task<RuleActionState>> undo)
    {
        Owner = owner; Icon = owner.Icon; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 1040; Height = 750; MinWidth = 630; MinHeight = 450; ShowInTaskbar = false;
        Title = "SaarOSS Regel-Zentrum"; Background = ComposeUi.Brush("Canvas");
        _store = store; _accounts = accounts; _smart = smartFolders; _paths = paths; _groups = groups;
        _capture = capture; _execute = execute; _undo = undo;
        _scope = RuleText.Pick(RuleText.Choices(Enum.GetValues<RuleInputScope>(), ScopeLabel), "Welche tatsächlich verfügbaren Nachrichten geprüft werden sollen.");
        _scope.SelectedValue = scope;

        var root = new DockPanel { Margin = new(17) };
        var heading = new StackPanel();
        heading.Children.Add(ComposeUi.Text("SaarOSS Regel-Zentrum", 23, true));
        heading.Children.Add(ComposeUi.Text("Nachrichten nach festen Kriterien prüfen. Schreibende Aktionen brauchen eine neue Vorschau und deine Bestätigung.", 13));
        DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
        var footer = new StackPanel();
        footer.Children.Add(_status);
        var footerActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _cancel = ComposeUi.Button("Vorgang abbrechen", "Laufende Regelprüfung oder Ausführung anhalten.", () => _work?.Cancel());
        _cancel.IsEnabled = false;
        footerActions.Children.Add(_cancel);
        footerActions.Children.Add(ComposeUi.Button("Schließen", "Zum vorherigen Fenster zurückkehren.", Close));
        footer.Children.Add(footerActions);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        _tabs.Margin = new(0, 9, 0, 6);
        _tabs.Items.Add(Tab("Regeln", RulesTab()));
        var simulation = Panel();
        simulation.Children.Add(ComposeUi.Field("Prüfbereich", _scope));
        simulation.Children.Add(_all);
        var actions = new WrapPanel();
        Command(actions, "Vorschau erstellen", "Ausgewählten Bestand prüfen, ohne Nachrichten zu verändern.", SimulateAsync, true);
        _run = Command(actions, "Bestätigte Treffer ausführen …", "Nur markierte Treffer nach zusätzlicher Bestätigung ausführen.", ExecuteAsync);
        ToolTipService.SetShowOnDisabled(_run, true);
        simulation.Children.Add(actions);
        simulation.Children.Add(_summary);
        simulation.Children.Add(_preview);
        simulation.Children.Add(new Expander { Header = "Geplante Ziele und Konflikte", Content = _conflicts,
            ToolTip = "Gruppierte Auswirkungen, Zielordner und unvollständige Prüfdaten einblenden." });
        _tabs.Items.Add(Tab("Simulation und Ausführung", simulation));
        _tabs.Items.Add(Tab("Protokoll und Rücknahme", HistoryTab()));
        root.Children.Add(_tabs);
        Content = root;
        _scope.SelectionChanged += (_, _) => InvalidatePlan();
        _all.Checked += (_, _) => InvalidatePlan();
        _all.Unchecked += (_, _) => InvalidatePlan();
        _rules.SelectionChanged += (_, _) => { if (!_changing) { InvalidatePlan(); UpdateRuleDetail(); } };
        _history.SelectionChanged += (_, _) => RefreshCommands();
        Loaded += async (_, _) => await RunAsync(async token => await ReloadAsync(null, token));
        Closing += (_, args) => { if (_work is not null) { args.Cancel = true; _work.Cancel(); } };
        InvalidatePlan();
    }

    private StackPanel RulesTab()
    {
        var panel = Panel();
        AutomationProperties.SetName(_rules, "Nachrichtenregeln und Reihenfolge");
        panel.Children.Add(_rules);
        panel.Children.Add(_detail);
        var row = new WrapPanel();
        panel.Children.Add(row);
        Command(row, "Neue Regel …", "Eine neue deaktivierte Regel anlegen.", token => EditAsync(null, token), true);
        Command(row, "Bearbeiten …", "Die ausgewählte Regel ändern. Sie wird danach erneut simuliert und aktiviert.", token => WithSelected(rule => EditAsync(rule, token)));
        Command(row, "Kopieren", "Eine deaktivierte Kopie mit eigener Kennung anlegen.", token => WithSelected(rule => SaveAsync(_catalog.Definitions.Rules.Append(
            rule with { Id = Guid.NewGuid(), Revision = 1, Name = NextName(rule.Name), Enabled = false, Automatic = false }).ToArray(), null, token)));
        Command(row, "Umbenennen …", "Den sichtbaren Namen der ausgewählten Regel ändern.", token => WithSelected(rule => RenameAsync(rule, token)));
        Command(row, "Aktivieren …", "Die Regel nach einer Vorschau für manuelle Regelläufe aktivieren.", token => WithSelected(rule => ActivateAsync(rule, false, token)));
        Command(row, "Lokale Automatik freigeben …", "Nur freie lokale Hinweise bei künftig neu festgestellten Nachrichten erlauben.", token => WithSelected(rule => ActivateAsync(rule, true, token)));
        Command(row, "Deaktivieren", "Die Regel aus der aktiven Reihenfolge und der lokalen Automatik ausschließen.", token => WithSelected(rule => ReplaceAsync(rule with { Enabled = false, Automatic = false, Revision = rule.Revision + 1 }, token)));
        Command(row, "Nach oben", "Die ausgewählte Regel früher prüfen.", token => ReorderAsync(-1, token));
        Command(row, "Nach unten", "Die ausgewählte Regel später prüfen.", token => ReorderAsync(1, token));
        Command(row, "Entfernen …", "Die ausgewählte Regel nach Bestätigung aus der Liste entfernen.", token => WithSelected(rule =>
            Confirm("Regel entfernen", $"„{rule.Name}“ aus der Regelliste entfernen? Frühere Protokolleinträge bleiben für ihre Aufbewahrungsfrist erhalten.")
                ? SaveAsync(_catalog.Definitions.Rules.Where(item => item.Id != rule.Id).ToArray(), null, token) : Task.CompletedTask));
        Command(row, "Simulation öffnen", "Zur Vorschau für die aktuelle Auswahl wechseln.", _ => { _tabs.SelectedIndex = 1; return Task.CompletedTask; });
        Command(row, "Regeln importieren …", "Eine Regeldatei prüfen, Konflikte ansehen und ausgewählte Regeln deaktiviert ergänzen.", ImportAsync);
        Command(row, "Regeln exportieren …", "Ausgewählte Regeldefinitionen ohne Protokoll und Freigaben als Datei speichern.", ExportAsync);
        foreach (var button in row.Children.OfType<Button>())
        {
            var title = button.Content as string;
            var requirement = title switch
            {
                "Bearbeiten …" or "Kopieren" or "Umbenennen …" or "Entfernen …" => ((Func<bool>)(() => Selected is not null), "Wähle zuerst eine Regel."),
                "Aktivieren …" => ((Func<bool>)(() => Selected is { Enabled: false }), "Wähle eine derzeit deaktivierte Regel."),
                "Lokale Automatik freigeben …" => ((Func<bool>)(() => Selected is { Automatic: false } rule && MailRuleEngine.AutomaticAllowed(rule)),
                    "Nur lokale Hinweise ohne Serveränderung und ohne Smart-Ordner sind für die Automatik zulässig."),
                "Deaktivieren" => ((Func<bool>)(() => Selected is { Enabled: true }), "Wähle zuerst eine aktive Regel."),
                "Nach oben" => ((Func<bool>)(() => _rules.SelectedIndex > 0), "Die Auswahl steht bereits oben oder fehlt."),
                "Nach unten" => ((Func<bool>)(() => _rules.SelectedIndex >= 0 && _rules.SelectedIndex < _rules.Items.Count - 1), "Die Auswahl steht bereits unten oder fehlt."),
                "Regeln exportieren …" => ((Func<bool>)(() => _rules.Items.Count > 0), "Derzeit sind keine Regeln zum Export vorhanden."),
                _ => default
            };
            if (requirement.Item1 is not null) Gate(button, requirement.Item1, requirement.Item2!);
        }
        return panel;
    }

    private StackPanel HistoryTab()
    {
        var panel = Panel();
        panel.Children.Add(ComposeUi.Text("Das Protokoll enthält Aktionen und Status. Nachrichtentexte, Betreff und Zugangsdaten werden hier nicht gespeichert.", 13));
        panel.Children.Add(_history);
        var commands = new WrapPanel();
        panel.Children.Add(commands);
        Gate(Command(commands, "Rückgängig machen …", "Eine bestätigte Kennzeichnungsänderung mit überprüfbarem Serverstand nach Bestätigung zurücknehmen.", UndoAsync),
            () => !OfflineNetwork.IsOffline && _history.SelectedItem is LogRow { Entry: { Status: RuleActionState.Confirmed, Undo: not null, UndoPending: false } },
            "Wähle online eine bestätigte Aktion mit Rücknahmebeleg.");
        Command(commands, "Protokollgrenzen …", "Aufbewahrungsdauer und maximale Anzahl der Einträge einstellen.", LimitsAsync);
        Command(commands, "Protokoll aktualisieren", "Aktuellen lokalen Datenstand erneut einlesen.", async token => await ReloadAsync(Selected?.Id, token));
        return panel;
    }

    private MailRule? Selected => (_rules.SelectedItem as RuleRow)?.Rule;

    private Task WithSelected(Func<MailRule, Task> action)
    {
        if (Selected is { } rule) return action(rule);
        _status.Text = "Wähle zuerst eine Regel aus.";
        return Task.CompletedTask;
    }

    private async Task ReloadAsync(Guid? selection, CancellationToken token)
    {
        var document = await Task.Run(_store.Load, token);
        _changing = true;
        try
        {
            _catalog = document;
            _rules.ItemsSource = document.Definitions.Rules.Select((rule, index) => new RuleRow(rule, $"{index + 1}.  {rule.Name} · " +
                (rule is { Enabled: true, Automatic: true } ? "Lokale Automatik" : rule.Enabled ? "Aktiv für manuelle Läufe" : "Deaktiviert"))).ToArray();
            _rules.SelectedItem = _rules.Items.Cast<RuleRow>().FirstOrDefault(item => item.Rule.Id == selection);
            if (_rules.SelectedIndex < 0 && _rules.Items.Count > 0) _rules.SelectedIndex = 0;
            _history.ItemsSource = document.History.OrderByDescending(item => item.Time).Select(item => new LogRow(item,
                $"{item.Time.ToLocalTime():g} · {item.RuleName} v{item.RuleRevision} · {AccountName(item.Key.Message.Mailbox.AccountId)} / {item.Key.Message.Mailbox.Path}" +
                (item.Target is { } target ? $" → {target}" : "") + $" · {RuleText.Action(item.Key.Action)} · 1 Nachricht · " +
                (item.UndoPending ? "Rücknahme ungeklärt" : RuleText.Status(item.Status)) +
                (item is { Undo: not null, UndoPending: false } ? " · Rücknahme verfügbar" : item.UndoOutcome is { } outcome ? " · Rücknahme: " + RuleText.Status(outcome) : ""))).ToArray();
            UpdateRuleDetail();
        }
        finally { _changing = false; }
    }

    private void UpdateRuleDetail()
    {
        _detail.Text = Selected is { } rule
            ? $"{rule.Conditions.Length} {(rule.Conditions.Length == 1 ? "Bedingung" : "Bedingungen")} · {string.Join(", ", rule.Actions.Select(action => RuleText.Action(action.Kind)))}" +
                (rule.Automatic && rule.Enabled ? " · Künftige Eingänge, ausschließlich lokale Hinweise." : "")
            : "Noch keine Regel ausgewählt. Neue Regeln sind zunächst deaktiviert.";
        RefreshCommands();
    }

    private void Gate(Button button, Func<bool> enabled, string reason)
    {
        ToolTipService.SetShowOnDisabled(button, true);
        _gated.Add((button, (string)button.ToolTip, enabled, reason));
    }

    private void RefreshCommands()
    {
        foreach (var (button, tip, enabled, reason) in _gated)
        {
            button.IsEnabled = enabled();
            button.ToolTip = button.IsEnabled ? tip : reason;
        }
    }

    private async Task SaveAsync(MailRule[] rules, Guid? selection, CancellationToken token, RuleDefinitions? settings = null)
    {
        var revision = _catalog.Revision;
        var proposed = (settings ?? _catalog.Definitions) with { Rules = rules };
        await Task.Run(() => _store.Edit(revision, proposed), token);
        Changed = true;
        InvalidatePlan();
        await ReloadAsync(selection, token);
        _status.Text = "Regelwerk geschützt gespeichert.";
    }

    private Task ReplaceAsync(MailRule change, CancellationToken token) =>
        SaveAsync(_catalog.Definitions.Rules.Select(item => item.Id == change.Id ? change : item).ToArray(), change.Id, token);

    private async Task EditAsync(MailRule? previous, CancellationToken token)
    {
        var editor = new RuleEditorWindow(this, previous, _accounts, _paths, _smart, _groups);
        if (editor.ShowDialog() != true || editor.Rule is not { } result) return;
        if (previous is null) await SaveAsync([.. _catalog.Definitions.Rules, result], result.Id, token);
        else await ReplaceAsync(result, token);
    }

    private async Task RenameAsync(MailRule rule, CancellationToken token)
    {
        var name = new TextBox { Text = rule.Name, MaxLength = 90, ToolTip = "Neuen eindeutigen Namen der Regel eingeben." };
        if (OpenPgpCenterWindow.Prompt(this, "Regel umbenennen", "Bedingungen und Aktionen bleiben erhalten.", "Umbenennen", ("Name", name)))
            await ReplaceAsync(rule with { Name = name.Text.Trim(), Revision = rule.Revision + 1 }, token);
    }

    private Task ReorderAsync(int delta, CancellationToken token) => WithSelected(rule =>
    {
        var input = (MailRule[])_catalog.Definitions.Rules.Clone();
        var index = Array.FindIndex(input, item => item.Id == rule.Id);
        if (index + delta < 0 || index + delta >= input.Length) return Task.CompletedTask;
        (input[index], input[index + delta]) = (input[index + delta], input[index]);
        return SaveAsync(input, rule.Id, token);
    });

    private async Task ActivateAsync(MailRule rule, bool automatic, CancellationToken token)
    {
        if (automatic && !MailRuleEngine.AutomaticAllowed(rule))
        { _status.Text = "Für diese Regel ist nur ein manueller Lauf erlaubt. Die Automatik verwendet ausschließlich lokale Hinweise in gewöhnlichen Ordnern."; return; }
        if (_plan is null || _simulatedRule != rule.Id || _plan.CatalogRevision != _catalog.Revision)
        {
            _all.IsChecked = false;
            _tabs.SelectedIndex = 1;
            await SimulateAsync(token);
            _status.Text = "Prüfe die Vorschau. Danach kannst du die ausgewählte Regel im Reiter „Regeln“ aktivieren.";
            return;
        }
        var detail = automatic ? "Künftig neu festgestellte Nachrichten erhalten bei einem Treffer einen lokalen Hinweis. Serveränderungen sind dabei gesperrt."
            : "Die Regel wird in die Reihenfolge manueller Läufe aufgenommen. Jeder Lauf braucht eine neue Bestätigung für die ausgewählten Nachrichten.";
        if (Confirm("Regel aktivieren", $"„{rule.Name}“ aktivieren?\n\n{detail}"))
            await ReplaceAsync(rule with { Enabled = true, Automatic = automatic, Revision = rule.Revision + 1 }, token);
    }

    private async Task SimulateAsync(CancellationToken token)
    {
        if (_scope.SelectedValue is not RuleInputScope mode) return;
        var selected = _all.IsChecked == true ? null : Selected;
        if (selected is null && _all.IsChecked != true) { _status.Text = "Wähle im ersten Reiter eine Regel aus."; return; }
        InvalidatePlan();
        var catalog = await Task.Run(_store.Load, token);
        if (catalog.Revision != _catalog.Revision) { await ReloadAsync(selected?.Id, token); throw new InvalidOperationException("Das Regelwerk wurde geändert. Starte die Vorschau erneut."); }
        var input = await _capture(mode, token);
        var plan = await Task.Run(() => MailRuleEngine.Plan(catalog, input.Messages, input.Folders, DateTimeOffset.UtcNow, input.Incomplete, selected?.Id, token: token), token);
        _plan = plan;
        _simulatedRule = selected?.Id;
        var grouped = plan.Steps.GroupBy(step => step.Key.Message).Select(group => new PreviewRow(group.Key, group.First().Subject,
            $"{group.First().Subject} · {AccountName(group.Key.Mailbox.AccountId)} / {group.Key.Mailbox.Path}\n" +
            string.Join(" · ", group.Select(step => RuleText.Action(step.Key.Action) + (step.Target is { } target ? " → " + target : ""))) +
            (group.First().Stale ? " · möglicherweise veraltet" : ""))).ToArray();
        _preview.ItemTemplate = PreviewTemplate();
        _preview.ItemsSource = grouped;
        _summary.Text = $"Geprüft: {plan.Examined:N0} · Treffer: {plan.Matched:N0} · Unvollständige Prüfdaten: {plan.Unknown:N0} · Außerhalb des Regelbereichs: {plan.OutsideScope:N0}.";
        _conflicts.Text = (plan.InputIncomplete ? "Die Vorschau umfasst nur den erfassten Teil des Bestands.\n" : "") +
            (plan.PlanLimited ? "Zu viele geplante Aktionen. Grenze die Auswahl vor einer Ausführung ein.\n" : "") +
            string.Join("\n", plan.Steps.GroupBy(step => (step.Key.Message.Mailbox.AccountId, step.Key.Message.Mailbox.Path, step.Target, step.Key.Action))
                .Take(100).Select(group => $"{AccountName(group.Key.AccountId)} / {group.Key.Path} · {RuleText.Action(group.Key.Action)} · {group.Count():N0}" +
                    (group.Key.Target is { } target ? " → " + target : "")).Concat(plan.Conflicts));
        UpdateRun();
    }

    private static DataTemplate PreviewTemplate()
    {
        var checkbox = new FrameworkElementFactory(typeof(CheckBox));
        checkbox.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(PreviewRow.Included)) { Mode = BindingMode.TwoWay });
        checkbox.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(PreviewRow.Caption)));
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(PreviewRow.Caption)));
        checkbox.AppendChild(label);
        return new DataTemplate { VisualTree = checkbox };
    }

    private async Task ExecuteAsync(CancellationToken token)
    {
        if (_plan is not { PlanLimited: false } plan) return;
        var included = _preview.Items.Cast<PreviewRow>().Where(item => item.Included).Select(item => item.Identity).ToHashSet();
        if (included.Count == 0) { _status.Text = "Wähle mindestens einen Treffer für die Ausführung aus."; return; }
        var count = await _execute(plan, included, this, token);
        if (count is null) return;
        InvalidatePlan();
        await ReloadAsync(Selected?.Id, token);
        _status.Text = $"{count:N0} Aktionen bestätigt. Den Ausgang jeder versuchten Aktion findest du im Protokoll.";
    }

    private async Task UndoAsync(CancellationToken token)
    {
        if (_history.SelectedItem is not LogRow { Entry: { Status: RuleActionState.Confirmed, Undo: not null, UndoPending: false } entry })
        { _status.Text = "Für diese Aktion ist keine zuverlässige Rücknahme verfügbar. Wähle eine bestätigte Kennzeichnungsänderung aus."; return; }
        if (OfflineNetwork.IsOffline) { _status.Text = "Eine Rücknahme erfordert einen aktuellen Serverabgleich. Schalte zuerst wieder online."; return; }
        if (!Confirm("Regelaktion zurücknehmen", $"{AccountName(entry.Key.Message.Mailbox.AccountId)} / {entry.Key.Message.Mailbox.Path}\n{RuleText.Action(entry.Key.Action)} für eine Nachricht zurücknehmen?")) return;
        var result = await _undo(entry, token);
        await ReloadAsync(Selected?.Id, token);
        _status.Text = "Rücknahme · " + RuleText.Status(result);
    }

    private async Task LimitsAsync(CancellationToken token)
    {
        var value = _catalog.Definitions;
        var days = new TextBox { Text = value.RetentionDays.ToString(), MaxLength = 3, ToolTip = "Aufbewahrung bestätigter Einträge in Tagen von 1 bis 365." };
        var entries = new TextBox { Text = value.JournalLimit.ToString(), MaxLength = 5, ToolTip = "Maximale Protokollmenge von 100 bis 10.000 Einträgen." };
        if (!OpenPgpCenterWindow.Prompt(this, "Grenzen des Regelprotokolls", "Ungeklärte Vorgänge bleiben geschützt erhalten.", "Speichern", ("Tage", days), ("Einträge", entries))) return;
        if (!int.TryParse(days.Text, out var retention) || !int.TryParse(entries.Text, out var limit)) throw new InvalidDataException("Gib zwei gültige Ganzzahlen ein.");
        await SaveAsync(value.Rules, Selected?.Id, token, value with { RetentionDays = retention, JournalLimit = limit });
    }

    private async Task ImportAsync(CancellationToken token)
    {
        var picker = new OpenFileDialog { Filter = TransferFilter, CheckFileExists = true, DereferenceLinks = false };
        if (picker.ShowDialog(this) != true) return;
        var loaded = await Task.Run(() => MailRuleFormat.ReadTransfer(picker.FileName), token);
        var possible = MailRuleFormat.Merge(_catalog.Definitions, loaded.Rules).Rules.Skip(_catalog.Definitions.Rules.Length).ToArray();
        if (possible.Length == 0) { _status.Text = "Alle angebotenen Regeln sind bereits vorhanden oder überschneiden sich mit vorhandenen Regeln."; return; }
        var selected = PickRules(possible, "Regelimport prüfen", $"{loaded.Rules.Length - possible.Length:N0} doppelte oder kollidierende Regeln werden übersprungen. Neue Regeln bleiben deaktiviert.");
        if (selected.Length == 0) return;
        var merged = MailRuleFormat.Merge(_catalog.Definitions, selected);
        await SaveAsync(merged.Rules, selected[0].Id, token);
    }

    private async Task ExportAsync(CancellationToken token)
    {
        var selected = PickRules(_catalog.Definitions.Rules, "Regeln für den Export auswählen",
            "Die Datei wird ohne Verschlüsselung gespeichert. Regelwerte können persönliche Adressen, Ordnernamen oder Suchbegriffe enthalten.");
        if (selected.Length == 0) return;
        var picker = new SaveFileDialog { Filter = TransferFilter, FileName = "SaarOSS-Regeln.saarrules", OverwritePrompt = false };
        if (picker.ShowDialog(this) != true) return;
        var export = _catalog.Definitions with { Rules = selected };
        await Task.Run(() => MailRuleFormat.Export(picker.FileName, export), token);
        _status.Text = $"{selected.Length:N0} Regeldefinitionen exportiert.";
    }

    private MailRule[] PickRules(MailRule[] items, string title, string guidance)
    {
        var dialog = ComposeUi.Dialog(this, title, 620, 490);
        var dock = new DockPanel { Margin = new(15) };
        var prompt = ComposeUi.Text(guidance, 13);
        DockPanel.SetDock(prompt, Dock.Top); dock.Children.Add(prompt);
        var bar = new WrapPanel();
        var cancel = ComposeUi.Button("Abbrechen", "Die Auswahl schließen und keine Datei ändern.", dialog.Close);
        cancel.IsCancel = cancel.IsDefault = true;
        bar.Children.Add(cancel);
        bar.Children.Add(ComposeUi.Button("Auswahl bestätigen", "Die gekennzeichneten Regeln übernehmen.", () => dialog.DialogResult = true));
        DockPanel.SetDock(bar, Dock.Bottom); dock.Children.Add(bar);
        var panel = new StackPanel();
        var inputs = items.Select(item => (item, Box: new CheckBox { Content = item.Name, ToolTip = "Diese Regel einbeziehen.", Margin = new(3) })).ToArray();
        foreach (var item in inputs) panel.Children.Add(item.Box);
        dock.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        dialog.Content = dock;
        return dialog.ShowDialog() == true ? inputs.Where(item => item.Box.IsChecked == true).Select(item => item.item).ToArray() : [];
    }

    private const string TransferFilter = "SaarOSS-Regeldatei (*.saarrules)|*.saarrules";
    private bool Confirm(string title, string message) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    private string AccountName(string id) => _accounts.FirstOrDefault(account => account.Id == id)?.DisplayName ?? "Entferntes Konto";
    private string NextName(string source)
    {
        var basis = source.Length > 75 ? source[..75] : source;
        for (var index = 1; ; index++)
        {
            var candidate = $"{basis} (Kopie {index})";
            if (_catalog.Definitions.Rules.All(rule => !rule.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase))) return candidate;
        }
    }

    private Button Command(Panel panel, string title, string tip, Func<CancellationToken, Task> action, bool primary = false)
    {
        var button = ComposeUi.Button(title, tip, primary: primary);
        button.Click += async (_, _) => await RunAsync(action);
        panel.Children.Add(button);
        return button;
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_work is not null) return;
        using var request = new CancellationTokenSource();
        _work = request;
        _tabs.IsEnabled = false; _cancel.IsEnabled = true;
        try { await operation(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _status.Text = "Vorgang abgebrochen. Bereits bestätigte Aktionen stehen im Protokoll."; }
        catch (Exception error) when (error is InvalidDataException or MailboxRequestException or MailboxChangedException) { _status.Text = error.Message; }
        catch (Exception error) { _status.Text = UserMessageFormatter.ToGerman(error); }
        finally { _work = null; _tabs.IsEnabled = true; _cancel.IsEnabled = false; }
    }

    private void InvalidatePlan()
    {
        _plan = null; _simulatedRule = null;
        _preview.ItemsSource = null;
        _summary.Text = "Noch keine passende Vorschau erstellt.";
        _conflicts.Text = "";
        if (_run is not null) UpdateRun();
    }

    private void UpdateRun()
    {
        _run.IsEnabled = _plan is { PlanLimited: false } plan && plan.Steps.Any(step => step.Key.Action == RuleActionKind.Notice ||
            !OfflineNetwork.IsOffline && !step.LocalOnly && !step.Stale);
        _run.ToolTip = _run.IsEnabled ? "Die markierten Treffer vor dem Ausführen ausdrücklich bestätigen." :
            "Erstelle eine ausführbare Vorschau. Serveränderungen sind bei lokalen Kopien und im Offline-Modus gesperrt.";
    }

    private static StackPanel Panel() => new() { Margin = new(9) };
    private static TabItem Tab(string name, Panel content) => new() { Header = name, Content = new ScrollViewer
    { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
    private static string ScopeLabel(RuleInputScope value) => value switch
    {
        RuleInputScope.Current => "Geöffnete oder angeklickte Nachricht", RuleInputScope.Checked => "Ausdrücklich ausgewählte Nachrichten",
        RuleInputScope.Visible => "Sichtbare, geladene Nachrichten", RuleInputScope.LoadedFolder => "Geladener Bestand des geöffneten Ordners",
        RuleInputScope.ConfirmedFolder => "Bestätigten Gesamtbestand dieses Ordners abrufen",
        RuleInputScope.ConfirmedInboxes => "Bestätigte Posteingänge aktiver Konten abrufen", _ => "Geschützte lokale Kopien"
    };

    private sealed record RuleRow(MailRule Rule, string Label);
    private sealed record LogRow(RuleLogEntry Entry, string Label);
    private sealed record PreviewRow(MessageIdentity Identity, string Subject, string Caption) { public bool Included { get; set; } = true; }
}
