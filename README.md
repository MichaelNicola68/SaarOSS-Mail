# SaarOSS Mail Beta 1

SaarOSS Mail ist ein deutschsprachiger E-Mail-Client für Windows x64 und Linux Mint x64. Dieses Repository enthält den Quellstand der Avalonia-Ausgabe 0.9.0-beta1 unter GNU GPL Version 3.

## Downloads

Im Bereich **Releases** findest du das Windows-Installer-ZIP, die portable Windows-Ausgabe, das Linux-Mint-USB-ZIP mit DEB und TAR.GZ, die PDF-Anleitung und die SHA-256-Prüfsummen.

## Aus dem Quellcode bauen

Die Beta verwendet .NET 10. Das Paket enthält die Projektsperrdateien und die Build- und Installationsskripte. Für die gemeinsame Paketierung sind Windows, PowerShell 7, das .NET-10-SDK und Python 3 vorgesehen. Für den Windows-Installer kommt Inno Setup hinzu.

    pwsh -NoProfile -File .\tools\Build-AvaloniaPakete.ps1

Gib für das Windows-Setup bei Bedarf den Parameter -IsccPath mit dem lokalen Pfad zu ISCC.exe an. Das Skript führt den Sicherheitsabgleich der Abhängigkeiten über die offiziellen Microsoft- und NuGet-Dienste aus. Ergebnisse liegen unter artifacts.

## Projekt

Michael Nicola leitet das Projekt. Lizenz und Hinweise zu Bibliotheken stehen in LICENSE und THIRD_PARTY_NOTICES.md.

[Projektseite SaarOSS.de](https://saaross.de)
