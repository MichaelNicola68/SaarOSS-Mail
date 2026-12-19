# SaarOSS Mail Avalonia unter Linux deinstallieren

Beende die Anwendung und entferne das Paket über APT.

```sh
sudo apt remove saaross-mail-avalonia
```

Die Paketentfernung betrifft die installierten Programmdateien sowie Menüeintrag und Programmsymbol. Benutzerprofile und Einträge im Schlüsselbund bleiben erhalten. Einen selbst angelegten Desktop-Starter entfernst du separat.

Für eine erneute Installation verwende `sh install.sh` im USB-Ordner. Bei der portablen Ausgabe genügt es, nach dem Beenden den entpackten Testordner mit den Programmdateien zu entfernen. [Installation](INSTALLATION.md)
