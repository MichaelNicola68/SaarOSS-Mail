# SaarOSS Mail Beta 3

SaarOSS Mail ist ein deutschsprachiger E-Mail-Client für Windows x64 und Linux Mint x64. Dieses Repository enthält den Quellstand der Avalonia-Ausgabe 0.9.0-beta3 unter GNU GPL Version 3.

## Downloads

**[Beta 3 herunterladen und Änderungen ansehen](https://github.com/MichaelNicola68/SaarOSS-Mail/releases/tag/v0.9.0-beta3)** · Updates für Windows x64 und Linux Mint x64, portable Pakete, Quellcode und Prüfsummen.

**Korrektur für den Spamordner.** Beta 3 gleicht beim Online-Öffnen die lokale Liste mit dem Server ab. So erscheinen neu eingegangene Spam-Mails auch dann, wenn noch ältere Kopien auf dem Gerät liegen. In einem leeren oder vollständig gelesenen Ordner verschwindet ein veralteter Zähler. [Änderungen und Update-Anleitung](docs/AVALONIA-0.9.0-beta3.md)

[Beta 2](https://github.com/MichaelNicola68/SaarOSS-Mail/releases/tag/v0.9.0-beta2) legt beim normalen Abruf verschlüsselte Offline-Kopien der geladenen Nachrichtentexte an. Beim Online-Wechsel zur nächsten geöffneten Mail wird die vorige als gelesen markiert. Linux Mint verwendet jetzt dasselbe Briefsymbol wie Windows.

[Beta 1 und PDF-Bedienungsanleitung](https://github.com/MichaelNicola68/SaarOSS-Mail/releases/tag/v0.9.0-beta1)

## Ein Blick in SaarOSS Mail

![SaarOSS Mail Beta 1 mit Posteingang und geöffneter Beispielnachricht](docs/bilder/beta1/01-Posteingang.png)

[Nachrichteneditor](docs/bilder/beta1/02-Nachricht-verfassen.png) · [Offline-Zentrum](docs/bilder/beta1/03-Offline-Zentrum.png) · [Dunkler Posteingang](docs/bilder/beta1/04-Posteingang-Dunkel.png)

Die Programmaufnahmen zeigen ein Demo-Postfach mit erfundenen Nachrichten.

## Aus dem Quellcode bauen

Die Beta verwendet .NET 10. Das Paket enthält die Projektsperrdateien und die Build- und Installationsskripte. Für die gemeinsame Paketierung sind Windows, PowerShell 7, das .NET-10-SDK und Python 3 vorgesehen. Für den Windows-Installer kommt Inno Setup hinzu.

    pwsh -NoProfile -File .\tools\Build-AvaloniaPakete.ps1

Gib für das Windows-Setup bei Bedarf den Parameter -IsccPath mit dem lokalen Pfad zu ISCC.exe an. Das Skript führt den Sicherheitsabgleich der Abhängigkeiten über die offiziellen Microsoft- und NuGet-Dienste aus. Ergebnisse liegen unter artifacts.

## Projekt

Michael Nicola leitet das Projekt. Lizenz und Hinweise zu Bibliotheken stehen in LICENSE und THIRD_PARTY_NOTICES.md.

[Projektseite SaarOSS.de](https://saaross.de)
