# SaarOSS Mail 0.5.0-alpha2.1 unter Windows x64 prüfen – Prüfpaket v2

Entpacke das Archiv vollständig. Öffne **Pruefung-starten.bat**. Die Skripte verwenden die normale Windows-Ausführungsrichtlinie. Falls sie das Starten blockiert, bleibt die Prüfung offen. Eine zugelassene Ausführung kann über die zuständige Administration geklärt werden.

Für die Netzwerk- und NuGet-Prüfung prüft das Skript die SHA-256-Prüfsummen des gesamten entpackten Pakets. Für die Installationsprüfung verifiziert es alle dafür verwendeten Dateien und vergleicht beide Installer zusätzlich mit den bekannten Originalprüfsummen. Die separaten Startdateien für OAuth, TLS und NuGet gehören nicht zu diesem Installationslauf und werden dort weder kopiert noch gestartet. Zum Abgleich des ZIPs liegt daneben eine separate Datei mit dessen SHA-256-Wert.

Im Prüfbericht stehen **BESTANDEN**, **FEHLGESCHLAGEN**, **NICHT AUSGEFÜHRT** oder **MANUELLE PRÜFUNG ERFORDERLICH**. Er wird in einem eigenen Ordner unter dem lokalen temporären Verzeichnis gespeichert. Der genaue Pfad erscheint im Fenster. Zugangsdaten, private Schlüssel und Nachrichteninhalte werden nicht protokolliert. Es findet keine automatische Übertragung statt.

## Auswahl im Prüfmenü

| Auswahl | Ablauf |
| --- | --- |
| 1 · Lokale Netzwerkfälle | Zwei verschlüsselte IPv6-Loopback-Gegenstellen mit synthetischen Zertifikaten prüfen IMAP und SMTP. Der OAuth-Fall verwendet einen synthetischen Rückruf über Loopback und einen simulierten Token-Endpunkt. Ein Zeitlimit vor der Zertifikatsprüfung zählt als fehlgeschlagen. Es wird kein Anbieter kontaktiert. |
| 2 · Live-NuGet-Audit | Lädt den offiziellen NuGet-Dienstindex, den Sicherheitsindex und alle darin genannten Datenblätter von `api.nuget.org`. Der Prüfer nutzt den offiziellen NuGet-Versionsparser aus einem installierten .NET-SDK. Er vergleicht die direkten und transitiven Versionen des mitgelieferten Bestands ausschließlich lokal. Ein unvollständiger Abruf zählt als fehlgeschlagen. |
| 3 · Installationsabnahme | Nach der Eingabe **ISOLIERT** und der Windows-Administratorbestätigung legt der Prüfer ein temporäres Standardkonto an. Nur darin führt er Neuinstallation, Upgrade ab Alpha1, Rollback nach blockierter Programmdatei, Wiederherstellung und Deinstallation durch. Beide Originalinstaller werden vor Verwendung per SHA-256 geprüft. Der signaturgeprüfte Versionswechsel startet den tatsächlichen Installer mit einmalig erzeugten Testmetadaten. |
| 4 · Manuelle Bedienung | Zeigt diese Anleitung. Maus, Tastatur, Update-Menü und Windows Hello bleiben im Bericht als manuelle Prüfungen gekennzeichnet. |
| 5 · Vorprüfung | Prüft dieselben Dateien wie Punkt 3, ohne ein Testkonto anzulegen oder einen Installer zu starten. |

Die bereits im persönlichen Test bestätigten Punkte IMAP, SMTP und OAuth mit PKCE brauchen für dieses Prüfpaket nicht wiederholt zu werden. Führe für die offenen Prüfungen zuerst Punkt 5, danach Punkt 3 und getrennt Punkt 2 aus.

Bei einer Paketabweichung nennt der Bericht eine fehlende oder veränderte Datei aus dem Manifest. Prüfe bei einer Meldung der Windows-Sicherheitssoftware zunächst deren Ereignisprotokoll. Für einen NuGet-Abruffehler nennt der Bericht den betroffenen Index oder das Datenblatt und gegebenenfalls HTTP-Status, Inhaltstyp, Komprimierung und JSON-Position. Ein fehlgeschlagener Abruf ist kein Nachweis über den Sicherheitsstand der Pakete. Beim Installationslauf findest du den betreffenden Prüfschritt zusätzlich in `Installation.txt` im gleichen Berichtsordner.

Der Installationsprüfer erzeugt Testkonto, Passwörter, OAuth-Token, Kontakte, Entwurf, Signatur, OpenPGP-Schlüssel, Nachrichten, Regeln und Einstellungen innerhalb des neuen Windows-Profils. Bei einem regulären Abschluss bereinigt der Prüfer ausschließlich das eigene Testkonto, dessen Profil und seine Programmkopien. Eine unterbrochene Bereinigung bleibt im Bericht offen. Beende einen gestarteten Installationslauf möglichst regulär. Während ein Testprozess läuft, entfernt der Prüfer dessen Profil nicht.

In `Pruefdaten` liegen außerdem die verschlüsselten Offline- und OpenPGP-Testdateien aus dem früheren synthetischen Test. Ihre Verwendung im leeren Prüfprofil ist optional. Das Test-Sicherungskennwort lautet **Nur-SaarOSS-Mint-Test-2026-Sicherung**, das synthetische Schlüsselkennwort **Nur-SaarOSS-Mint-Test-2026-Schluessel**. Die automatisierte Installationsprüfung erzeugt einen eigenen Prüfsatz.

## Maus, Tastatur und Windows Hello

Für die Prüfung der **installierten** Ausgabe verwende ein interaktiv angemeldetes separates Windows-Testkonto. Der automatische Installationslauf prüft das Öffnen des nativen Fensters und das reguläre Schließen. Er führt keine Mausprüfung durch.

Du kannst die native Bedienung unabhängig davon mit der enthaltenen portablen Ausgabe in einem leeren SaarOSS-Testprofil prüfen. Öffne PowerShell im entpackten Hauptordner.

```powershell
& '.\Laufzeit\SaarOSS.Mail.Desktop.Avalonia.exe' --pruefprofil ([Guid]::NewGuid().ToString('N'))
```

Prüfe Hauptmenü, Symbolleiste, Fokuswechsel mit Tab, die Menübedienung mit der Tastatur und das Öffnen des Editors. Falls Windows Hello in der Sitzung bereits verfügbar ist, wähle **Sicherheit → Datenschutz-Zentrum → Programm sperren**. Bestätige den Windows-Hello-Dialog selbst. Schließe das Prüfprofil anschließend regulär. Der automatische Test der signierten Updateinstallation bestätigt den Versionswechsel über den Prüfer. Die Dateiauswahl und ausdrückliche Bestätigung über **Hilfe → Lokale Aktualisierung** sind ein gesonderter manueller Nachweis in einer autorisierten Testinstallation mit getrenntem öffentlichem Testschlüssel.

Für diese Prüfungen sind keine echten E-Mail-Konten erforderlich. Trage bei einer manuellen Prüfung nur Version, Datum, Prüfschritt und Ergebnis ein.
