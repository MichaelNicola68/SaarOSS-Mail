#!/bin/sh
set -eu
umask 077

directory=${1:-.}
if [ "$#" -gt 1 ] || [ ! -d "$directory" ]; then
    printf '%s\n' 'Aufruf: sh diagnose.sh [vorhandener Ausgabeordner]' >&2
    exit 2
fi
report=$(mktemp "$directory/SaarOSS-Pruefbericht.XXXXXXXX")

{
    printf '%s\n\n' 'SaarOSS Mail Avalonia · Lokaler Prüfbericht für Linux Mint'
    system=$(sed -nE 's/^ID="?([a-z0-9._-]+)"?$/\1/p' /etc/os-release 2>/dev/null | head -n 1)
    os_version=$(sed -nE 's/^VERSION_ID="?([0-9.]+)"?$/\1/p' /etc/os-release 2>/dev/null | head -n 1)
    architecture=$(uname -m)
    case "${XDG_SESSION_TYPE-}" in
        x11|wayland) session=$XDG_SESSION_TYPE ;;
        *) session='unbekannt' ;;
    esac
    printf 'System %s %s · %s · Sitzung %s\n' "${system:-unbekannt}" "${os_version:-unbekannt}" "$architecture" "$session"

    package=$(dpkg-query -W -f='${db:Status-Status} ${Version}\n' saaross-mail-avalonia 2>/dev/null || :)
    case "$package" in
        'installed '*) printf 'SaarOSS-DEB installiert, Version %s\n' "${package#installed }" ;;
        *) printf '%s\n' 'SaarOSS-DEB ist nicht vollständig installiert.' ;;
    esac
    if [ -x /opt/saaross-mail-avalonia/SaarOSS.Mail.Desktop.Avalonia ]; then
        printf '%s\n' 'Startdatei unter /opt vorhanden und ausführbar.'
    else
        printf '%s\n' 'Startdatei unter /opt fehlt oder ist nicht ausführbar. Eine portable Kopie wird separat geprüft.'
    fi
    if [ -f /usr/share/applications/de.saaross.MailAvalonia.desktop ]; then
        printf '%s\n' 'Systemweiter Menüeintrag vorhanden.'
    else
        printf '%s\n' 'Systemweiter Menüeintrag fehlt.'
    fi
    if command -v gdbus >/dev/null 2>&1; then
        service=$(gdbus call --session --timeout 3 --dest org.freedesktop.DBus \
            --object-path /org/freedesktop/DBus --method org.freedesktop.DBus.NameHasOwner \
            org.freedesktop.secrets 2>/dev/null || :)
        case "$service" in
            '(true,)') printf '%s\n' 'Secret Service ist in dieser Sitzung aktiv. Speichern und Wiederlesen separat prüfen.' ;;
            '(false,)') printf '%s\n' 'Secret Service ist derzeit nicht aktiv. Die Standardsammlung bitte in der grafischen Sitzung prüfen.' ;;
            *) printf '%s\n' 'Status des Secret Service war in dieser Sitzung nicht abfragbar.' ;;
        esac
    else
        printf '%s\n' 'Das Werkzeug gdbus ist für diese Statusabfrage nicht verfügbar.'
    fi
    printf '\n%s\n' 'Manuelle Prüfschritte mit synthetischen Testdaten'
    for step in 'Kontoeinrichtung' 'Secret Service und Kennwort nach Programm- und Rechnerneustart' \
        'IMAP, SMTP und TLS-Zertifikatsprüfung' 'Einzel- und Mehrfachauswahl sowie Rechtsklick' \
        'Spamordner und Papierkorb' 'Adressbuch und Kontaktgruppen' 'Editor und Signaturen' \
        'OpenPGP' 'Verschlüsselte Offline-Nachrichten' 'Nachrichtenregeln' \
        'Sicherung und Wiederherstellung' 'Aktualisierung und Deinstallation'
    do
        printf 'Offen · %s\n' "$step"
    done
} > "$report"

printf 'Lokaler Prüfbericht gespeichert unter %s\n' "$report"
