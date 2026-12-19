#!/bin/sh
set -eu

case "${1-}" in
    '') mode=--no-download ;;
    --mit-paketquellen) mode= ;;
    --pruefen) mode=pruefen ;;
    *) printf '%s\n' 'Aufruf: sh install.sh [--pruefen | --mit-paketquellen]' >&2; exit 2 ;;
esac
if [ "$#" -gt 1 ]; then exit 2; fi

cd "$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)"
set -- ./SaarOSS-Mail-*-Avalonia-linux-x64-pkg*.deb
if [ "$#" -ne 1 ] || [ ! -f "$1" ]; then
    printf '%s\n' 'Im USB-Ordner muss genau ein korrigiertes SaarOSS-DEB liegen.' >&2
    exit 1
fi
package=$1
if ! awk -v name="${package#./}" '
    NF != 2 || length($1) != 64 || $1 !~ /^[0-9a-fA-F]+$/ ||
    $2 !~ /^[A-Za-z0-9][A-Za-z0-9._-]*$/ || files[$2]++ { exit 1 }
    END { if (files[name] != 1) exit 1 }
' SHA256SUMS.txt; then
    printf '%s\n' 'Die Prüfsummenliste enthält keinen eindeutigen Eintrag für das ausgewählte Paket.' >&2
    exit 1
fi
sha256sum --strict -c SHA256SUMS.txt
if [ "$(dpkg --print-architecture)" != amd64 ] ||
   [ "$(dpkg-deb -f "$package" Architecture)" != amd64 ] ||
   [ "$(dpkg-deb -f "$package" Package)" != saaross-mail-avalonia ]; then
    printf '%s\n' 'Dieses Installationspaket benötigt Linux Mint x64 (amd64).' >&2
    exit 1
fi
version=$(dpkg-deb -f "$package" Version)
if ! dpkg --validate-version "$version"; then
    printf '%s\n' 'Die Paketversion ist ungültig.' >&2
    exit 1
fi
printf 'Geprüftes SaarOSS-Paket %s\n' "$version"
if [ "$mode" = pruefen ]; then
    printf '%s\n' 'Prüfmodus abgeschlossen. Es wurde nichts installiert.'
    exit 0
fi
status() {
    dpkg-query -W -f='${db:Status-Status} ${Version}' saaross-mail-avalonia 2>/dev/null || :
}
case "$(status)" in
    'installed '*)
        current=$(dpkg-query -W -f='${Version}' saaross-mail-avalonia)
        if dpkg --compare-versions "$version" lt "$current"; then
            printf 'Die installierte Version %s ist neuer als dieses USB-Paket.\n' "$current" >&2
            exit 1
        fi
        ;;
esac
if [ "$mode" = --no-download ]; then
    sudo apt-get --no-download --no-remove install "$package"
else
    sudo apt-get --no-remove install "$package"
fi
if [ "$(status)" != "installed $version" ]; then
    printf '%s\n' 'APT hat die vorgesehene Version nicht vollständig installiert. Prüfe seine Meldungen oder nutze das portable Paket.' >&2
    exit 1
fi
printf 'SaarOSS Mail %s ist installiert.\n' "$version"
