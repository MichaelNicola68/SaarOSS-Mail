// Copyright (C) 2026 Michael Nicola · SaarOSS.de
// SPDX-License-Identifier: GPL-3.0-only
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    // Die Titelzeile liest ausschließlich den letzten Zertifikatsbefund der laufenden Sitzung.
    private readonly StackPanel _certificates = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly TextBlock _connectionAccount = Text("", 12, "Muted");
    private Button? _connectionDetails;
    private (string, string, string, string)? _lastBadges;

    internal static (string Label, string Tone) LastCertificate(AccountConfig account, bool sending)
    {
        var protocol = sending ? "SMTP" : "IMAP";
        var state = TlsSecurityStatusStore.Get(account.Id, protocol);
        var host = sending ? account.SmtpHost : account.ImapHost;
        if (account.Paused || state is null || state.Protocol != protocol || state.AccountId != account.Id ||
            state.Port != (sending ? account.SmtpPort : account.ImapPort) ||
            state.Encryption != (sending ? account.SmtpSecurity : account.ImapSecurity) || string.IsNullOrWhiteSpace(host))
            return ("Ungeprüft", "Info");
        try
        {
            if (!string.Equals(state.Host, AccountManagement.Host(host), StringComparison.OrdinalIgnoreCase))
                return ("Ungeprüft", "Info");
        }
        catch (InvalidDataException) { return ("Ungeprüft", "Info"); }
        var advice = TlsAdvice(state, null, sending);
        var tone = TlsTone(state, null, advice.Status);
        return (tone switch
        {
            "Danger" => "Blockiert",
            "Success" => "Zertifikat geprüft",
            _ when state.TemporaryException => "Nur diese Sitzung",
            _ => "Prüfung beachten"
        }, tone);
    }

    private Button BuildConnectionBar()
    {
        _connectionAccount.MaxWidth = 162;
        var mode = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children = { _connection, _connectionAccount } };
        var body = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { mode, _certificates } };
        _certificates.VerticalAlignment = VerticalAlignment.Center;
        var details = Button("Verbindungsstatus", "Letzte Zertifikatsprüfung im Sicherheitszentrum anzeigen. Eine Anmeldung wird nicht geprüft.", ShowSecurityCenterAsync);
        details.Content = body;
        details.Padding = new Thickness(9,4);
        details.VerticalAlignment = VerticalAlignment.Center;
        BindBrush(details, BackgroundProperty, "Panel");
        _connectionDetails = details;
        Activated += (_, _) => RefreshConnectionBar();
        return details;
    }

    private void RefreshConnectionBar()
    {
        if (_connectionDetails is null || _closing) return;
        var account = _liveAccounts.FirstOrDefault(a => a.Id == _selectedAccountId && !a.Paused);
        var show = CanConnect && account is not null;
        _connectionAccount.IsVisible = CanConnect;
        _connectionAccount.Text = account?.DisplayName ?? "Kein aktives Konto";
        _certificates.IsVisible = show;
        if (!show || account is null)
        {
            _certificates.Children.Clear();
            _lastBadges = null;
            Configure(_connectionDetails, "Verbindungsstatus", _connection.Text + " · Sicherheitszentrum öffnen.");
            return;
        }
        var imap = LastCertificate(account, false);
        var smtp = LastCertificate(account, true);
        var key = (imap.Label, imap.Tone, smtp.Label, smtp.Tone);
        if (_lastBadges != key)
        {
            _lastBadges = key;
            _certificates.Children.Clear();
            _certificates.Children.Add(TlsBanner(imap.Tone, "Empfang · " + imap.Label));
            _certificates.Children.Add(TlsBanner(smtp.Tone, "Versand · " + smtp.Label));
        }
        Configure(_connectionDetails, "Verbindungsstatus",
            $"Letzter Zertifikatsbefund für {account.DisplayName}\nIMAP · {imap.Label}\nSMTP · {smtp.Label}\n" +
            "Keine Aussage zur Anmeldung oder Erreichbarkeit. Sicherheitszentrum öffnen.");
    }
}
