# SaarOSS Mail 0.9.0-beta3

## Was sich seit Beta 2 geändert hat

- **Spamordner eines Kontos.** In Beta 2 konnte neben „Spam“ eine blaue 2 stehen, während die Liste nur ältere, bereits gelesene Mails zeigte. Beim Öffnen im Online-Modus gleicht SaarOSS Mail den Ordner jetzt mit dem Server ab. Bereits gespeicherte Nachrichtentexte müssen dabei nicht erneut geladen werden.
- **Zähler für ungelesene Mails.** Wenn der Server die vollständige Liste mit Lesestatus liefert, richtet sich die Zahl nach diesen Nachrichten. Ist der Ordner leer oder alles gelesen, verschwindet die Zahl. Bei mehreren Seiten bleibt der Gesamtzähler erhalten. Über „Weitere laden“ erreichst du ältere Mails.
- **Gemeinsamer Smart-Ordner „Spam“.** Beim Öffnen werden die Spamordner der aktiven Konten abgeglichen. Der Offline-Modus zeigt weiterhin die gespeicherten Kopien ohne Serverzugriff.

Der Abgleich selbst löscht keine Nachrichten und markiert keine als gelesen. Für die Korrektur musst du weder dein Konto neu einrichten noch lokale Kopien entfernen.

## Update von Beta 2

- **Windows x64.** Beende SaarOSS Mail, entpacke die Datei mit dem Namensteil `Setup.zip` und starte die enthaltene EXE. Behalte den bisherigen Installationsordner bei.
- **Linux Mint x64.** Beende SaarOSS Mail und entpacke die Datei mit dem Namensteil `Linux-USB.zip`. Öffne den entpackten Hauptordner im Terminal und führe `sh install.sh` aus. Eine vorhandene DEB-Installation wird aktualisiert.

Deine Konten und Einstellungen werden aus dem bisherigen Benutzerprofil geladen. Öffne anschließend den Spamordner im Online-Modus. Lass den Abruf abschließen und prüfe die Liste mit dem Filter „Alle“ und leerem Suchfeld.

## Portabel starten

Entpacke das Betriebssystempaket vollständig in seinen eigenen Ordner. Öffne unter Windows die Datei `SaarOSS.Mail.Desktop.Avalonia.exe`. Unter Linux Mint enthält das USB-ZIP zusätzlich ein TAR.GZ mit den erforderlichen Ausführungsrechten. Daraus startest du `SaarOSS.Mail.Desktop.Avalonia` im entpackten Ordner.
