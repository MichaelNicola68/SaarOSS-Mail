# SaarOSS Mail Avalonia unter Linux Mint x64 installieren

Entpacke das ZIP und kopiere den Hauptordner **SaarOSS-Mail-Linux** auf den USB-Stick. Öffne den Ordner im Dateimanager auf dem Mint-PC und wähle **Im Terminal öffnen**.

```sh
sh install.sh --pruefen
sh install.sh
```

Der erste Befehl überprüft die Prüfsummen, Paketkennung, Version und Architektur. Der zweite startet APT für das geprüfte DEB ohne Download und kontrolliert danach die tatsächlich installierte Paketversion. Falls Mint fehlende Abhängigkeiten meldet und du deine eingerichteten Paketquellen verwenden möchtest, führe `sh install.sh --mit-paketquellen` aus. [APT-Handbuch](https://manpages.ubuntu.com/manpages/noble/man8/apt-get.8.html)

Starte **SaarOSS Mail Avalonia** im Mint-Anwendungsmenü. Für eine Funktionsprüfung kannst du das getrennte Profil unten verwenden. Geschützte Kennwörter benötigen die entsperrte Standardsammlung des Secret Service in der grafischen Sitzung.

```sh
profil=$(tr -d '-' < /proc/sys/kernel/random/uuid)
/opt/saaross-mail-avalonia/SaarOSS.Mail.Desktop.Avalonia --pruefprofil "$profil"
```

## Portabler Start

Prüfe zuerst die Dateien. Entpacke dann das TAR.GZ über den Dateimanager in einen neuen, lokalen Testordner unter deinem Benutzerkonto. Der Ordner auf der lokalen Linux-Festplatte erhält die erforderlichen Ausführungsrechte. Starte die dort enthaltene Datei `SaarOSS.Mail.Desktop.Avalonia` als normaler Benutzer. Für ein getrenntes Profil verwende den obigen Aufruf mit dem portablen Startpfad.

```sh
sha256sum -c SHA256SUMS.txt
```

## Lokaler Prüfbericht

`sh diagnose.sh` schreibt in den aktuellen Ordner. `sh diagnose.sh "$HOME"` verwendet das eigene Benutzerverzeichnis. Der Bericht erfasst die Paketversion, Startdatei, Desktop-Eintrag, den Status des Secret Service und die offenen Prüfschritte. [Prüfplan](PRUEFPLAN.md)
