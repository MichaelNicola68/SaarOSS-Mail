// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Windows;
using System.Windows.Controls;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly MailRuleStore _ruleStore = new(PrivacyInventory.ProfileDirectory, PlatformServices.Protection);
    private readonly Dictionary<MessageIdentity, (SafeMessageContent Content, PhishingStatus Status)> _ruleEvidence = new();
    private bool _rulesWindowOpen;
    private readonly SemaphoreSlim _localRules = new(1, 1);

    private async void RuleCenter_Click(object sender, RoutedEventArgs e) => await OpenRulesAsync(this);

    private async Task OpenRulesAsync(Window owner, RuleInputScope scope = RuleInputScope.Visible, MessageIdentity? contextual = null,
        string? onlyAccount = null)
    {
        if (IsProgramLocked || _mailboxWork is not null || _rulesWindowOpen) return;
        _rulesWindowOpen = true;
        try
        {
            var accounts = _accounts.ToArray();
            var catalog = KnownRuleFolders(accounts);
            var groups = (await LoadRuleContactsAsync())?.Groups.Select(group => group.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
            var window = new RuleCenterWindow(owner, _ruleStore, accounts, _mailPreferences.SmartFolders,
                catalog.Values.SelectMany(items => items.Select(folder => folder.Path)).Distinct(StringComparer.Ordinal).Order().ToArray(), groups, scope,
                (input, token) => CaptureRulesAsync(input, contextual, onlyAccount, token), ConfirmRulesAsync, UndoRuleAsync);
            window.ShowDialog();
            if (window.Changed) _inboxBaseline.Clear();
        }
        catch (Exception error) { SetStatus(UserMessageFormatter.ToGerman(error), false); }
        finally { _rulesWindowOpen = false; }
    }

    private Dictionary<string, MailboxFolder[]> KnownRuleFolders(AccountConfig[] accounts) => accounts.ToDictionary(account => account.Id, account =>
        KnownSmartFolders(account.Id).Concat(FindNavigationItem(account)?.Folders.Select(folder =>
            new MailboxFolder(folder.Path, folder.Role, folder.Selectable, folder.AllowsChildren)) ?? []).DistinctBy(folder => folder.Path).ToArray(),
        StringComparer.Ordinal);

    private async Task<AddressBookDocument?> LoadRuleContactsAsync()
    {
        try { return await PlatformServices.AddressBook.ReadAsync(); }
        catch (Exception) { return null; }
    }

    private async Task<RuleInput> CaptureRulesAsync(RuleInputScope scope, MessageIdentity? contextual, string? onlyAccount, CancellationToken token)
    {
        var accounts = _accounts.Where(account => onlyAccount is null || account.Id == onlyAccount).ToArray();
        var folders = KnownRuleFolders(accounts);
        var local = OfflineNetwork.IsOffline || _readingOffline;
        var incomplete = false;
        var rows = new List<MailSummary>();
        var stored = new Dictionary<MessageIdentity, OfflineMailHeader>();
        if (scope == RuleInputScope.LocalArchive)
        {
            if (!OfflineDesktop.Store.Exists) return new([], folders, false);
            var (offlineFolders, cached) = await Task.Run(() =>
            {
                var existing = OfflineDesktop.Store.Folders().Where(folder => accounts.Any(account => account.Id == folder.AccountId)).ToArray();
                return (existing, existing.Select(folder => OfflineDesktop.Store.ReadPage(folder.AccountId, folder.Path, null, 200, token)).ToArray());
            }, token);
            foreach (var group in offlineFolders.GroupBy(item => item.AccountId))
                folders[group.Key] = folders[group.Key].Concat(group.Select(folder => new MailboxFolder(folder.Path, folder.Role, true, false)))
                    .DistinctBy(folder => folder.Path).ToArray();
            incomplete = cached.Any(page => page.TotalMatches > page.Messages.Length);
            foreach (var header in cached.SelectMany(page => page.Messages)) stored.TryAdd(header.Summary.Identity, header);
            rows.AddRange(stored.Values.Select(header => header.Summary));
            local = true;
        }
        else if (scope is RuleInputScope.ConfirmedFolder or RuleInputScope.ConfirmedInboxes)
        {
            OfflineNetwork.RequireOnline();
            if (_readingOffline || IsProgramLocked) throw new MailboxRequestException("Öffne einen online bestätigten Bestand oder wähle lokale Kopien als Prüfbereich.");
            if (scope == RuleInputScope.ConfirmedFolder && (InSmartFolder || _selectedAccount is null ||
                !accounts.Any(account => ReferenceEquals(account, _selectedAccount))))
                throw new MailboxRequestException("Öffne zuerst einen tatsächlichen Serverordner.");
            foreach (var account in accounts.Where(account => !account.Paused &&
                (scope == RuleInputScope.ConfirmedInboxes || ReferenceEquals(account, _selectedAccount))))
            {
                var current = await _mailboxReader.ListMailboxesAsync(account, token);
                folders[account.Id] = current;
                var matches = current.Where(folder => folder.Selectable && folder.Role != MailboxRole.Protected &&
                    (scope == RuleInputScope.ConfirmedInboxes ? folder.Role == MailboxRole.Inbox : folder.Path == _currentFolder)).ToArray();
                if (matches.Length != 1) { incomplete = true; continue; }
                rows.AddRange(await _mail.ReadRuleScopeAsync(account, matches[0], 5000, token));
            }
        }
        else
        {
            var requested = scope switch
            {
                RuleInputScope.Current when contextual is { } id => _visibleMessages.Where(item => item.Identity == id && IsSelectableMessage(item)),
                RuleInputScope.Current => ActionReader is { } current ? [current] : [],
                RuleInputScope.Checked => SelectedVisibleMessages(),
                RuleInputScope.Visible => _visibleMessages.Where(IsSelectableMessage),
                _ => _messages.Where(IsSelectableMessage)
            };
            rows.AddRange(requested.Where(item => accounts.Any(account => account.Id == item.AccountId)));
            incomplete = scope is RuleInputScope.Visible or RuleInputScope.LoadedFolder ||
                scope == RuleInputScope.Checked && _batchSelection.WholeFolder is not null;
        }
        token.ThrowIfCancellationRequested();
        var definitions = (await Task.Run(_ruleStore.Load, token)).Definitions;
        var needs = definitions.Rules.SelectMany(rule => rule.Conditions.Select(condition => condition.Field)).ToHashSet();
        var book = needs.Contains(RuleField.KnownContact) || needs.Contains(RuleField.ContactGroup) ? await LoadRuleContactsAsync() : null;
        var evidence = _ruleEvidence.ToDictionary();
        var smart = _mailPreferences.SmartFolders;
        var result = await Task.Run(() => BuildRuleFacts(rows, accounts, folders, local, stored, evidence, book, smart, needs, token), token);
        return new(result, folders, incomplete || result.Length < rows.Count);
    }

    private static RuleMessage[] BuildRuleFacts(IEnumerable<MailSummary> rows, AccountConfig[] accounts,
        Dictionary<string, MailboxFolder[]> folders, bool local, Dictionary<MessageIdentity, OfflineMailHeader> headers,
        Dictionary<MessageIdentity, (SafeMessageContent Content, PhishingStatus Status)> evidence, AddressBookDocument? book,
        SmartFolderDefinition[] smart, HashSet<RuleField> needs, CancellationToken token)
    {
        var active = accounts.Where(account => !account.Paused).Select(account => account.Id).ToHashSet(StringComparer.Ordinal);
        var addresses = book?.Contacts.SelectMany(contact => contact.Emails.Select(email => (email, contact)))
            .ToLookup(item => item.email, item => item.contact, StringComparer.OrdinalIgnoreCase);
        var groupNames = book?.Groups.ToDictionary(group => group.Id, group => group.Name) ?? [];
        var contentBudget = OfflineDesktop.Store.Exists ? 2000 : 0;
        var facts = new List<RuleMessage>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.GetValueOrDefault(row.AccountId)?.FirstOrDefault(folder => folder.Path == row.FolderPath && folder.Selectable);
            if (folder is null) continue;
            var identity = row.Identity;
            var known = evidence.TryGetValue(identity, out var previouslyRead);
            var text = known && previouslyRead.Content is { WasLoaded: true, Limited: false, OpenPgp.Encrypted: not true } ? previouslyRead.Content.Text : null;
            if (known && previouslyRead.Content.OpenPgp is null && previouslyRead.Content is { WasLoaded: true, Limited: false }) text = previouslyRead.Content.Text;
            bool? encrypted = known ? previouslyRead.Content.OpenPgp?.Encrypted ?? row.OpenPgpMimeEncrypted : row.OpenPgpMimeEncrypted;
            var signature = known ? previouslyRead.Content.OpenPgp?.Signature : null;
            PhishingStatus? security = known ? previouslyRead.Status : null;
            if ((needs.Contains(RuleField.Body) || needs.Contains(RuleField.SecurityStatus)) && contentBudget > 0 && text is null && encrypted != true)
            {
                contentBudget--;
                var fromStore = OfflineDesktop.Store.Header(identity);
                if (fromStore is { Stale: false, Availability: OfflineAvailability.Content })
                {
                    var stored = OfflineDesktop.Store.Body(identity);
                    if (stored?.SafeText is { WasLoaded: true, Limited: false, OpenPgp: null } safe)
                    {
                        text = safe.Text;
                        if (needs.Contains(RuleField.SecurityStatus) && stored.SafetyHeaders is { Limited: false } report)
                            security = LocalMessageSecurityAnalyzer.Analyze(report, text, row.AttachmentNames, safe.HtmlConvertedToText,
                                safe.PreservedLinks, true, row.Subject, row.Attachments, token).Phishing.Status;
                    }
                }
            }
            if (headers.GetValueOrDefault(identity)?.Availability == OfflineAvailability.OpenPgp && row.OpenPgpMimeEncrypted is null)
                text = null;
            var sender = AddressBookRules.CanonicalEmail(row.SenderAddress);
            var contacts = sender is null ? null : addresses?[sender].Where(contact => AddressBookRules.VisibleInAccount(contact.AccountId, row.AccountId)).ToArray();
            var membership = contacts?.SelectMany(contact => contact.GroupIds).Where(groupNames.ContainsKey).Select(id => groupNames[id]).Distinct().ToArray();
            var scopes = smart.Where(definition => SmartFolder.Custom(definition).IncludesFolder(folder, definition.Criteria) &&
                definition.Criteria.Matches(row)).Select(definition => definition.Id).ToArray();
            facts.Add(new(row, folder.Role, active.Contains(row.AccountId), local || row.OfflineLabel.Length != 0,
                headers.GetValueOrDefault(identity)?.Stale == true || row.OfflineLabel.Contains("möglicherweise veraltet", StringComparison.Ordinal),
                text, encrypted, signature, security, contacts is null ? null : contacts.Length > 0, membership, scopes, row.OverviewConfirmed == true));
        }
        return facts.ToArray();
    }

    private async Task<int?> ConfirmRulesAsync(RulePlan plan, HashSet<MessageIdentity> included, RuleCenterWindow owner, CancellationToken token)
    {
        if (IsProgramLocked || _mailboxWork is not null) return null;
        var steps = plan.Steps.Where(step => included.Contains(step.Key.Message)).ToArray();
        if (steps.Any(step => step.Key.Action != RuleActionKind.Notice && (step.LocalOnly || step.Stale || OfflineNetwork.IsOffline)))
            throw new MailboxRequestException("Die Auswahl enthält geplante Serveränderungen für lokale Kopien. Schließe diese Treffer aus oder erstelle eine Online-Vorschau.");
        var targets = new Dictionary<(string Account, string Path, MailboxRole Role), MailboxTarget>();
        using var request = BeginMailboxWork();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, token);
        try
        {
            foreach (var key in steps.Where(step => step.Target is not null).Select(step =>
                (Account: step.Key.Message.Mailbox.AccountId, Path: step.Target!, Role: step.TargetRole!.Value)).Distinct())
            {
                var account = ActiveRuleAccount(key.Account);
                var target = await _mailboxActions.InspectMoveTargetAsync(account, key.Path, key.Role, linked.Token);
                if (target.Path != key.Path || target.Validity == 0 || target.AccountId.Length > 0 && target.AccountId != account.Id ||
                    target.ExpectedRole.HasValue && target.ExpectedRole != key.Role) throw new MailboxChangedException();
                targets[key] = target with { ExpectedRole = key.Role };
            }
            var groups = steps.GroupBy(step => (step.Key.Message.Mailbox.AccountId, step.Key.Message.Mailbox.Path, step.Target, step.Key.Action));
            var text = string.Join("\n", groups.Select(group =>
                $"{group.Count():N0} · {ActiveRuleAccount(group.Key.AccountId).DisplayName} / {group.Key.Path} · {RuleText.Action(group.Key.Action)}" +
                (group.Key.Target is { } destination ? " → " + destination : "")));
            var specials = steps.Any(step => step.Key.Action is RuleActionKind.Spam or RuleActionKind.Trash);
            if (!ShowRulesApproval(owner, text, steps.Select(step => step.Key.Message).Distinct().Count(), specials)) return null;
            var approval = new RuleApproval(plan, included, specials);
            var confirmed = await MailRuleExecution.ExecuteAsync(_ruleStore, approval, ApplyRuleAsync, linked.Token);
            return confirmed;
        }
        finally { EndMailboxWork(); }

        async Task<RuleResult> ApplyRuleAsync(RulePlanStep step, CancellationToken cancel)
        {
            OfflineNetwork.RequireOnline();
            var identity = step.Key.Message;
            var account = ActiveRuleAccount(identity.Mailbox.AccountId);
            var action = step.Key.Action switch
            {
                RuleActionKind.Read => MailboxAction.Read, RuleActionKind.Unread => MailboxAction.Unread,
                RuleActionKind.Flag => MailboxAction.Flag, RuleActionKind.Unflag => MailboxAction.Unflag, _ => MailboxAction.Move
            };
            if (action != MailboxAction.Move && ReferenceEquals(_mailboxActions, _mail) &&
                await _mail.ChangeRuleFlagAsync(account, identity, step.SourceRole, action, null, cancel) is { } conditional) return conditional;
            var target = step.Target is { } path ? targets[(account.Id, path, step.TargetRole!.Value)] : null;
            if (action == MailboxAction.Move && target is null) throw new MailboxChangedException();
            List<MoveReceipt> receipts = [];
            var result = await _mailboxActions.ExecuteMailboxBatchAsync(account, new(identity.Mailbox, [identity.Uid]), action,
                target, receipts: receipts, token: cancel, expectedSource: step.SourceRole);
            if (result.Complete) return new(RuleActionState.Confirmed, Destination: receipts.SingleOrDefault(receipt => receipt.Source == identity)?.Destination);
            return new(result.Uncertain > 0 ? RuleActionState.Uncertain : result.Cancelled ? RuleActionState.Cancelled :
                result.Missing > 0 ? RuleActionState.Conflict : RuleActionState.Failed);
        }
    }

    private AccountConfig ActiveRuleAccount(string id) => _accounts.FirstOrDefault(item => item.Id == id && !item.Paused) ??
        throw new MailboxRequestException("Ein beteiligtes Konto ist nicht verfügbar oder wurde pausiert.");

    private async Task<RuleActionState> UndoRuleAsync(RuleLogEntry entry, CancellationToken token)
    {
        OfflineNetwork.RequireOnline();
        var identity = entry.Key.Message;
        var account = ActiveRuleAccount(identity.Mailbox.AccountId);
        var current = _ruleStore.BeginUndo(entry.Id);
        var undo = current.Undo!;
        RuleActionState state;
        try { state = (await _mail.ChangeRuleFlagAsync(account, identity, current.Role, undo.RestoreAction, undo.ModSequence, token))?.Status ?? RuleActionState.Conflict; }
        catch (MailboxChangedException) { state = RuleActionState.Conflict; }
        catch (MailboxRequestException) { state = RuleActionState.Failed; }
        catch (Exception) { state = RuleActionState.Uncertain; }
        if (state == RuleActionState.Confirmed) state = RuleActionState.Reverted;
        _ruleStore.FinishUndo(entry.Id, state);
        return state;
    }

    private static bool ShowRulesApproval(Window owner, string text, int messages, bool specials)
    {
        var dialog = ComposeUi.Dialog(owner, "Regelausführung bestätigen", 720, 510);
        var root = new DockPanel { Margin = new(16) };
        var footer = new StackPanel();
        var extra = new CheckBox { Content = "Ich bestätige zusätzlich die Verschiebung in Spam oder Papierkorb.",
            ToolTip = "Erst nach Prüfung der angegebenen Ordner und Nachrichtenzahl bestätigen.", Visibility = specials ? Visibility.Visible : Visibility.Collapsed };
        footer.Children.Add(extra);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ComposeUi.Button("Abbrechen", "Die Vorschau schließen, ohne Regelaktionen auszuführen.", dialog.Close);
        cancel.IsDefault = cancel.IsCancel = true;
        var run = ComposeUi.Button("Regeln verbindlich ausführen", "Ausschließlich die aufgelisteten Aktionen für die bestätigten Kennungen ausführen.",
            () => dialog.DialogResult = true, primary: true);
        run.IsEnabled = !specials;
        extra.Checked += (_, _) => run.IsEnabled = true;
        extra.Unchecked += (_, _) => run.IsEnabled = false;
        actions.Children.Add(cancel); actions.Children.Add(run); footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = ComposeUi.Text($"{messages:N0} eindeutig erfasste Nachrichten. Später eingegangene Nachrichten werden nicht einbezogen.\n\n{text}", 13) });
        dialog.Content = root;
        return dialog.ShowDialog() == true && (!specials || extra.IsChecked == true);
    }

    private async Task ObserveRuleArrivalsAsync(AccountConfig account, uint validity, uint previousUid, MailSummary[] arrivals)
    {
        if (IsProgramLocked || OfflineNetwork.IsOffline || _rulesWindowOpen || arrivals.Length == 0 || !await _localRules.WaitAsync(0)) return;
        try
        {
            var current = await Task.Run(_ruleStore.Load);
            if (!current.Definitions.Rules.Any(rule => rule.Enabled && rule.Automatic)) return;
            var folders = KnownRuleFolders([account]);
            var qualified = arrivals.Where(row => row.UidValidity == validity && row.Uid > previousUid).ToArray();
            var book = await LoadRuleContactsAsync();
            var facts = await Task.Run(() => BuildRuleFacts(qualified, [account], folders, false, [], [], book, [], [], default));
            var plan = await Task.Run(() => MailRuleEngine.Plan(current, facts, folders, DateTimeOffset.UtcNow, false, automatic: true));
            if (plan.Steps.Length == 0 || IsProgramLocked || OfflineNetwork.IsOffline || _rulesWindowOpen) return;
            var approval = new RuleApproval(plan, plan.Steps.Select(step => step.Key.Message).ToHashSet(), false);
            var count = await MailRuleExecution.ExecuteAsync(_ruleStore, approval, (_, _) => throw new InvalidOperationException("Automatische Serveraktionen sind gesperrt."), default);
            if (count > 0 && !IsProgramLocked) RuleNoticeBadge.Text = $"{count:N0} lokale Regelhinweise · Regel-Zentrum";
        }
        catch (Exception) { _diagnostics.Warning("Regel-Zentrum", "Lokale Hinweise konnten nicht vollständig protokolliert werden."); }
        finally { _localRules.Release(); }
    }
}
