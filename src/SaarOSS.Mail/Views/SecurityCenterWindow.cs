// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Views;

/// <summary>Zeigt nur lokale Beobachtungen und Prüfungen, die in dieser Sitzung stattfanden.</summary>
public sealed class SecurityCenterWindow : Window
{
    private static readonly Brush Green = AppearanceTheme.Brush("Success");
    private static readonly Brush Orange = AppearanceTheme.Brush("Attention");
    private static readonly Brush Red = AppearanceTheme.Brush("Danger");
    private static readonly Brush Gray = AppearanceTheme.Brush("Unknown");

    private readonly AccountConfig? _account;
    private readonly MessageSecurityAnalysis? _message;
    private readonly PhishingAssessment _phishing;
    private readonly string? _updateFeedUrl;
    private readonly bool _signingKeyPresent;
    private readonly MailService _mail;
    private readonly DiagnosticLog _diagnostics;
    private readonly Action _openDiagnostics;
    private readonly Action _openLinkWatcher;
    private readonly Action _openAttachmentWatcher;
    private readonly StackPanel _cards = new();
    private readonly TextBlock _checkResult = new() { Text = "In dieser Sitzung noch nicht manuell geprüft.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), Margin = new Thickness(0, 7, 0, 0) };
    private Button _checkButton = null!, _smtpButton = null!, _cancelCheck = null!;
    private CancellationTokenSource? _runningCheck;
    private readonly string _lastFetch;
    private DateTimeOffset? _lastSuccessfulImapCheck;

    public SecurityCenterWindow(AccountConfig? account, MessageSecurityAnalysis? message, PhishingAssessment phishing,
        string? updateFeedUrl, bool signingKeyPresent, MailService mail, DiagnosticLog diagnostics,
        Action openDiagnostics, Action openLinkWatcher, Action openAttachmentWatcher, Action openPhishing, Action<Window> openPrivacy,
        string lastFetch = "Noch nicht bestätigt", Action<Window>? openContact = null)
    {
        _account = account;
        _lastFetch = lastFetch;
        Closing += (_, _) => _runningCheck?.Cancel();
        _message = message;
        _phishing = phishing;
        _updateFeedUrl = updateFeedUrl;
        _signingKeyPresent = signingKeyPresent;
        _mail = mail;
        _diagnostics = diagnostics;
        _openDiagnostics = openDiagnostics;
        _openLinkWatcher = openLinkWatcher;
        _openAttachmentWatcher = openAttachmentWatcher;

        Title = "SaarOSS Mail – Sicherheitszentrum";
        Width = 960;
        Height = 820;
        MinWidth = 680;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = AppearanceTheme.Brush("Canvas");

        var root = new DockPanel { Margin = new Thickness(18) };
        var header = BuildHeader(openPhishing, openPrivacy, openContact);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new Button { Content = "Schließen", MinWidth = 100, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Sicherheitszentrum schließen." };
        footer.Click += (_, _) => Close();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.Content = _cards;
        root.Children.Add(scroll);
        Content = root;
        RenderSections();
    }

    private UIElement BuildHeader(Action openPhishing, Action<Window> openPrivacy, Action<Window>? openContact)
    {
        var panel = new StackPanel { Margin = new Thickness(2, 0, 2, 13) };
        panel.Children.Add(new TextBlock { Text = "Sicherheitszentrum", FontSize = 23, FontWeight = FontWeights.Bold, Foreground = Brush("Ink") });
        panel.Children.Add(new TextBlock { Text = "Lokale Statusübersicht. Jeder Status gilt nur für die konkret beschriebene Schutzmaßnahme und ist keine allgemeine Sicherheitsgarantie.", TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), Margin = new Thickness(0, 4, 0, 0) });

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        _checkButton = new Button { Content = "↻  Jetzt überprüfen", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Lokale Schutzstatus aktualisieren und nur das aktive IMAP-Konto auf TLS und Anmeldung testen. Nachrichten werden nicht abgerufen oder verändert." };
        _checkButton.Click += async (_, _) => await RunCheckAsync();
        actions.Children.Add(_checkButton);
        _smtpButton = new Button { Content = "SMTP prüfen", IsEnabled = _account is not null,
            ToolTip = _account is null ? "Richte ein Konto ein, um SMTP prüfen zu können." : "DNS, TLS und Anmeldung des aktiven Versandkontos prüfen. Es wird keine Nachricht übergeben." };
        _smtpButton.Click += async (_, _) => await RunCheckAsync(smtp: true);
        actions.Children.Add(_smtpButton);
        _cancelCheck = ComposeUi.Button("Prüfung abbrechen", "Die laufende IMAP- oder SMTP-Prüfung abbrechen.", () => _runningCheck?.Cancel());
        _cancelCheck.Visibility = Visibility.Collapsed;
        actions.Children.Add(_cancelCheck);
        var diagnose = new Button { Content = "⚙  Fehlerdiagnose öffnen", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Das Fehler- und Aktualisierungszentrum mit bereinigten Diagnoseeinträgen öffnen." };
        diagnose.Click += (_, _) => { _openDiagnostics(); RenderSections(); };
        actions.Children.Add(diagnose);
        var linkWatcher = new Button { Content = "⌕  Link-Wächter öffnen", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Erkannte Nachrichtenlinks lokal untersuchen. Es werden keine Ziele abgerufen oder automatisch geöffnet." };
        linkWatcher.Click += (_, _) => _openLinkWatcher();
        actions.Children.Add(linkWatcher);
        var attachmentWatcher = new Button { Content = "▤  Anhang-Wächter öffnen", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Anlagen der ausgewählten Nachricht lokal untersuchen. Es erfolgen keine automatischen Downloads oder Dateistarts." };
        attachmentWatcher.Click += (_, _) => _openAttachmentWatcher();
        actions.Children.Add(attachmentWatcher);
        var phishing = new Button { Content = "⚑  Phishing-Schutz öffnen", ToolTip = "Lokale Warnhinweise, Prüfgrenzen und Empfehlungen zur ausgewählten Nachricht ansehen." };
        phishing.Click += (_, _) => openPhishing();
        actions.Children.Add(phishing);
        if (openContact is not null)
            actions.Children.Add(ComposeUi.Button("Kontakt-Wächter", "Lokale Adressvergleiche der aktuellen Nachricht ansehen.", () => openContact(this)));
        actions.Children.Add(ComposeUi.Button("Datenschutz-Zentrum", "Lokale Datenablage, Verbindungsarten und Grenzen der Anzeige öffnen.", () => openPrivacy(this)));
        var encryption = ComposeUi.Button("Verschlüsselungszentrum", "OpenPGP-Schutz, lokale Schlüssel und Fingerabdrücke verwalten.");
        encryption.Click += async (_, _) => await OpenPgpDesktop.OpenAsync(this);
        actions.Children.Add(encryption);
        actions.Children.Add(ComposeUi.Button("Offline-Zentrum", "Verschlüsselten Offline-Speicher und Synchronisierungsstatus ansehen.",
            () => OfflineDesktop.Open(this)));
        panel.Children.Add(actions);
        panel.Children.Add(_checkResult);
        return panel;
    }

    private async Task RunCheckAsync(bool smtp = false)
    {
        if (_runningCheck is not null) return;
        if (_account is null)
        {
            _checkResult.Text = "Kein E-Mail-Konto eingerichtet. Lokale Schutzstatus wurden aktualisiert; es wurde keine Netzwerkverbindung gestartet.";
            RenderSections();
            return;
        }

        using var session = new CancellationTokenSource();
        _runningCheck = session;
        _checkButton.IsEnabled = _smtpButton.IsEnabled = false;
        _cancelCheck.Visibility = Visibility.Visible;
        var protocol = smtp ? "SMTP" : "IMAP";
        _checkResult.Text = $"{protocol}-Diagnose läuft. Es werden keine Nachrichten gelesen, gesendet oder verändert …";
        try
        {
            var result = await _mail.CheckAccountEndpointAsync(_account, smtp, null, session.Token);
            if (!smtp && result.Authenticated == true) _lastSuccessfulImapCheck = result.Tested.ToLocalTime();
            _checkResult.Text = result.Summary(protocol);
            if (result.Authenticated != true) _diagnostics.Warning("Sicherheitszentrum/" + protocol, result.Detail);
        }
        catch (OperationCanceledException) { _checkResult.Text = "Verbindungsprüfung abgebrochen."; }
        catch (Exception error) { _checkResult.Text = UserMessageFormatter.ToGerman(error); }
        finally
        {
            _runningCheck = null;
            _checkButton.IsEnabled = _smtpButton.IsEnabled = true;
            _cancelCheck.Visibility = Visibility.Collapsed;
            RenderSections();
        }
    }

    private void RenderSections()
    {
        _cards.Children.Clear();
        var imap = _account is null ? null : TlsSecurityStatusStore.Get(_account.Id, "IMAP");
        var smtp = _account is null ? null : TlsSecurityStatusStore.Get(_account.Id, "SMTP");
        var isInspection = imap?.InspectionSuspected == true || smtp?.InspectionSuspected == true;

        AddSection("Verbindungsschutz", "◈", AccountStatus(_account, imap, smtp), ConnectionSummary(_account, imap, smtp),
            ConnectionDetails(_account, imap, smtp, isInspection) + "\n" + AccountDiagnosis(), CertificateChainDetails(imap, smtp));
        AddSection("Zertifikatsprüfung", "▣", CertificateStatus(imap, smtp), CertificateSummary(imap, smtp),
            CertificateDetails(imap, smtp), CertificateChainDetails(imap, smtp));
        var phishingStatus = _phishing.Status switch
        {
            PhishingStatus.Severe => Status.Red,
            PhishingStatus.Attention or PhishingStatus.Multiple or PhishingStatus.Incomplete => Status.Orange,
            PhishingStatus.NoLocalFindings or PhishingStatus.Informational => Status.Neutral,
            _ => Status.Gray
        };
        AddSection("Phishing-Schutz", _phishing.Symbol, phishingStatus, _phishing.Label,
            _phishing.Detail + "\n" + string.Join("\n", _phishing.Limitations),
            "Es erfolgt keine externe Reputationsabfrage. Authentifizierungsheader werden nicht als Nachweis gewertet.");
        AddSection("Tracking-Schutz", "◎", Status.Green, "HTML wird nicht ausgeführt; externe Ressourcen werden nicht geladen.",
            "HTML-Nachrichten werden sicher in Nurtext umgewandelt. Skripte, Trackingpixel und externe Bilder werden nicht dargestellt oder geladen.", "Sicherer Inhalt wird innerhalb der bestehenden Größenbegrenzung aus dem Nachrichtenserver gelesen.");
        AddSection("SaarOSS Link-Wächter", "↗", LinkStatus(_message), LinkSummary(_message),
            LinkDetails(_message), "Linkziele werden aus HTML nur extrahiert und lokal geprüft. Die Analyse stellt keine Verbindung zu den Zielservern her.");
        AddSection("Anhang-Wächter", "▤", Status.Gray, "Dateiinhalt und Virenscan sind noch nicht geprüft.",
            _message is null ? "Es ist keine Nachricht ausgewählt. Anhangsinhalte werden nicht automatisch geladen." : $"Für die ausgewählte Nachricht sind {_message.AttachmentCount} Anhang/Anhänge aufgeführt. Dateiinhalt und Dateisignatur wurden noch nicht geprüft.",
            WindowsAntivirusStatus.Describe() + " Die Liste stammt aus der IMAP-MIME-Struktur. Beim ausdrücklich gewählten Speichern prüft SaarOSS Dateiname, Signatur und SHA-256 lokal. Das ist kein Virenscan. Windows Attachment Manager kann lokale Vertrauensdienste einbeziehen, liefert aber kein verbindliches Scanurteil.");
        var smtpCheck = _account is null ? null : _mail.LastSmtpCheck(_account.Id);
        var lastSend = _account is null ? null : _mail.LastSubmission(_account.Id);
        var lastSendText = lastSend?.State switch
        {
            OutgoingState.Accepted when lastSend?.CopySaved == true => "Zuletzt: SMTP angenommen, Gesendet-Kopie bestätigt.",
            OutgoingState.Accepted => "Zuletzt: SMTP angenommen, Gesendet-Kopie nicht bestätigt.",
            OutgoingState.Uncertain => "Zuletzt: SMTP-Übergabestatus unklar.",
            OutgoingState.Editable => "Zuletzt: Nachricht wurde nicht an SMTP übergeben.",
            _ => "In dieser Sitzung wurde kein Versandstatus erfasst."
        };
        var shippingStatus = lastSend?.State == OutgoingState.Uncertain || lastSend is { State: OutgoingState.Accepted, CopySaved: false }
            ? Status.Orange : smtpCheck is null ? Status.Gray : smtpCheck.Authenticated == true ? Status.Neutral : Status.Orange;
        AddSection("Versand-Wächter", "➤", shippingStatus, (smtpCheck is null
                ? "SMTP in dieser Sitzung noch nicht geprüft." : $"SMTP-Prüfung vom {smtpCheck.Time:dd.MM.yyyy HH:mm:ss}.") + " " + lastSendText,
            (smtpCheck?.Detail ?? "Nutze „SMTP prüfen“, um TLS und Anmeldung zu testen.") + "\nVor dem Versand prüft der Editor Konto, Empfänger, Text und Anhänge und fragt einmalig nach der Freigabe.",
            "Die SMTP-Prüfung übergibt keine Nachricht. Die SMTP-Annahme und die IMAP-Kopie im Ordner „Gesendet“ sind getrennte Zustände.");
        AddSection("Datenschutz", "◉", Status.Neutral, "Speicherorte und Verbindungsarten im Datenschutz-Zentrum ansehen.",
            "SaarOSS Mail enthält keine Telemetrie oder externe KI-Analyse. Öffne das Datenschutz-Zentrum für die Übersicht über Entwürfe, Kennwortspeicher, Einstellungen und Mailserververbindungen.",
            "Das Datenschutz-Zentrum prüft bekannte lokale Pfade. Es misst keinen Netzwerkverkehr und öffnet weder Nachrichten noch Kennwörter.");
        AddSection("Aktualisierungsschutz", "↻", UpdateStatus(), UpdateSummary(),
            UpdateDetails(), "Es ist kein privater Signaturschlüssel in der Anwendung enthalten. Eine signierte Aktualisierung wurde hier nicht heruntergeladen.");
        AddSection("Systemdiagnose", DiagnosticSymbol(), DiagnosisStatus(), DiagnosisSummary(),
            DiagnosisDetails(), "Diagnoseeinträge werden aus dem lokalen, bereinigten Protokoll gelesen; es werden keine Logdaten übertragen.");
    }

    private void AddSection(string title, string glyph, Status status, string summary, string details, string technicalDetails)
    {
        var expander = new Expander { IsExpanded = false, Margin = new Thickness(0, 0, 0, 8), ToolTip = $"„{title}“-Bereich auf- oder zuklappen." };
        var header = new StackPanel { Margin = new Thickness(1, 1, 1, 1) };
        var firstLine = new DockPanel();
        var state = new TextBlock { Text = StatusLabel(status), Foreground = StatusBrush(status), FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right, MinWidth = 72 };
        DockPanel.SetDock(state, Dock.Right);
        firstLine.Children.Add(state);
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
        titleLine.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 17, Foreground = Brush("AccentInk"), Width = 28, VerticalAlignment = VerticalAlignment.Center });
        titleLine.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brush("Ink"), VerticalAlignment = VerticalAlignment.Center });
        firstLine.Children.Add(titleLine);
        header.Children.Add(firstLine);
        header.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), FontSize = 11, Margin = new Thickness(29, 3, 0, 0) });
        expander.Header = header;

        var body = new StackPanel { Margin = new Thickness(29, 6, 3, 2) };
        body.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, Foreground = Brush("Ink"), FontSize = 12 });
        if (!string.IsNullOrWhiteSpace(technicalDetails))
        {
            var technical = new Expander { Header = "Technische Einzelheiten", IsExpanded = false, FontSize = 11, Foreground = Brush("Muted"), Margin = new Thickness(0, 7, 0, 0), ToolTip = "Technische Zusatzinformationen ein- oder ausblenden. Der Bereich ist standardmäßig geschlossen." };
            technical.Content = new TextBlock { Text = technicalDetails, TextWrapping = TextWrapping.Wrap, Foreground = Brush("Muted"), Margin = new Thickness(0, 5, 0, 2), FontSize = 10 };
            body.Children.Add(technical);
        }
        expander.Content = new Border { Background = AppearanceTheme.Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1, 0, 1, 1), CornerRadius = new CornerRadius(0, 0, 8, 8), Padding = new Thickness(12, 7, 12, 10), Child = body };
        _cards.Children.Add(new Border { Background = AppearanceTheme.Brush("Panel"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 9, 11, 9), Child = expander });
    }

    private string AccountDiagnosis()
    {
        if (_account is null) return "";
        var imap = _mail.LastConnectionCheck(_account.Id, "IMAP");
        var smtp = _mail.LastConnectionCheck(_account.Id, "SMTP");
        var lastFailure = _mail.LastConnectionFailure(_account.Id);
        var oauth = _account.Authentication == AccountAuthentication.OAuth ? "OAuth 2.0. Der Anmeldestatus wird getrennt für IMAP und SMTP ausgewiesen." :
            "Dieses Konto verwendet keine OAuth-Anmeldung.";
        return $"Letzter erfolgreicher Nachrichtenabruf: {_lastFetch}\n{imap?.Summary("IMAP") ?? "IMAP-Diagnose ungeprüft."}\n" +
            $"{smtp?.Summary("SMTP") ?? "SMTP-Diagnose ungeprüft."}\n{oauth}\n" +
            (lastFailure is null ? "Noch kein Verbindungsfehler in dieser Sitzung erfasst." : $"Letzter bekannter Verbindungsfehler: {lastFailure.Detail}");
    }

    private string ConnectionSummary(AccountConfig? account, TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp) => account is null
        ? "Kein Konto eingerichtet; Verbindungen wurden nicht geprüft."
        : $"Letzte akzeptierte TLS-Verbindung · IMAP: {Format(imap?.LastSuccessfulTlsConnection)} · SMTP: {Format(smtp?.LastSuccessfulTlsConnection)}";

    private string ConnectionDetails(AccountConfig? account, TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp, bool inspection) => account is null
        ? "Richte ein Konto ein, um dessen Verbindungsstatus anzuzeigen."
        : $"Aktives Konto: {account.DisplayName} ({account.Email})\nIMAP-Server: {account.ImapHost}:{account.ImapPort} · {(account.ImapSecurity == MailEncryption.Tls ? "TLS ab Verbindungsbeginn" : "STARTTLS erforderlich")}\nSMTP-Server: {account.SmtpHost}:{account.SmtpPort} · {(account.SmtpSecurity == MailEncryption.Tls ? "TLS ab Verbindungsbeginn" : "STARTTLS erforderlich")}\nIMAP-Zertifikat: {imap?.ValidationResult ?? "Noch nicht geprüft"}\nSMTP-Zertifikat: {smtp?.ValidationResult ?? "Noch nicht geprüft"}\n{(inspection ? "Achtung: Die Zertifikatskette enthält einen Hinweis auf mögliche TLS-Inspektion. Der Ausstellername löst keine automatische Zulassung aus." : "Kein bekannter AVG-Inspektionsmarker wurde in der gespeicherten Kette erkannt; dies schließt andere Inspektionssoftware nicht aus.")}\n{Suggestions(imap, smtp, inspection)}";

    private static string CertificateSummary(TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp)
    {
        if (imap is null && smtp is null) return "Noch keine Zertifikatsprüfung für das aktive Konto aufgezeichnet.";
        if (imap?.InspectionSuspected == true || smtp?.InspectionSuspected == true) return "Mögliche lokale TLS-Inspektion erkannt; der Ausstellername allein gilt nicht als Vertrauensnachweis.";
        if (imap is { Accepted: false } || smtp is { Accepted: false }) return "Eine Zertifikatsprüfung wurde abgelehnt; die Verbindung bleibt blockiert.";
        if (imap?.TemporaryException == true || smtp?.TemporaryException == true) return "Eine Verbindung wurde ausdrücklich für diese Sitzung zugelassen. Der Sperrstatus bleibt ungeklärt.";
        return "Status wird anhand der Windows-Zertifikatskette und der aktiven MailKit-Prüfregeln angezeigt.";
    }

    private static string CertificateDetails(TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp) =>
        Endpoint("IMAP", imap) + "\n" + Endpoint("SMTP", smtp) + "\n\n" + Suggestions(imap, smtp, imap?.InspectionSuspected == true || smtp?.InspectionSuspected == true);

    private static string CertificateChainDetails(TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp) =>
        Chain("IMAP", imap) + "\n" + Chain("SMTP", smtp);

    private static string Endpoint(string protocol, TlsEndpointSecurityState? state) => state is null
        ? $"{protocol}: Noch nicht geprüft."
        : $"{protocol} {state.Host}:{state.Port}\nErgebnis: {state.ValidationResult}\nAussteller des Serverzertifikats: {state.Issuer}\nGültig: {state.ValidFrom} bis {state.ValidUntil}\nSHA-256: {state.Sha256Fingerprint}\nSperrprüfung: {state.RevocationResult}\nZertifikatsprüfung: {state.LastCertificateCheck.ToLocalTime():dd.MM.yyyy HH:mm:ss}\n{state.InspectionAssessment}\nKettenfehler: {string.Join(" · ", state.ChainErrors.DefaultIfEmpty("Keine gemeldet"))}";

    private static string Chain(string protocol, TlsEndpointSecurityState? state) => state is null
        ? $"{protocol}-Zertifikatskette: nicht aufgezeichnet."
        : $"{protocol}-Zertifikatskette:\n" + (state.ChainDetails.Length == 0 ? "Keine Kettenelemente verfügbar." : string.Join("\n\n", state.ChainDetails));

    private static string Suggestions(TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp, bool inspection)
    {
        var failed = new[] { imap, smtp }.Where(state => state is { Accepted: false }).ToArray();
        var suggestions = new List<string>();
        if (failed.Any(state => state!.ValidationResult.Contains("abgelaufen", StringComparison.OrdinalIgnoreCase)))
            suggestions.Add("Vorschlag: Datum und Uhrzeit prüfen und den Mailanbieter über ein abgelaufenes Serverzertifikat informieren.");
        if (failed.Any(state => state!.ValidationResult.Contains("Servername", StringComparison.OrdinalIgnoreCase)))
            suggestions.Add("Vorschlag: Serveradresse mit den offiziellen Einstellungen des Mailanbieters vergleichen. Eine Namensabweichung nicht bestätigen.");
        if (failed.Any(state => state!.ValidationResult.Contains("widerrufen", StringComparison.OrdinalIgnoreCase)))
            suggestions.Add("Vorschlag: Verbindung nicht fortsetzen; Mailanbieter oder Netzwerkverantwortliche kontaktieren.");
        if (failed.Any(state => state!.StatusFlags.Any(flag => (flag & (System.Security.Cryptography.X509Certificates.X509ChainStatusFlags.RevocationStatusUnknown | System.Security.Cryptography.X509Certificates.X509ChainStatusFlags.OfflineRevocation)) != 0)))
            suggestions.Add("Vorschlag: Netzwerk, Systemzeit, Proxy und Sperrserver-Erreichbarkeit prüfen. Die Zertifikatsprüfung bleibt aktiv.");
        if (failed.Any(state => state!.ValidationResult.Contains("nicht vertrauenswürdig", StringComparison.OrdinalIgnoreCase)))
            suggestions.Add("Vorschlag: Zertifikatskette und installierte Stammzertifikate prüfen lassen. Keine unbekannte Stammzertifizierungsstelle hinzufügen.");
        if (inspection)
            suggestions.Add("Bei einem AVG-Namenshinweis kann eine lokale HTTPS-/Mailprüfung beteiligt sein. Nicht anhand des Namens freigeben und den Schutz nicht automatisch abschalten. Prüfe die installierten Zertifikate und AVG-Einstellungen; vergleiche die Kette nur über einen vertrauenswürdigen, direkten Netzwerkweg.");
        return suggestions.Count == 0 ? "Lösungsvorschlag: Bei einer späteren Abweichung die offizielle Serverkonfiguration des Mailanbieters und die Windows-Zertifikatsdetails prüfen." : string.Join("\n", suggestions);
    }

    private static Status LinkStatus(MessageSecurityAnalysis? message) => message is null ? Status.Gray : message.SuspiciousUrlNotes.Length > 0 ? Status.Orange : Status.Gray;

    private static string LinkSummary(MessageSecurityAnalysis? message) => message is null
        ? "Keine Nachricht lokal untersucht; Linkziele werden nie automatisch geöffnet."
        : $"{message.OriginalHtmlLinks.Length + message.VisibleUrls.Length} Link(s) lokal erfasst · {message.SuspiciousUrlNotes.Length} Musterhinweise · keine externe Prüfung.";

    private static string LinkDetails(MessageSecurityAnalysis? message)
    {
        if (message is null) return "Wähle eine Nachricht und öffne den Link-Wächter, um erkannte Adressen lokal zu untersuchen.";
        var notes = message.SuspiciousUrlNotes.Length == 0 ? "Keine der begrenzten lokalen Warnregeln traf zu; das ist keine Aussage, dass ein Link sicher ist." : string.Join("\n• ", message.SuspiciousUrlNotes);
        return $"Es wurden {message.OriginalHtmlLinks.Length + message.VisibleUrls.Length} Link(s) erfasst. Vollständige Linktexte, Ziele, Domains und erkennbare Weiterleitungsparameter im Link-Wächter anzeigen.\n\nLokale Hinweise:\n• {notes}\n\nEs werden keine Server kontaktiert. Unauffällige Regeln sind keine Sicherheitsgarantie.";
    }

    private Status UpdateStatus() => string.IsNullOrWhiteSpace(_updateFeedUrl) || !_signingKeyPresent ? Status.Gray : Status.Orange;
    private string UpdateSummary() => string.IsNullOrWhiteSpace(_updateFeedUrl) ? "Kein Update-Server eingerichtet; automatische Prüfung ist nicht aktiv." : !_signingKeyPresent ? "Update-Adresse vorhanden, öffentlicher Signaturschlüssel fehlt." : "Update-Adresse und öffentlicher Schlüssel vorhanden; keine aktuelle Signaturprüfung behauptet.";
    private string UpdateDetails() => string.IsNullOrWhiteSpace(_updateFeedUrl) ? "Aktualisierungen werden nicht automatisch abgerufen. Ein Update-Server kann erst nach Einrichtung einer echten HTTPS-Adresse aktiviert werden." : $"Update-Adresse: {_updateFeedUrl}\nÖffentlicher Schlüssel vorhanden: {_signingKeyPresent}\nKeine Aktualisierung wurde durch das Sicherheitszentrum heruntergeladen.";

    private IReadOnlyList<DiagnosticEntry> NotableEntries() => _diagnostics.GetRecentEntries().Where(entry => entry.Level is "WARNUNG" or "FEHLER").ToArray();

    private Status DiagnosisStatus()
    {
        var entries = NotableEntries();
        if (entries.Any(entry => entry.Timestamp >= App.SessionStartedAt)) return Status.Red;
        if (entries.Count > 0 && _lastSuccessfulImapCheck is null) return Status.Orange;
        return Status.Green;
    }

    private string DiagnosticSymbol() => DiagnosisStatus() == Status.Red ? "⚠" : "⚙";

    private string DiagnosisSummary()
    {
        var entries = NotableEntries();
        var current = entries.Count(entry => entry.Timestamp >= App.SessionStartedAt);
        var previous = entries.Count - current;
        if (entries.Count == 0) return "Keine gespeicherten Warnungen oder Fehler vorhanden.";
        if (current > 0) return $"{current} Warnung(en) oder Fehler in dieser Sitzung; aktuelle Prüfung erforderlich.";
        return _lastSuccessfulImapCheck is null
            ? $"{previous} historische Warnungen/Fehler; seit Programmstart nicht erneut geprüft."
            : $"{previous} frühere Einträge; der aktuelle IMAP-Test war erfolgreich. Alte Protokolleinträge bleiben erhalten.";
    }

    private string DiagnosisDetails()
    {
        var entries = NotableEntries();
        if (entries.Count == 0) return "Das aktuelle lokale Diagnoseprotokoll enthält keine Warnungen oder Fehler. Dies ist keine Aussage über den allgemeinen Zustand des Geräts.";
        var revocation = entries.Count(entry => ContainsAny(entry.Message, "Sperrfunktion", "Sperrprüfung", "Sperrstatus"));
        var authentication = entries.Count(entry => ContainsAny(entry.Message, "Anmeldung am Mailserver ist fehlgeschlagen", "AuthenticationException"));
        var other = entries.Count - revocation - authentication;
        var current = entries.Count(entry => entry.Timestamp >= App.SessionStartedAt);
        var builder = new List<string>
        {
            $"Gesamt: {entries.Count} gespeicherte Warnungen/Fehler; {current} davon seit Beginn dieser Programmsitzung.",
            $"Zertifikats-Sperrprüfung/TLS: {revocation} Einträge.",
            $"Anmeldung: {authentication} Einträge.",
            $"Andere Kategorien: {other} Einträge."
        };
        if (current == 0)
            builder.Add(_lastSuccessfulImapCheck is null
                ? "Einträge aus früheren Sitzungen sind historische Meldungen. Ihr heutiger Zustand ist noch nicht geprüft."
                : $"Der manuelle IMAP-Verbindungstest war am {_lastSuccessfulImapCheck:dd.MM.yyyy HH:mm:ss} erfolgreich. Dies prüft nur IMAP, nicht SMTP, und entfernt oder verändert keine historischen Protokolleinträge.");
        else builder.Add("Einträge seit dem Start gelten als aktuelle Hinweise, bis eine passende erneute Prüfung Erfolg meldet.");
        builder.Add("Als behoben bestätigt: 0. Die gespeicherten Fehlereinträge enthalten keine eindeutige Konto- oder Endpunktkennung und werden deshalb nicht automatisch einem erfolgreichen Test zugeordnet.");
        builder.Add("Öffne „Fehlerdiagnose“, um die bereinigten Protokollmeldungen einzusehen. Inhalte von Nachrichten und Kennwörter werden nicht protokolliert.");
        return string.Join("\n", builder);
    }

    private static bool ContainsAny(string value, params string[] fragments) => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    private static Status AccountStatus(AccountConfig? account, TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp)
    {
        if (account is null) return Status.Gray;
        if (imap is { Accepted: false } || smtp is { Accepted: false }) return Status.Red;
        if (imap?.TemporaryException == true || smtp?.TemporaryException == true || imap?.InspectionSuspected == true || smtp?.InspectionSuspected == true) return Status.Orange;
        if (imap?.LastSuccessfulTlsConnection is not null && smtp?.LastSuccessfulTlsConnection is not null) return Status.Green;
        return Status.Orange;
    }

    private static Status CertificateStatus(TlsEndpointSecurityState? imap, TlsEndpointSecurityState? smtp)
    {
        if (imap is { Accepted: false } || smtp is { Accepted: false }) return Status.Red;
        if (imap is null && smtp is null) return Status.Gray;
        if (imap?.TemporaryException == true || smtp?.TemporaryException == true || imap?.InspectionSuspected == true || smtp?.InspectionSuspected == true) return Status.Orange;
        if (imap?.Accepted == true && smtp?.Accepted == true) return Status.Green;
        return Status.Orange;
    }

    private static string Format(DateTimeOffset? timestamp) => timestamp?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "Noch nicht geprüft";
    private static string BrushName(Status status) => status switch { Status.Green => "aktiv", Status.Orange => "Aufmerksamkeit", Status.Red => "Problem", Status.Neutral => "lokal geprüft", _ => "nicht geprüft" };
    private static string StatusLabel(Status status) => status switch { Status.Green => "● Aktiv", Status.Orange => "▲ Aufmerksamkeit", Status.Red => "■ Problem", Status.Neutral => "ⓘ Lokal geprüft", _ => "○ Nicht geprüft / nicht verfügbar" };
    private static Brush StatusBrush(Status status) => status switch { Status.Green => Green, Status.Orange => Orange, Status.Red => Red, _ => Gray };
    private static Brush Brush(string role) => AppearanceTheme.Brush(role);
    private enum Status { Green, Orange, Red, Gray, Neutral }
}
