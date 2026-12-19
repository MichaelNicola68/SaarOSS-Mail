# SaarOSS Mail 0.5.0-alpha2.1 unter Linux Mint x64 prüfen

Dieses Paket benötigt ein normales Benutzerkonto in einer grafischen Mint-Sitzung. Entpacke das ZIP vollständig auf die lokale Linux-Festplatte. Die Testlaufzeit und die Originalbibliotheken von Alpha2.1 sind enthalten. Die Debian-Paketkennung wird abgefragt, während die Prüfungen die mitgelieferten Alpha2.1-Bibliotheken verwenden. Die installierte Anwendung und persönliche Mailprofile werden nicht geändert.

```sh
sha256sum -c SHA256SUMS.txt
sh pruefung.sh status
sh pruefung.sh start
```

Der Statusmodus prüft Paket und Versionszuordnung. Beim Start fragt das Skript nach **PRUEFEN**. Erst danach legt es einen getrennten privaten Prüfstand unter `~/.saaross-mail-linux-pruefung` an. Secret Service wird über die Standardsammlung der aktuellen Desktop-Sitzung verwendet. Wenn die Sammlung gesperrt ist, melde den Befund oder entsperre sie selbst über die normale Linux-Schlüsselverwaltung.

Der Prüfer speichert nur einen zufälligen synthetischen Kennwortwert im Secret Service und einen Prüfhash im isolierten Ordner. Er führt die Zertifikatsablehnung gegen einen lokalen IMAP-Prüfserver durch. Die mitgelieferten Dateien **Schluessel.saarpgp** und **Post.saaroffline** stammen aus einer isolierten synthetischen Prüfung. Der Prüfer liest, entschlüsselt und prüft die OpenPGP-Signatur, verschlüsselt einen neuen Prüftext und kontrolliert Wiederherstellung sowie verschlüsselte Offline-Daten. Er richtet kein Mailkonto ein.

Starte für die Neustartprüfung den Computer neu. Melde dich im selben Linux-Konto an und führe im entpackten Ordner aus:

```sh
sh pruefung.sh fortsetzen
```

Der Prüfer vergleicht die Linux-Startkennung und liest den synthetischen Zugang, den OpenPGP-Schlüssel und die Daten erneut. Ein bloßer Neustart des Skripts zählt für den Kennworterhalt nur als Zwischenprüfung.

Wenn alle gewünschten Prüfungen beendet sind:

```sh
sh pruefung.sh bereinigen
```

Bestätige die Bereinigung mit **BEREINIGEN**. Sie betrifft nur die eigens erzeugte Prüfkennung, deren Schlüsselbundeinträge und Prüfdateien. Die Berichte bleiben erhalten. Falls Secret Service nicht erreichbar ist, zeigt der Bericht die offene Bereinigung an. In diesem Fall hilft ein erneuter Bereinigungslauf nach dem vorgesehenen Entsperren.

Der genaue Berichtspfad erscheint am Ende. Die Statuswerte lauten **BESTANDEN**, **FEHLGESCHLAGEN**, **NICHT AUSGEFÜHRT** und **MANUELLE PRÜFUNG ERFORDERLICH**. Berichte enthalten keine Kennwörter, OAuth-Token, privaten Schlüssel oder Nachrichteninhalte. Sie werden nicht übertragen.
