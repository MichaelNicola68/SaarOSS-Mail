# SaarOSS Mail 0.9.0-beta2

## Änderungen seit Beta 1

- **Offline lesen nach dem normalen Abruf.** Beta 1 bot dafür einen eigenen Abgleich im Offline-Zentrum an. Beta 2 speichert die geladenen Nachrichtentexte beim regulären Abruf verschlüsselt auf dem Gerät. Sie erscheinen nach einem Neustart im normalen Posteingang und sind auch ohne Internet lesbar. Für bereits vorhandene Postfächer genügt der nächste reguläre Abruf.
- **Gelesen beim Wechsel.** Beim Online-Wechsel zu einer anderen Nachricht wird die zuvor angezeigte Nachricht als gelesen markiert. Die Einstellung findest du unter **Extras → Nachrichtenoptionen**.
- **Einheitliches Briefsymbol.** Unter Linux Mint verwendet SaarOSS Mail jetzt das Briefsymbol der Windows-Version.

Das Offline-Zentrum steht weiterhin für ganze Ordner, separat gespeicherte Anhänge und verschlüsselte Sicherungen zur Verfügung. Unter Linux Mint benötigt der verschlüsselte Speicher einen verfügbaren und entsperrten Systemschlüsselbund.

## Update einer vorhandenen Installation

- **Windows x64.** Beende SaarOSS Mail, entpacke die Setup-ZIP und starte die enthaltene EXE. Behalte den vorgeschlagenen bisherigen Installationsordner bei. Das Setup sichert die vorhandenen Programmdateien. Öffne anschließend das Programm über dein gewohntes Startsymbol.
- **Linux Mint x64.** Beende SaarOSS Mail und entpacke das Linux-USB-ZIP. Öffne den entpackten Hauptordner im Terminal und führe `sh install.sh` aus. Das DEB aktualisiert eine vorhandene DEB-Installation über dieselbe Paketkennung. Starte die App anschließend über das Mint-Menü.

Konten und Einstellungen werden aus dem bisherigen Benutzerprofil geladen. Öffne anschließend deinen Posteingang und wähle bei Bedarf **Alle Konten abrufen**, um die ersten Offline-Kopien anzulegen.

## Portabel starten

Entpacke das Betriebssystempaket vollständig in seinen eigenen Ordner. Öffne unter Windows die Datei `SaarOSS.Mail.Desktop.Avalonia.exe`. Unter Linux Mint enthält das USB-ZIP zusätzlich ein TAR.GZ mit den erforderlichen Ausführungsrechten. Daraus startest du `SaarOSS.Mail.Desktop.Avalonia` im entpackten Ordner.
