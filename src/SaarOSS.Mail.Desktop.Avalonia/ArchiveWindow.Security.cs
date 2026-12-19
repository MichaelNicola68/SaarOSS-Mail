// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private ReaderSecurity? _readerSecurity;
    private sealed record ReaderSecurity(MailSummary Message, string Body, string Summary, string Details,
        MessageSafetyReport? Evidence, MessageSecurityAnalysis Analysis, PhishingAssessment Phishing,
        ContactFinding[] Contacts, IReadOnlyList<UrlInspectionResult> Links)
    {
        public string? FormattedMarkup { get; init; }
        public bool CanRequestFormattedBody { get; init; }
    }

    private Control ProtectionContents()
    {
        var actions = ComposeBar(
            Button("OpenPGP prüfen oder entschlüsseln", "Eine OpenPGP-Nachricht ausdrücklich lokal prüfen und gegebenenfalls entsperren.", UnlockReaderAsync),
            Button("Link-Wächter …", "Erkannte Ziele der geöffneten Nachricht lokal prüfen.", () => ShowMessageLinksAsync(this, _readerSecurity)),
            Button("Anhang-Wächter …", "Metadaten und kontrolliertes Speichern eines Anhangs öffnen.", () => ShowAttachmentsAsync(this, _readerSecurity)),
            Button("Phishing-Schutz …", "Lokale Befunde und ihre Aussagegrenzen anzeigen.", () => ShowPhishingAsync(this, _readerSecurity)),
            Button("Kontakt-Wächter …", "Absender und Antwortadresse mit dem lokalen Adressbuch vergleichen.",
                () => ContactFindingDialogAsync(this, _readerSecurity?.Contacts ?? ReviewRecipients(null, "", []))));
        var details = Section("Technische Einzelheiten", new ScrollViewer
        {
            MaxHeight = 110, Content = _evidence, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        details.IsExpanded = false;
        return new StackPanel { Spacing = 5, Children = { actions, details } };
    }

    private Task ShowSecurityCenterAsync() => ShowSecurityCenterForAsync(null);

    private async Task ShowSecurityCenterForAsync(string? targetAccountId)
    {
        var dialog = ComposeDialog("SaarOSS Mail · Sicherheitszentrum 2.0", 850, 700);
        var cards = new StackPanel { Spacing = 6 };
        var message = _readerSecurity;
        var account = _liveAccounts.FirstOrDefault(item => item.Id == (targetAccountId ?? _selectedAccountId) && !item.Paused);
        var caption = account is null ? "Kein aktives Konto ausgewählt." : $"Aktives Konto · {account.DisplayName} · {account.Email}";
        var result = Text(caption, 13, "Muted", wrap: true);
        var outcomes = new Dictionary<string, ConnectionCheck>();
        using var session = new CancellationTokenSource();
        dialog.Closed += (_, _) => session.Cancel();
        var checking = false;
        var imap = DescribedButton("IMAP prüfen", "Nur die TLS-Verbindung prüfen. Es werden keine Kennwörter oder Nachrichten übertragen.");
        var smtp = DescribedButton("SMTP prüfen", "Nur die TLS-Verbindung prüfen. Es erfolgt keine Anmeldung und kein Versand.");
        bool? guide = targetAccountId is null ? null : false;
        var scroll = ComposeScroll(cards);
        var help = DescribedButton("Diagnoseassistent", "Empfang und Versand getrennt einordnen. Öffnen startet keine Verbindung.");
        var anonymous = DescribedButton("Anonymisierter Bericht …", "Vorschau der vorhandenen Verbindungsbefunde. Keine Verbindung, keine Anmeldung und kein Versand.");
        var refresh = DescribedButton("Anzeige aktualisieren", "Die Anzeige der bekannten lokalen Prüfzustände aktualisieren.");

        // CheckAsync und Render greifen auf alle Schaltflächen und den Scrollbereich zu.
        // Erst nach der vollständigen Initialisierung die Ereignisse verbinden.
        imap.Click += async (_, _) => await CheckAsync(false);
        smtp.Click += async (_, _) => await CheckAsync(true);
        help.Click += (_, _) =>
        {
            guide = guide.HasValue ? null : false;
            result.Text = caption;
            Render();
            scroll.Offset = default;
        };
        anonymous.Click += async (_, _) =>
        {
            if (checking || account is null) return;
            var incoming = Endpoint(false);
            var outgoing = Endpoint(true);
            var preview = ConnectionDiagnosis.Anonymized(incoming.Check, outgoing.Check, incoming.State, outgoing.State);
            await ShowTlsReportAsync(dialog, preview);
        };
        refresh.Click += (_, _) => Render();
        refresh.Classes.Add("primary");
        ToolTip.SetShowOnDisabled(imap, true);
        ToolTip.SetShowOnDisabled(smtp, true);
        dialog.Content = StackGrid("Auto,*,Auto",
            new StackPanel { Spacing = 7, Children = { result, ComposeBar(help, imap, smtp, refresh, anonymous) } }, scroll,
            Actions(CloseDialog(dialog)));
        ((Control)dialog.Content).Margin = new Thickness(14);
        Render();
        await dialog.ShowDialog(this);
        RefreshConnectionBar();
        if (_profileRestoreQueued) Close();
        else if (_lockAfterSecurityDialog)
        {
            _lockAfterSecurityDialog = false;
            await LockProgramAsync();
        }

        async Task CheckAsync(bool sending)
        {
            if (account is null || !CanConnect || checking) return;
            var protocol = sending ? "SMTP" : "IMAP";
            var host = sending ? account.SmtpHost : account.ImapHost;
            if (!await ComposeConfirmAsync(dialog, "Verbindungsdiagnose",
                $"SaarOSS Mail baut für die Diagnose eine {protocol}-Verbindung zu {host} auf. Die Anmeldung und sämtliche Nachrichtenaktionen bleiben aus.", "TLS-Verbindung prüfen"))
                return;
            if (!CanConnect || session.IsCancellationRequested || checking) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_network.Token, session.Token);
            outcomes.Remove(protocol);
            guide = sending;
            scroll.Offset = default;
            checking = true;
            Render();
            result.Text = protocol + " · TLS-Diagnose läuft …";
            try
            {
                var check = await _transport.CheckAsync(account, sending, null, request.Token);
                request.Token.ThrowIfCancellationRequested();
                outcomes[protocol] = check;
                result.Text = protocol + " · " + (check.Tls == true ? "TLS aufgebaut" : "TLS nicht bestätigt") + " · Ohne Anmeldung";
            }
            catch (OperationCanceledException) { result.Text = "Verbindungsdiagnose wurde abgebrochen."; }
            catch (Exception error) when (ComposeProblem(error)) { result.Text = UserMessageFormatter.ToGerman(error); }
            finally { checking = false; if (dialog.IsVisible) Render(); }
        }

        void Render()
        {
            var expanded = cards.Children.OfType<Expander>().Where(section => section.IsExpanded)
                .Select(section => Avalonia.Automation.AutomationProperties.GetName(section)).ToHashSet();
            cards.Children.Clear();
            help.Content = guide.HasValue ? "Assistent schließen" : "Diagnoseassistent";
            Avalonia.Automation.AutomationProperties.SetName(help, guide.HasValue ? "Assistent schließen" : "Diagnoseassistent");
            refresh.IsEnabled = !checking;
            anonymous.IsEnabled = account is not null && !checking;
            help.IsEnabled = account is not null && !checking;
            imap.IsEnabled = smtp.IsEnabled = account is not null && CanConnect && !checking;
            if (imap.IsEnabled)
            {
                ToolTip.SetTip(imap, "Empfang über TLS ohne Anmeldung prüfen.");
                ToolTip.SetTip(smtp, "Versandverbindung über TLS ohne Anmeldung prüfen.");
            }
            if (!imap.IsEnabled)
                foreach (var button in new[] { imap, smtp }) ToolTip.SetTip(button,
                    account is null ? "Wähle im Hauptfenster ein aktives Konto." : checking ? "Eine Diagnose läuft bereits." : "Die Verbindungsprüfung ist im Offline-Modus gesperrt.");
            RefreshConnectionBar();
            var endpoints = new[] { Endpoint(false), Endpoint(true) };
            var advice = endpoints.Select((ep, i) => TlsAdvice(ep.State, ep.Check, i == 1)).ToArray();
            if (guide is bool sending && account is not null)
            {
                var index = sending ? 1 : 0;
                var ep = endpoints[index];
                var current = advice[index];
                Button Pick(bool send)
                {
                    var option = Button(send ? "Versand · SMTP" : "Empfang · IMAP", "Den vorliegenden Befund anzeigen.", () => Run(() =>
                    {
                        guide = send;
                        result.Text = caption;
                        Render();
                        scroll.Offset = default;
                    }));
                    option.IsEnabled = !checking;
                    if (sending == send) option.Classes.Add("primary");
                    return option;
                }
                var steps = new StackPanel { Spacing = 7 };
                steps.Children.Add(ComposeBar(Pick(false), Pick(true)));
                steps.Children.Add(Text(ep.Summary, 13, "Muted", wrap: true));
                if (checking) steps.Children.Add(Text("Verbindung wird geprüft …", wrap: true));
                else
                {
                    steps.Children.Add(TlsBanner(TlsTone(ep.State, ep.Check, current.Status), current.Status, current.Reason));
                    if (ep.State is { } observed)
                    {
                        var hint = InspectionHint(observed);
                        if (hint.Length > 0) steps.Children.Add(Text(hint, 13, "Attention", wrap: true));
                        steps.Children.Add(Text("Letzte Zertifikatsprüfung · " + observed.LastCertificateCheck.ToLocalTime().ToString("g"), 12, "Muted", wrap: true));
                    }
                    steps.Children.Add(Text("Nächster Schritt", 13, weight: FontWeight.SemiBold));
                    steps.Children.Add(Text(current.Next, 13, wrap: true));
                    var retry = Button(sending ? "Versandverbindung prüfen" : "Empfangsverbindung prüfen",
                        "Nach Bestätigung nur die TLS-Verbindung prüfen. Keine Anmeldung und kein Versand.", () => CheckAsync(sending));
                    retry.IsEnabled = CanConnect;
                    steps.Children.Add(retry);
                    if (!CanConnect) steps.Children.Add(Text("Für eine neue Prüfung muss das Konto online sein.", wrap: true));
                    if (ep.State is { ChainEndSha256.Length: 64, ObservedChainLength: > 1 } chain)
                        AddChainComparison(dialog, steps, chain);
                    var technical = new StackPanel { Spacing = 6 };
                    technical.Children.Add(Text("Verbindungsaufbau", 13, weight: FontWeight.SemiBold));
                    technical.Children.Add(Text(ep.Diagnostics, 12, "Muted", wrap: true));
                    technical.Children.Add(Text("Zertifikat und Vertrauenskette", 13, weight: FontWeight.SemiBold));
                    technical.Children.Add(Text(ep.Certificate, 12, "Muted", wrap: true));
                    var details = Section("Technische Einzelheiten", technical);
                    details.IsExpanded = false;
                    steps.Children.Add(details);
                }
                cards.Children.Add(steps);
            }
            var certificates = endpoints.Select(item => item.State).OfType<TlsEndpointSecurityState>().ToArray();
            var state = advice.Any(item => item.Status == "Blockiert") || certificates.Any(item => !item.Accepted) ? "Blockiert" :
                endpoints.Any(item => item.Check is { Tls: not true }) ? "Prüfung offen" :
                certificates.Any(item => item.TemporaryException || InspectionHint(item).Length > 0) ? "Aufmerksamkeit" :
                certificates.Length == 0 ? "Ungeprüft" : certificates.Length < 2 ? "Teilweise geprüft" : "Zertifikate akzeptiert";
            Add("◈", "Verbindungsschutz", !CanConnect ? "Offline" : "TLS erforderlich",
                string.Join("\n", endpoints.Select(endpoint => endpoint.Summary)), string.Join("\n\n", endpoints.Select(item => item.Diagnostics)));
            Add("▣", "Zertifikatsprüfung", state,
                $"Empfang (IMAP) · {advice[0].Status}\nVersand (SMTP) · {advice[1].Status}",
                string.Join("\n\n", endpoints.Select(endpoint => endpoint.Certificate)));
            Add("⚠", "Lokaler Phishing-Schutz", message?.Phishing.Label ?? "Ungeprüft",
                message?.Phishing.Detail ?? "Öffne eine Nachricht zur lokalen Prüfung.", actions:
                [Button("Phishing-Schutz öffnen", "Befunde, Handlungsempfehlungen und Prüfgrenzen anzeigen.", () => ShowPhishingAsync(dialog, message))]);
            Add("◎", "Tracking-Schutz", "Lokaler Schutz aktiv", "Der Lesebereich zeigt Nurtext. Skripte und externe Ressourcen werden nicht geladen.");
            Add("↗", "Link-Wächter", message is null ? "Ungeprüft" : message.Links.Any(item => item.Risk != LinkRisk.None) ? "Aufmerksamkeit" : "Lokale Prüfung",
                message is null ? "Keine Nachricht geöffnet." : $"{message.Links.Count} Einträge lokal untersucht. Es wurde kein Zielserver abgefragt.", actions:
                [Button("Link-Wächter öffnen", "Vollständige Ziele, Weiterleitungshinweise und lokale Befunde anzeigen.", () => ShowMessageLinksAsync(dialog, message))]);
            Add("▤", "Anhang-Wächter", "Dateiinhalt ungeprüft", message is null ? "Keine Nachricht geöffnet." :
                $"{message.Message.AttachmentNames.Length} Anhangsnamen bekannt. Dateien werden ausschließlich auf ausdrückliche Auswahl geladen.", actions:
                [Button("Anhang-Wächter öffnen", "Anhangsmetadaten und kontrollierte Speicherung anzeigen.", () => ShowAttachmentsAsync(dialog, message))]);
            Add("◉", "Kontakt-Wächter", message?.Contacts.Any(item => item.AttentionRequired) == true ? "Aufmerksamkeit" : "Lokaler Abgleich",
                "Kontaktdaten und sichtbare Adressen werden nur lokal verglichen.", actions:
                [Button("Kontakt-Wächter öffnen", "Tatsächliche Befunde der geöffneten Nachricht anzeigen.", () => ContactFindingDialogAsync(dialog, message?.Contacts ?? ReviewRecipients(null, "", [])))]);
            Add("➤", "Versand-Wächter", "Prüfung im Editor", "Prüfstatus wird je Entwurf ermittelt. Versand erfordert eine Bestätigung. SMTP-Annahme und Gesendet-Kopie sind getrennte Zustände.", actions:
                [Button("Versandstatus und Entwürfe …", "Geschützte Entwürfe und protokollierte Versandzustände ansehen.", () => ShowDraftStatusAsync(dialog)),
                 Button("Nachricht verfassen …", "Den Editor mit Versand-Wächter öffnen.", () => ShowComposerFromSecurityAsync(dialog))]);
            Add("◉", "Datenschutz", "Lokale Verarbeitung", "Die Prüfergebnisse werden lokal ermittelt. Nachrichten werden für die Sicherheitsanalyse nicht an Dritte übertragen.", actions:
                [Button("Datenschutz-Zentrum öffnen", "Speicherübersicht und Sicherungen öffnen.", () => ShowPrivacyAsync(dialog))]);
            Add("↻", "Aktualisierungsschutz", "Nicht eingerichtet", "Eine lokale Prüfung signierter Windows-Pakete ist über Hilfe erreichbar. Der öffentliche Updateschlüssel muss mit der Anwendung ausgeliefert werden.");
            Add("▣", "Systemdiagnose", "Lokal", "Der letzte bereinigte Absturzbericht kann lokal gelesen werden.", actions:
                [Button("Diagnosebericht öffnen", "Den letzten anonymisierten Bericht dieses Profils anzeigen.", () => ShowLocalDiagnosticsAsync(dialog))]);

            void Add(string glyph, string title, string status, string summary, string? technical = null, Control[]? actions = null)
            {
                var detail = new StackPanel { Spacing = 6 };
                if (actions is not null) detail.Children.Add(ComposeBar(actions));
                if (!string.IsNullOrEmpty(technical))
                {
                    var extra = Section("Technische Einzelheiten", Text(technical, 12, "Muted", wrap: true));
                    extra.IsExpanded = false;
                    detail.Children.Add(extra);
                }
                var section = Section(title, detail);
                var tone = status == "Blockiert" ? "Danger" : status == "Aufmerksamkeit" ? "Attention" :
                    status == "Zertifikate akzeptiert" ? "Success" : "Muted";
                var heading = new DockPanel();
                var right = Text(status, 12, tone, weight: FontWeight.SemiBold);
                DockPanel.SetDock(right, Dock.Right);
                heading.Children.Add(right);
                heading.Children.Add(Text(glyph + "  " + title, 14, weight: FontWeight.SemiBold));
                var header = new StackPanel { Spacing = 4, Children = { heading } };
                if (title == "Zertifikatsprüfung")
                {
                    var badges = new WrapPanel { ItemSpacing = 8, LineSpacing = 4 };
                    for (int i = 0; i < endpoints.Length; i++)
                    {
                        var label = i == 0 ? "Empfang (IMAP)" : "Versand (SMTP)";
                        var color = TlsTone(endpoints[i].State, endpoints[i].Check, advice[i].Status);
                        badges.Children.Add(TlsBanner(color, label + " · " + advice[i].Status));
                    }
                    header.Children.Add(badges);
                }
                else header.Children.Add(Text(summary, 12, "Muted", wrap: true));
                section.Header = header;
                section.IsExpanded = expanded.Contains(title);
                cards.Children.Add(section);
            }
        }

        (TlsEndpointSecurityState? State, string Summary, string Diagnostics, string Certificate, ConnectionCheck? Check) Endpoint(bool sending)
        {
            var protocol = sending ? "SMTP" : "IMAP";
            if (account is null) return (null, $"{protocol} · kein aktives Konto", $"{protocol} · ungeprüft", $"{protocol} · ungeprüft", null);
            var host = sending ? account.SmtpHost : account.ImapHost;
            var port = sending ? account.SmtpPort : account.ImapPort;
            var encryption = sending ? account.SmtpSecurity : account.ImapSecurity;
            var title = $"{protocol} · {host}:{port} · {(encryption == MailEncryption.Tls ? "TLS ab Verbindungsbeginn" : "STARTTLS erforderlich")}";
            var check = outcomes.GetValueOrDefault(protocol);
            var latest = TlsSecurityStatusStore.Get(account.Id, protocol);
            if (latest is not null && check is not null && latest.LastCertificateCheck > check.Tested) check = null;
            var state = check is null ? latest : check.CertificateDetails;
            if (state is not null && (state.AccountId != account.Id || state.Protocol != protocol || !string.Equals(state.Host, AccountManagement.Host(host), StringComparison.OrdinalIgnoreCase) ||
                state.Port != port || state.Encryption != encryption)) { state = null; check = null; }
            var technical = state is null ? $"{protocol} · Kein Zertifikat beobachtet."
                : $"{title}\n{CertificateSummary(state)}\n{state.ValidationResult}\nZertifikatsinhaber {state.Subject}\nAussteller {state.Issuer}\nGültig {state.ValidFrom} bis {state.ValidUntil}\n" +
                  $"SHA-256 {state.Sha256Fingerprint}\nSperrprüfung · {state.RevocationResult}\nLetzte Prüfung · {state.LastCertificateCheck.ToLocalTime():g}\n" +
                  (state.TemporaryException ? "Für diese Sitzung ausdrücklich zugelassen. Der Sperrstatus bleibt offen.\n" : "") +
                  $"{ConnectionDiagnosis.RevocationSources(state)}\n{InspectionHint(state)}\n{string.Join("\n", state.ChainErrors)}\n{string.Join("\n\n", state.ChainDetails)}";
            return (state, title, check?.Summary(protocol) ?? $"{protocol} · Letzte bestätigte TLS-Verbindung {state?.LastSuccessfulTlsConnection?.ToLocalTime().ToString("g") ?? "ungeprüft"}", technical, check);
        }
    }

    private async Task ShowDraftStatusAsync(Window owner)
    {
        try
        {
            var drafts = await Task.Run(_composeStore.List);
            var status = drafts.GroupBy(item => item.StateLabel).Select(group => $"{group.Key} · {group.Count()}");
            await ComposeMessageAsync(owner, "Versandstatus", drafts.Length == 0 ? "Keine lokalen Entwürfe oder Versandzustände vorhanden." : string.Join("\n", status));
        }
        catch (Exception error) when (ComposeProblem(error))
        {
            await ComposeMessageAsync(owner, "Versandstatus", "Die geschützte Entwurfsablage ist nicht verfügbar.");
        }
    }

    private Task ShowComposerFromSecurityAsync(Window owner)
    {
        owner.Close();
        return OpenComposerAsync(CompositionKind.New);
    }

    private async Task ShowPhishingAsync(Window owner, ReaderSecurity? reader)
    {
        var assessment = reader?.Phishing ?? PhishingAssessment.NotChecked;
        var findings = new StackPanel { Spacing = 8, Children = { Text(assessment.Label, 16, weight: FontWeight.SemiBold) } };
        foreach (var finding in assessment.Findings)
            findings.Children.Add(Panel(Text($"{finding.Title}\n{finding.Reason}\n{finding.Advice}\n{finding.Unchecked}", wrap: true)));
        var details = Section("Technische Einzelheiten", Text(reader is null ? "Keine Nachricht geprüft." :
            $"SPF · {reader.Analysis.SpfClaim}\nDKIM · {reader.Analysis.DkimClaim}\nDMARC · {reader.Analysis.DmarcClaim}\n{reader.Analysis.AuthenticationHeaderSource}",
            wrap: true));
        details.IsExpanded = false;
        findings.Children.Add(details);
        findings.Children.Add(Text(string.Join("\n", assessment.Limitations.Append("Die Prüfung ist lokal. Unauffällige Regeln bestätigen weder Identität noch Unbedenklichkeit.")), wrap: true));
        await ShowProtectionDialogAsync(owner, "Lokaler Phishing-Schutz", ComposeScroll(findings));
    }

    private Task ShowProtectionDialogAsync(Window owner, string title, Control body)
    {
        var dialog = ComposeDialog("SaarOSS Mail · " + title, 700, 515);
        var close = Button("Schließen", "Zur vorherigen Ansicht zurückkehren.", () => Run(dialog.Close));
        close.IsCancel = true;
        dialog.Content = StackGrid("*,Auto", body, Actions(close));
        ((Control)dialog.Content).Margin = new Thickness(14);
        return dialog.ShowDialog(owner);
    }

    private async Task ShowMessageLinksAsync(Window owner, ReaderSecurity? reader)
    {
        if (reader?.Links is not { Count: > 0 } links)
        {
            await ComposeMessageAsync(owner, "SaarOSS Link-Wächter", "Für die geöffnete Nachricht sind keine Linkziele erfasst. Öffne bei Bedarf zuerst eine lesbare Nachricht.");
            return;
        }
        var dialog = ComposeDialog("SaarOSS Mail · Link-Wächter", 740, 570);
        var list = new ListBox { ItemsSource = links.Select(item => Text($"{(item.Risk == LinkRisk.None ? "ⓘ" : "⚠")} {item.Domain} · {DisplayAddress(item.VisibleText)}")).ToArray() };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var address = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 112 };
        Configure(address, "Vollständige Zieladresse", "Unsichtbare Steuerzeichen werden als Unicode-Code dargestellt.");
        var note = Text("", 12, "Muted", wrap: true);
        UrlInspectionResult? Selected() => list.SelectedIndex >= 0 ? links[list.SelectedIndex] : null;
        var copy = Button("Adresse kopieren", "Die ausgewählte vollständige Adresse in die Zwischenablage kopieren.", async () =>
        {
            if (Selected() is { } item && dialog.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(item.OriginalAddress);
        });
        var open = Button("Im Browser öffnen …", "Eine zulässige Webadresse erst nach ausdrücklicher Bestätigung übergeben.", async () =>
        {
            if (Selected() is not { CanOpen: true } item || !SafeMailHtml.TryLink(item.OriginalAddress, out var validated)) return;
            if (await ComposeConfirmAsync(dialog, "Internetadresse öffnen", "Der Browser würde diese Adresse öffnen und könnte Weiterleitungen folgen.\n\n" +
                DisplayAddress(validated), "Im Browser öffnen") && dialog.Launcher is { } launcher)
                await launcher.LaunchUriAsync(new Uri(validated));
        });
        Configure(list, "Erkannte Internetadressen", "Ein Ziel auswählen. Die Auswahl ruft keinen Internetdienst auf.");
        list.SelectionChanged += (_, _) =>
        {
            if (Selected() is not { } item) return;
            address.Text = DisplayAddress(item.OriginalAddress);
            note.Text = $"Sichtbarer Linktext · {DisplayAddress(item.VisibleText)}\nDomain · {item.Domain}\nWeiterleitungsparameter · {DisplayAddress(item.RedirectParameters)}" +
                $"\n{string.Join("\n", item.Findings)}\nDie lokale Prüfung verifiziert keine Weiterleitungsziele und gibt keine Sicherheitsgarantie.";
            open.IsEnabled = item.CanOpen && SafeMailHtml.TryLink(item.OriginalAddress, out _);
        };
        SetActionContext(list, copy, open);
        SelectContextRow(list);
        AddComposeTextMenu(address);
        list.SelectedIndex = 0;
        var close = Button("Schließen", "Den Link-Wächter schließen.", () => Run(dialog.Close));
        close.IsCancel = true;
        dialog.Content = StackGrid("*,Auto,Auto,Auto", list, address,
            new ScrollViewer { MaxHeight = 145, Content = note, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, ComposeBar(copy, open, close));
        ((Control)dialog.Content).Margin = new Thickness(14);
        await dialog.ShowDialog(owner);
    }

    private static string DisplayAddress(string value) => string.Concat(value.EnumerateRunes().Select(rune =>
        System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
            ? $"[U+{rune.Value:X4}]" : rune.ToString()));
}
