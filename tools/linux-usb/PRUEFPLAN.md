# SaarOSS Mail Avalonia · Prüfplan für Linux Mint

Führe `sh diagnose.sh` in einem beschreibbaren Ordner aus. Der lokale Bericht enthält nur technische Statusangaben. Ergänze darin pro Test **Bestanden**, **Fehlgeschlagen** oder **Nicht ausgeführt** und den beobachteten Befund. Verwende ein eigenes Mint-Testkonto oder ein getrenntes SaarOSS-Testprofil mit ausschließlich synthetischen Daten.

| Bereich | Praktischer Nachweis |
|---|---|
| Konto und Kennwort | Synthetisches Testkonto speichern. SaarOSS schließen und mit derselben Profilkennung öffnen. Mint neu starten, Schlüsselbund in der grafischen Sitzung entsperren und ohne erneute Eingabe des Testkennworts abrufen. Eine gesperrte Sammlung muss klar gemeldet werden. |
| IMAP, SMTP und TLS | Synthetische Nachrichten von einem isolierten Prüfserver empfangen. Eine Testnachricht ausdrücklich bestätigen und nur an den vorgesehenen lokalen Empfänger senden. Bei ungültiger TLS-Kette muss die Verbindung vor der Anmeldung abbrechen. |
| Ansicht, Auswahl und Ordner | Vier Designs, Menü, Symbolleiste, Rechtsklick sowie Einzel- und Mehrfachauswahl prüfen. Spam und Papierkorb mit genau festgelegten Testnachrichten prüfen. Anzahl und Wirkung einer bestätigten Aktion abgleichen. |
| Viele Konten, Ordner und Nachrichten | Mit mehreren synthetischen Konten, verschachtelten Ordnern und vielen Nachrichten zwischen Ordnern wechseln, nachladen, suchen und sortieren. Nach Neustart Ordnerreihenfolge und Markierungen vergleichen. Verzögerungen und unerwartete Fokuswechsel notieren. |
| Editor, Adressbuch und Signaturen | Synthetischen Kontakt und Gruppe anlegen und nach Neustart wiederfinden. Entwurf, Empfängerauswahl, Signatur sowie formatierte Leseansicht mit Tabelle, Linkziel und eingebettetem Bild prüfen. |
| OpenPGP, Offline-Speicher und Regeln | Synthetischen Schlüssel verwenden, Testnachricht lokal entschlüsseln, offline wieder öffnen und Regel simulieren. Eine tatsächliche Serveränderung erfordert eine Bestätigung und einen isolierten Datenbestand. |
| Sicherung und Wiederherstellung | Verschlüsselte Sicherung erstellen und in ein separates Testprofil wiederherstellen. Kontoangaben, Ordner, Entwürfe, Kontakte und Regeln abgleichen. |
| Aktualisierung und Deinstallation | Vorherige Paketversion dokumentieren. Geprüftes neues DEB installieren und Profil erneut öffnen. Version, Start und erhaltene Daten prüfen. Paket entfernen, Profil erhalten lassen und anschließend erneut installieren. |

Der Prüfbericht enthält keine Zugangsdaten, OAuth-Token, privaten Schlüssel oder Nachrichteninhalte. Auch bei einer Fehlermeldung solche Daten aus eigenen Notizen und Bildschirmbildern entfernen.
