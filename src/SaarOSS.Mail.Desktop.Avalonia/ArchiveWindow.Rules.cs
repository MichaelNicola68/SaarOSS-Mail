// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private static readonly FilePickerFileType RulesFiles = new("SaarOSS-Regeldefinitionen") { Patterns = ["*.saarrules"] };
    private MailRuleStore RulesStore => new(Path.Combine(_profile.Data, "regeln"), ComposeProtection.ForRules(_profile));
    private sealed record RuleChoice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static ComboBox RuleOptions<T>(IEnumerable<T> values, Func<T, string> label, T selected, string title)
    {
        var choices = values.Select(value => new RuleChoice<T>(value, label(value))).ToArray();
        var box = new ComboBox { ItemsSource = choices, SelectedIndex = Math.Max(0, Array.FindIndex(choices,
            item => EqualityComparer<T>.Default.Equals(item.Value, selected))) };
        Configure(box, title, "Passenden Eintrag auswählen.");
        return box;
    }

    private static T RuleValue<T>(ComboBox box) => (box.SelectedItem is RuleChoice<T> item)
        ? item.Value : throw new InvalidDataException("Wähle einen gültigen Eintrag.");

    private async Task ShowRulesAsync()
    {
        var dialog = ComposeDialog("SaarOSS Mail · Regel-Zentrum", 920, 680);
        var rules = RulesStore;
        var list = new ListBox();
        Configure(list, "Gespeicherte Nachrichtenregeln", "Regel in der gespeicherten Reihenfolge auswählen.");
        var note = Text("", 12, "Info", wrap: true);
        var doc = RuleDocument.Empty;
        var busy = false;
        Action refreshActions = () => { };
        var buttons = new List<Button>();
        MailRule? Selected() => list.SelectedIndex >= 0 && list.SelectedIndex < doc.Definitions.Rules.Length
            ? doc.Definitions.Rules[list.SelectedIndex] : null;
        async Task ReloadAsync()
        {
            var old = Selected()?.Id;
            doc = await Task.Run(rules.Load);
            list.ItemsSource = doc.Definitions.Rules.Select(rule => $"{(rule.Enabled ? "Aktiv" : "Aus")} · {rule.Name}" +
                (rule.Automatic ? " · Lokaler Hinweis" : "")).ToArray();
            list.SelectedIndex = doc.Definitions.Rules.Length == 0 ? -1 : Math.Max(0, Array.FindIndex(doc.Definitions.Rules, rule => rule.Id == old));
        }
        Button Command(string title, string tip, Func<MailRule?, Task> work)
        {
            var button = Button(title, tip, async () =>
            {
                if (busy) return;
                busy = true;
                foreach (var item in buttons) item.IsEnabled = false;
                try { await work(Selected()); await ReloadAsync(); }
                catch (Exception error) when (ComposeProblem(error)) { note.Text = UserMessageFormatter.ToGerman(error); }
                finally { busy = false; foreach (var item in buttons) item.IsEnabled = true; refreshActions(); }
            });
            buttons.Add(button);
            return button;
        }
        void Change(RuleDefinitions definitions) => doc = rules.Edit(doc.Revision, definitions);
        async Task EditAsync(MailRule? present, bool copy)
        {
            var edited = await EditRuleAsync(dialog, present, copy);
            if (edited is null) return;
            var current = doc.Definitions.Rules;
            Change(doc.Definitions with { Rules = present is null || copy ? [.. current, edited] :
                current.Select(rule => rule.Id == present.Id ? edited : rule).ToArray() });
        }
        var add = Command("Neue Regel …", "Eine deaktivierte neue Regel anlegen.", _ => EditAsync(null, false));
        var edit = Command("Bearbeiten und umbenennen …", "Bedingungen, Aktionen und Namen der markierten Regel ändern.", item => item is null ? Task.CompletedTask : EditAsync(item, false));
        var copy = Command("Kopieren …", "Eine getrennte, deaktivierte Kopie anlegen.", item => item is null ? Task.CompletedTask : EditAsync(item, true));
        var toggle = Command("Aktivieren oder deaktivieren", "Nur die ausgewählte Regel umschalten.", item => Run(() =>
        {
            if (item is not null) Change(doc.Definitions with
                { Rules = doc.Definitions.Rules.Select(rule => rule.Id == item.Id ? rule with { Enabled = !rule.Enabled, Revision = rule.Revision + 1 } : rule).ToArray() });
        }));
        var remove = Command("Regel entfernen …", "Die markierte lokale Regel nach Bestätigung entfernen.", async item =>
        {
            if (item is not null && await ComposeConfirmAsync(dialog, "Regel entfernen", item.Name, "Regel entfernen"))
                Change(doc.Definitions with { Rules = doc.Definitions.Rules.Where(rule => rule.Id != item.Id).ToArray() });
        });
        Task Shift(int offset) => Run(() =>
        {
            var from = list.SelectedIndex;
            var to = from + offset;
            if (from < 0 || to < 0 || to >= doc.Definitions.Rules.Length) return;
            var ordered = doc.Definitions.Rules.ToArray();
            (ordered[from], ordered[to]) = (ordered[to], ordered[from]);
            Change(doc.Definitions with { Rules = ordered });
            list.ItemsSource = ordered.Select(rule => rule.Name).ToArray();
            list.SelectedIndex = to;
        });
        var up = Command("Nach oben", "Die markierte Regel in der Auswertungsreihenfolge nach oben verschieben.", _ => Shift(-1));
        var down = Command("Nach unten", "Die markierte Regel in der Auswertungsreihenfolge nach unten verschieben.", _ => Shift(1));
        var import = Command("Importieren …", "Lokale Regeldefinitionen prüfen und ausschließlich deaktiviert ergänzen.", async _ =>
        {
            if (await PickContactPathAsync(dialog, "Regeldatei wählen", RulesFiles) is not { } path) return;
            var incoming = await Task.Run(() => MailRuleFormat.ReadTransfer(ContactTransferFiles.CheckedLocalPath(path)));
            var merged = MailRuleFormat.Merge(doc.Definitions, incoming.Rules);
            var count = merged.Rules.Length - doc.Definitions.Rules.Length;
            if (count > 0 && await ComposeConfirmAsync(dialog, "Regelimport prüfen",
                $"{count:N0} Regeln werden deaktiviert ergänzt. {incoming.Rules.Length - count:N0} Überschneidungen werden übersprungen.", "Deaktiviert importieren")) Change(merged);
        });
        var export = Command("Exportieren …", "Regeldefinitionen in eine neue lokale Datei exportieren. Das Protokoll wird nicht mitgegeben.", async _ =>
        {
            if (await SaveContactPathAsync(dialog, "Regeldefinitionen exportieren", "SaarOSS-Regeln", "saarrules", RulesFiles) is { } path)
                await Task.Run(() => MailRuleFormat.Export(ContactTransferFiles.CheckedLocalPath(path), doc.Definitions));
        });
        var simulate = Command("Regeln simulieren …", "Für die geladenen Nachrichten eine Vorschau ohne Serveränderungen erstellen.", item => PreviewAsync(item, false));
        var run = Command("Manuell ausführen …", "Zuerst eine Vorschau anzeigen und danach die konkret betroffene Auswahl bestätigen.", item => PreviewAsync(item, true));
        var history = Command("Regelprotokoll und Rücknahme …", "Protokollierte Zustände ansehen und mögliche gesicherte Kennzeichnungsänderungen zurücknehmen.", _ => RuleHistoryAsync(dialog, rules, doc.History));

        async Task PreviewAsync(MailRule? selected, bool execute)
        {
            var marked = _rows.Where(row => _selection.Contains(row.Summary.Identity)).ToArray();
            var rows = marked.Length > 0 ? marked : _rows.ToArray();
            var book = await LoadRuleBookAsync();
            var folders = RuleFolders();
            var inputs = BuildRuleInputs(rows, book);
            if (doc.Definitions.Rules.SelectMany(rule => rule.Conditions).Any(condition => condition.Field is RuleField.Body or RuleField.SecurityStatus))
            {
                var store = _archive?.Store ?? OfflineStore;
                inputs = await Task.Run(() => AddOfflineRuleEvidence(inputs, store));
            }
            var plan = await Task.Run(() => MailRuleEngine.Plan(doc, inputs, folders, DateTimeOffset.UtcNow,
                inputIncomplete: marked.Length == 0 && _more, selected?.Id));
            var grouped = plan.Steps.GroupBy(step => (step.Key.Message.Mailbox.AccountId, step.Key.Message.Mailbox.Path, step.Key.Action, step.Target));
            var lines = grouped.Select(group =>
                $"{group.Count():N0} · {RuleAccountName(group.Key.AccountId)} / {group.Key.Path} · {RuleText.Action(group.Key.Action)}" +
                (group.Key.Target is { } target ? " → " + target : ""));
            var headings = $"Grundlage · {(marked.Length > 0 ? "Markierte geladene Nachrichten" : "Aktuell geladene Nachrichten")}\n" +
                $"Geprüft {plan.Examined:N0} · Übereinstimmend {plan.Matched:N0} · Unvollständig geprüft {plan.Unknown:N0} · Außerhalb des Bereichs {plan.OutsideScope:N0}\n" +
                (plan.InputIncomplete ? "Die Ansicht enthält nur einen Teil des Ordners.\n" : "") + (plan.PlanLimited ? "Die Höchstzahl der geplanten Aktionen wurde erreicht.\n" : "");
            var preview = headings + "\n" + string.Join("\n", lines.Concat(plan.Conflicts).DefaultIfEmpty("Keine Aktionen geplant."));
            if (!execute || plan.Steps.Length == 0)
            {
                await ComposeMessageAsync(dialog, "Regel-Simulation", preview);
                return;
            }
            if (plan.PlanLimited || plan.Steps.Any(step => step.Key.Action != RuleActionKind.Notice && (step.LocalOnly || step.Stale || !CanConnect)))
            {
                await ComposeMessageAsync(dialog, "Regel-Vorschau · Ausführung gesperrt",
                    preview + "\n\nFür Serveränderungen sind eine aktuelle Online-Auswahl und ein vollständiger Aktionsplan erforderlich.");
                return;
            }
            var affected = plan.Steps.Select(step => step.Key.Message).Distinct().Count();
            if (!await ComposeConfirmAsync(dialog, "Regelausführung bestätigen", $"{affected:N0} konkrete Nachrichten · {plan.Steps.Length:N0} Aktionen\n\n" +
                preview, "Gezeigte Aktionen ausführen")) return;
            note.Text = await ExecuteRulesAsync(dialog, rules, plan);
        }

        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        add.Classes.Add("primary");
        refreshActions = () =>
        {
            if (busy) return;
            var chosen = Selected() is not null;
            edit.IsEnabled = copy.IsEnabled = toggle.IsEnabled = remove.IsEnabled = chosen;
            up.IsEnabled = chosen && list.SelectedIndex > 0;
            down.IsEnabled = chosen && list.SelectedIndex + 1 < doc.Definitions.Rules.Length;
            run.IsEnabled = simulate.IsEnabled = doc.Definitions.Rules.Length > 0 && _rows.Any();
            foreach (var action in new[] { run, simulate })
                ToolTip.SetTip(action, action.IsEnabled ? Avalonia.Automation.AutomationProperties.GetHelpText(action) :
                    "Für die Vorschau sind gespeicherte Regeln und geladene Nachrichten nötig.");
        };
        list.SelectionChanged += (_, _) => refreshActions();
        dialog.Content = StackGrid("Auto,Auto,*,Auto,Auto,Auto",
            Text("Automatische Regeln erzeugen nur lokale Hinweise. Vorschau und Ausführung verwenden die geladene beziehungsweise ausdrücklich markierte Auswahl.", wrap: true),
            ComposeBar(add, import, export, history),
            ListWithHint(list, "Noch keine Regeln", "Lege eine Regel an oder importiere vorhandene Regeln. Neue Regeln sind zunächst deaktiviert."),
            ComposeBar(edit, copy, toggle, up, down, remove), note, Actions(simulate, run, CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(14);
        try { await ReloadAsync(); }
        catch (Exception error) when (ComposeProblem(error)) { note.Text = "Das geschützte Regelwerk konnte nicht gelesen werden."; }
        refreshActions();
        await dialog.ShowDialog(this);
    }

    private async Task<AddressBookDocument?> LoadRuleBookAsync()
    {
        try { return await _contacts.ReadAsync(); }
        catch (Exception error) when (ComposeProblem(error)) { return null; }
    }

    private Dictionary<string, MailboxFolder[]> RuleFolders() => _archive is null ?
        new(_liveFolders, StringComparer.Ordinal) : _folders.GroupBy(item => item.AccountId).ToDictionary(group => group.Key,
            group => group.Select(item => new MailboxFolder(item.Path, item.Role, true, false)).ToArray(), StringComparer.Ordinal);

    private RuleMessage[] BuildRuleInputs(OfflineMailHeader[] rows, AddressBookDocument? book)
    {
        var lookup = book?.Contacts.SelectMany(contact => contact.Emails.Select(email => (email, contact)))
            .ToLookup(item => item.email, item => item.contact, StringComparer.OrdinalIgnoreCase);
        var groups = book?.Groups.ToDictionary(group => group.Id, group => group.Name) ?? [];
        return rows.Select(row =>
        {
            var item = row.Summary;
            var matched = AddressBookRules.CanonicalEmail(item.SenderAddress) is { } sender
                ? lookup?[sender].Where(contact => AddressBookRules.VisibleInAccount(contact.AccountId, item.AccountId)).ToArray() : null;
            var membership = matched?.SelectMany(contact => contact.GroupIds).Where(groups.ContainsKey).Select(id => groups[id]).Distinct().ToArray();
            var safe = _composeSource is { } source && source.Header.Identity == item.Identity && source.Content is { WasLoaded: true, Limited: false }
                ? source.Content.Text : null;
            var local = _archive is not null;
            var role = local ? _folders.FirstOrDefault(folder => folder.AccountId == item.AccountId && folder.Path == item.FolderPath)?.Role ?? MailboxRole.Protected :
                Role(item.Identity.Mailbox);
            return new RuleMessage(item, role, local || _liveAccounts.Any(account => account.Id == item.AccountId && !account.Paused),
                local, row.Stale, safe, item.OpenPgpMimeEncrypted, Signature: _pgpReader == item.Identity ? _readerPgpStatus?.Signature : null,
                SecurityStatus: _readerSecurity?.Message.Identity == item.Identity ? _readerSecurity.Phishing.Status : null,
                KnownContact: matched is null ? null : matched.Length > 0, ContactGroups: membership, HasTrustedOverview: item.OverviewConfirmed == true);
        }).ToArray();
    }

    private string RuleAccountName(string id) => _liveAccounts.FirstOrDefault(item => item.Id == id)?.DisplayName ??
        _accountNames.GetValueOrDefault(id) ?? "Lokales Konto";

    private static RuleMessage[] AddOfflineRuleEvidence(RuleMessage[] messages, OfflineMailStore store)
    {
        if (!store.Exists) return messages;
        var result = (RuleMessage[])messages.Clone();
        for (var index = 0; index < Math.Min(result.Length, 2000); index++)
        {
            var item = result[index];
            if (item.Stale || item.OpenPgpEncrypted == true || item.SafeText is not null && item.SecurityStatus is not null ||
                store.Header(item.Summary.Identity) is not { Stale: false, Availability: OfflineAvailability.Content }) continue;
            var body = store.Body(item.Summary.Identity);
            if (body?.SafeText is not { WasLoaded: true, Limited: false, OpenPgp: null } safe) continue;
            var security = item.SecurityStatus;
            if (security is null && body.SafetyHeaders is { Limited: false } header)
                security = LocalMessageSecurityAnalyzer.Analyze(header, safe.Text, item.Summary.AttachmentNames, safe.HtmlConvertedToText,
                    safe.PreservedLinks, true, item.Summary.Subject, item.Summary.Attachments).Phishing.Status;
            result[index] = item with { SafeText = item.SafeText ?? safe.Text, SecurityStatus = security };
        }
        return result;
    }

    private async Task<string> ExecuteRulesAsync(Window owner, MailRuleStore store, RulePlan plan)
    {
        var confirmed = 0;
        var attempted = 0;
        using var request = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        foreach (var step in plan.Steps)
        {
            var entry = await Task.Run(() => store.Begin(plan.CatalogRevision, step), request.Token);
            if (entry is null) continue;
            attempted++;
            var result = new RuleResult(RuleActionState.Uncertain);
            try
            {
                if (step.Key.Action == RuleActionKind.Notice) result = new(RuleActionState.Confirmed);
                else if (CanConnect && _transport is ReadOnlyMailTransport transport &&
                    _liveAccounts.FirstOrDefault(item => item.Id == step.Key.Message.Mailbox.AccountId && !item.Paused) is { } account)
                {
                    if (step.Key.Action is RuleActionKind.Read or RuleActionKind.Unread or RuleActionKind.Flag or RuleActionKind.Unflag)
                        result = await transport.ChangeRuleFlagAsync(account, step.Key.Message, step.SourceRole,
                            RuleMailboxAction(step.Key.Action), null, request.Token, CertificatePromptFor(owner, account.Email));
                    else if (step.Target is { } path && step.TargetRole is { } role)
                    {
                        var target = await transport.InspectMoveTargetAsync(account, path, role, request.Token);
                        var receipt = new List<MoveReceipt>();
                        var batch = await transport.ExecuteMailboxBatchAsync(account, new(step.Key.Message.Mailbox, [step.Key.Message.Uid]),
                            MailboxAction.Move, target, null, receipt, request.Token, step.SourceRole);
                        result = batch.Complete ? new(RuleActionState.Confirmed, Destination: receipt.SingleOrDefault()?.Destination) :
                            new(batch.Uncertain > 0 || batch.Cancelled ? RuleActionState.Uncertain : RuleActionState.Conflict);
                    }
                }
                else result = new(RuleActionState.Cancelled);
            }
            catch (MailboxChangedException) { result = new(RuleActionState.Conflict); }
            catch (Exception error) when (ComposeProblem(error) || error is OperationCanceledException) { }
            finally { await Task.Run(() => store.Finish(entry.Id, result)); }
            if (result.Status != RuleActionState.Confirmed) break;
            confirmed++;
        }
        return $"{confirmed:N0} von {attempted:N0} begonnenen Aktionen bestätigt. Insgesamt waren {plan.Steps.Length:N0} Aktionen vorgesehen. Details stehen im Regelprotokoll.";
    }

    private async Task RuleHistoryAsync(Window owner, MailRuleStore rules, RuleLogEntry[] entries)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Geschütztes Regelprotokoll", 835, 585);
        var ordered = entries.OrderByDescending(item => item.Time).ToArray();
        var list = new ListBox { ItemsSource = ordered.Select(entry =>
            $"{entry.Time.ToLocalTime():g} · {entry.RuleName} · {RuleAccountName(entry.Key.Message.Mailbox.AccountId)} / {entry.Key.Message.Mailbox.Path} · {RuleText.Status(entry.Status)}").ToArray() };
        Configure(list, "Regelprotokolleinträge", "Einen abgeschlossenen Vorgang auswählen.");
        var undo = Button("Kennzeichnung rückgängig machen …", "Nur einen bestätigten, weiterhin unveränderten Kennzeichnungsstatus rückgängig machen.", async () =>
        {
            if (list.SelectedIndex < 0 || !CanConnect || _transport is not ReadOnlyMailTransport transport) return;
            var entry = ordered[list.SelectedIndex];
            if (entry.Undo is not { } rollback || _liveAccounts.FirstOrDefault(item => item.Id == entry.Key.Message.Mailbox.AccountId && !item.Paused) is not { } account ||
                !await ComposeConfirmAsync(dialog, "Regelaktion rückgängig machen", entry.RuleName + " · " + entry.Key.Message.Mailbox.Path, "Einzelne Aktion zurücknehmen")) return;
            var before = rules.BeginUndo(entry.Id);
            var state = RuleActionState.Uncertain;
            try
            {
                using var token = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var result = await transport.ChangeRuleFlagAsync(account, before.Key.Message, before.Role, rollback.RestoreAction, rollback.ModSequence,
                    token.Token, CertificatePromptFor(dialog, account.Email));
                state = result.Status == RuleActionState.Confirmed ? RuleActionState.Reverted : result.Status;
            }
            catch (Exception error) when (ComposeProblem(error) || error is OperationCanceledException) { }
            finally { rules.FinishUndo(before.Id, state); }
            await ComposeMessageAsync(dialog, "Rücknahme", RuleText.Status(state));
            dialog.Close();
        });
        undo.IsEnabled = false;
        list.SelectionChanged += (_, _) => undo.IsEnabled = CanConnect && list.SelectedIndex >= 0 &&
            ordered[list.SelectedIndex] is { Status: RuleActionState.Confirmed, Undo: not null, UndoPending: false };
        dialog.Content = StackGrid("*,Auto", list, Actions(Cancel(dialog), undo));
        ((Control)dialog.Content).Margin = new Thickness(14);
        await dialog.ShowDialog(owner);
    }

    private static MailboxAction RuleMailboxAction(RuleActionKind action) => action switch
    {
        RuleActionKind.Read => MailboxAction.Read, RuleActionKind.Unread => MailboxAction.Unread,
        RuleActionKind.Flag => MailboxAction.Flag, RuleActionKind.Unflag => MailboxAction.Unflag,
        _ => throw new InvalidDataException("Keine unterstützte Kennzeichnungsaktion.")
    };
}
