// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private bool _connectionUnavailable;
    private string? _offlineActivity;
    private DateTimeOffset? _offlineLastConfirmed;

    private void UpdateReaderIdle()
    {
        if (ReaderSubject is null || _selectedMessage is not null) return;
        var (title, details) = _accounts.Count == 0 ? ("Noch kein E-Mail-Konto eingerichtet", "Richte ein Konto ein, um Nachrichten zu lesen.") :
            _navigationLoad is not null || _smartLoad is not null || _refreshInProgress ? ("Nachrichten werden geladen", "Warte auf die Nachrichtenübersicht.") :
            _selectedAccount is null && !InSmartFolder && !_offlineLookup ? ("Kein Ordner ausgewählt", "Wähle links einen Ordner eines aktiven Kontos.") :
            _readingOffline && _messages.Count == 0 ? ("Keine lokale Nachricht verfügbar", "Wähle einen zuvor synchronisierten Ordner oder prüfe den Speicher im Offline-Zentrum.") :
            _connectionUnavailable && _messages.Count == 0 ? ("Nachrichten konnten nicht geladen werden", "Prüfe die Verbindung und rufe den Ordner erneut ab.") :
            _mailboxValidity != 0 && _messages.Count == 0 && !InSmartFolder ? ("Der Ordner enthält keine Nachrichten", "Wähle bei Bedarf einen anderen Ordner.") :
            ("Wähle eine Nachricht aus, um sie zu lesen.", "");
        ReaderSubject.Text = title;
        ReaderBody.Text = details;
    }

    private void UpdateConnectionCaption()
    {
        if (ConnectionLabel is null || ConnectionLastSuccess is null) return;
        var active = _selectedAccount is { } account ? FindNavigationItem(account) : null;
        var result = Services.OfflineNetwork.IsOffline ? "Manuell offline" : _offlineActivity ?? (
            _refreshInProgress || _navigationLoad is not null || _smartLoad is not null ? "Nachrichtenabruf läuft" :
            _readingOffline && _connectionUnavailable ? "Verbindung nicht verfügbar · lokale Kopien" :
            _readingOffline ? "Lokaler Datenstand · möglicherweise veraltet" :
            _connectionUnavailable || active?.StateLabel == "Verbindungsproblem" ? "Verbindungsfehler" : "Online-Modus");
        ConnectionLabel.Text = result;
        var last = _readingOffline || Services.OfflineNetwork.IsOffline ? _offlineLastConfirmed :
            _selectedAccount is { } selected ? _lastFetched.TryGetValue(selected.Id, out var time) ? time : (DateTimeOffset?)null :
            _lastFetched.Values.Select(time => (DateTimeOffset?)time).Max();
        ConnectionLastSuccess.Text = last.HasValue
            ? $"{(_readingOffline || Services.OfflineNetwork.IsOffline ? "Letzter Abgleich" : "Letzter Abruf")}: {last.Value.ToLocalTime():g}"
            : "Letzter Abruf oder Abgleich ungeprüft";
    }

    private async void FavoritesPanel_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _mailPreferences.FavoritesExpanded == FavoritesPanel.IsExpanded) return;
        _mailPreferences = _mailPreferences with { FavoritesExpanded = FavoritesPanel.IsExpanded };
        try { await _mailPreferencesStore.SaveAsync(_mailPreferences); }
        catch (Exception) { _diagnostics.Warning("Favoriten", "Die Anzeigeeinstellung konnte nicht gespeichert werden."); }
    }
}
