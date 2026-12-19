#!/bin/sh
# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
set -eu
umask 077

usage() {
    printf '%s\n' 'Aufruf: sh pruefung.sh [start | fortsetzen | bereinigen | status]'
}
operation=${1:-status}
if [ "$#" -gt 1 ]; then usage >&2; exit 2; fi
case "$operation" in
    start|fortsetzen|bereinigen|status) ;;
    --hilfe) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
esac
if [ "$(uname -s)" != Linux ] || [ "$(uname -m)" != x86_64 ] || [ "$(id -u)" -eq 0 ]; then
    printf '%s\n' 'NICHT AUSGEFÜHRT | Prüflauf | Linux x64 und ein normales Benutzerkonto sind erforderlich.' >&2
    exit 2
fi

package=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd -P)
check_manifest() {
    awk '
        NF != 2 || length($1) != 64 || $1 !~ /^[0-9a-fA-F]+$/ ||
        $2 !~ /^[a-zA-Z0-9_.\/-]+$/ || $2 ~ /(^|\/)\.{1,2}(\/|$)/ ||
        $2 ~ /^\// || seen[$2]++ { exit 1 }
        END { if (NR == 0) exit 1 }
    ' "$package/SHA256SUMS.txt" &&
        (cd -- "$package" && sha256sum --strict --status -c SHA256SUMS.txt)
}
if ! check_manifest; then
    printf '%s\n' 'FEHLGESCHLAGEN | Paketprüfung | Prüfsummenliste oder Paketinhalt weicht ab.' >&2
    exit 1
fi

private_directory() {
    [ -d "$1" ] && [ ! -L "$1" ] &&
        [ "$(stat -c '%u:%a' -- "$1")" = "$(id -u):700" ]
}
base="$HOME/.saaross-mail-linux-pruefung"
if [ ! -e "$base" ] && [ ! -L "$base" ]; then mkdir -m 700 -- "$base"; fi
if ! private_directory "$base"; then
    printf '%s\n' 'FEHLGESCHLAGEN | Prüfstand | Der lokale Ablageordner ist nicht privat oder wird umgeleitet.' >&2
    exit 1
fi
report=$(mktemp "$base/Pruefbericht.XXXXXXXX.txt")
say() { printf '%s\n' "$*" | tee -a "$report"; }
finish() {
    printf 'Lokaler Prüfbericht: %s\n' "$report"
}
trap finish EXIT
trap 'say "NICHT AUSGEFÜHRT | Abschluss | Lauf unterbrochen. Der vorhandene Prüfstand bleibt zur Bereinigung erhalten."; exit 130' INT HUP TERM
say 'SaarOSS Mail Avalonia 0.5.0-alpha2.1 · Lokale Mint-Prüfung'
say "$(date '+%Y-%m-%d %H:%M:%S %z')"
say 'BESTANDEN | Paketprüfung | Inhalt des Prüfpakets per SHA-256 abgeglichen.'
say 'Prüfbericht bleibt lokal. Kennwörter, OAuth-Token, private Schlüssel und Nachrichteninhalte werden nicht protokolliert.'

installed=$(dpkg-query -W -f='${db:Status-Status} ${Version}' saaross-mail-avalonia 2>/dev/null || :)
case "$installed" in
    'installed 0.5.0~alpha2.1-1') say 'BESTANDEN | Installierte SaarOSS-Version | DEB 0.5.0~alpha2.1-1 erkannt.' ;;
    'installed '*) say 'NICHT AUSGEFÜHRT | Versionszuordnung | Installiert ist eine andere Debian-Paketversion.' ;;
    *) say 'NICHT AUSGEFÜHRT | Versionszuordnung | Kein installiertes SaarOSS-DEB erkannt. Der Prüfer nutzt die mitgelieferten Bibliotheken von Alpha2.1.' ;;
esac
if [ "$operation" = status ]; then
    say 'NICHT AUSGEFÜHRT | Sicherheitsfälle | Statusmodus ohne Zugriffe auf Schlüsselspeicher und Prüfdaten.'
    exit 0
fi

if ! command -v flock >/dev/null 2>&1; then
    say 'NICHT AUSGEFÜHRT | Prüfstand | Das Systemwerkzeug flock ist nicht verfügbar.'
    exit 2
fi
exec 9< "$base"
if ! flock -n 9; then
    say 'NICHT AUSGEFÜHRT | Prüfstand | Eine andere Prüfung läuft bereits.'
    exit 2
fi
pointer="$base/aktiver-pruefstand"
if [ -L "$pointer" ]; then say 'FEHLGESCHLAGEN | Prüfstand | Umgeleitete Prüfkennung.'; exit 1; fi
if [ "$operation" != bereinigen ] && [ ! -x "$package/Laufzeit/LinuxPruefer" ]; then
    say 'NICHT AUSGEFÜHRT | Prüfprogramm | Die Startdatei ist nicht ausführbar. Archiv lokal auf einer Linux-Dateisystempartition entpacken.'
    exit 2
fi

case "$operation" in
    start)
        if [ -e "$pointer" ]; then say 'NICHT AUSGEFÜHRT | Prüfstand | Zuerst den vorhandenen Prüfstand fortsetzen oder bereinigen.'; exit 2; fi
        printf '%s' 'Der Test legt eigene synthetische Schlüsselbundeinträge und Prüfdateien an. Mit PRUEFEN bestätigen: '
        if ! read -r answer || [ "$answer" != PRUEFEN ]; then say 'NICHT AUSGEFÜHRT | Prüfstand | Keine Zustimmung.'; exit 0; fi
        id=$(tr -d '-' < /proc/sys/kernel/random/uuid)
        printf '%s\n' "$id" | grep -Eq '^[0-9a-f]{32}$' || exit 2
        mkdir -m 700 -- "$base/$id"
        (set -C; printf '%s\n' "$id" > "$pointer")
        ;;
    fortsetzen|bereinigen)
        if [ ! -f "$pointer" ] || [ "$(wc -c < "$pointer")" -ne 33 ]; then
            say 'NICHT AUSGEFÜHRT | Prüfstand | Keine gültige eigene Prüfkennung.'
            exit 2
        fi
        IFS= read -r id < "$pointer"
        if ! printf '%s\n' "$id" | grep -Eq '^[0-9a-f]{32}$' || ! private_directory "$base/$id"; then
            say 'FEHLGESCHLAGEN | Prüfstand | Die Kennung oder der isolierte Ordner ist ungültig.'
            exit 1
        fi
        if [ "$operation" = bereinigen ]; then
            printf '%s' 'Ausschließlich den eigenen Prüfstand und seine Schlüsselbundeinträge entfernen? Mit BEREINIGEN bestätigen: '
            if ! read -r answer || [ "$answer" != BEREINIGEN ]; then say 'NICHT AUSGEFÜHRT | Bereinigung | Keine Zustimmung.'; exit 0; fi
            if [ ! -e "$base/$id/saaross-pruefstand-0.5.0-alpha2.1" ] && rmdir -- "$base/$id" 2>/dev/null; then
                rm -- "$pointer"
                say 'BESTANDEN | Bereinigung | Leerer Prüfstand vor Start der Linux-Laufzeit entfernt.'
                exit 0
            fi
            if [ ! -x "$package/Laufzeit/LinuxPruefer" ]; then
                say 'NICHT AUSGEFÜHRT | Bereinigung | Der vorhandene Prüfstand benötigt die zugehörige Linux-Laufzeit.'
                exit 2
            fi
        fi
        ;;
esac

result=0
export DOTNET_EnableDiagnostics=0
export COMPlus_DbgEnableMiniDump=0
ulimit -c 0 2>/dev/null || :
"$package/Laufzeit/LinuxPruefer" "$operation" "$base/$id" "$package/Pruefdaten" >> "$report" 2>/dev/null || result=$?
if [ "$operation" = bereinigen ] && [ "$result" -eq 0 ] && [ ! -e "$base/$id" ]; then
    rm -- "$pointer"
fi
if [ "$result" -ne 0 ]; then
    say "FEHLGESCHLAGEN | Abschluss | Der Prüfer meldete Code $result. Einzelheiten stehen im Bericht, soweit der Prüfer gestartet wurde."
else
    say 'Prüflauf beendet. Ausstehende Schritte sind im Bericht vermerkt.'
fi
exit "$result"
