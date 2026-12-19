# Hinweise zu Drittanbieterkomponenten

## MailKit

SaarOSS Mail verwendet das NuGet-Paket [MailKit](https://www.nuget.org/packages/MailKit) in Version 5.0.0 für IMAP- und SMTP-Kommunikation. MailKit wird als separate Abhängigkeit über NuGet wiederhergestellt und nicht als Quellcode in diesem Projekt mitgeliefert. Das NuGet-Paket wird unter der MIT-Lizenz bereitgestellt.

Bitte beachte die dem Paket beigefügten Lizenz- und Urheberrechtshinweise der jeweiligen Version sowie die Lizenzen transitiver Abhängigkeiten. Die GPL-3.0-Lizenz dieses Projekts ändert nicht die Lizenzbedingungen separat verteilter Drittanbieterpakete.

## Bouncy Castle für OpenPGP

Die plattformunabhängige Bibliothek verwendet BouncyCastle.Cryptography 2.6.2 zur Verarbeitung von OpenPGP-Paketen sowie für RSA-, SHA-256- und AES-Operationen in OpenPGP. MimeKit.Core bleibt für MIME und Nurtextverarbeitung zuständig. NuGet weist für Bouncy Castle die MIT-Lizenz aus. Das Paket enthält auch modifizierten Bzip2-Code unter Apache-2.0. Beide Lizenzen sind mit GPL-3.0 kompatibel. SaarOSS Mail akzeptiert für komprimierte OpenPGP-Inhalte ZIP und ZLIB. [NuGet-Paket 2.6.2](https://www.nuget.org/packages/BouncyCastle.Cryptography/2.6.2) · [Lizenz des Bouncy-Castle-Quellcodes](installer/Lizenzen/BouncyCastle-2.6.2.md)

## .NET und Windows-Komponenten

Die Anwendung und der Update-Helfer verwenden .NET 10. MailKit 5.0.0, MimeKit.Core 5.0.0 und das Buildwerkzeug Microsoft.NET.ILLink.Tasks 10.0.15 weisen in ihren Paketmetadaten die MIT-Lizenz aus. Die gemeinsame Bibliothek referenziert das bereits mitgelieferte MimeKit.Core für den lokalen HTML-Tokenizer und die MIME-Erzeugung. Die Expat-Fassung der MIT-Lizenz ist mit der GNU GPL kompatibel. Die gemeinsame Bibliothek verwendet DnsClient.NET 1.8.0 (Apache-2.0) für ausdrücklich angeforderte DNS-SRV-Abfragen. Apache-2.0 ist mit der GNU GPL Version 3.0 kompatibel. [DnsClient.NET](https://www.nuget.org/packages/DnsClient/1.8.0) · [GNU zur Apache-Lizenz](https://www.gnu.org/licenses/license-list.html#apache2) · [GNU-Lizenzliste](https://www.gnu.org/licenses/license-list.html#Expat)

Der selbstenthaltende Windows-Build enthält die Microsoft-Laufzeitpakete und WPF. Beide Laufzeitpakete weisen in ihren Metadaten MIT aus. Microsoft führt für einzelne Windows-Binärdateien des selbstenthaltenden Builds eigene Lizenzbedingungen auf. Die Laufzeit kann Daten an Windows Error Reporting übergeben, wenn diese Betriebssystemfunktion eingerichtet ist. SaarOSS Mail selbst enthält keine Telemetrie. [Lizenzübersicht von Microsoft für .NET unter Windows](https://github.com/dotnet/core/blob/main/license-information-windows.md)

Die Windows-Hello-Anbindung nutzt das Windows-SDK-Paket `Microsoft.Windows.SDK.NET.Ref` 10.0.19041.57. Die veröffentlichte Programmdatei bündelt daraus die Windows-Projektion `Microsoft.Windows.SDK.NET.dll` und `WinRT.Runtime.dll`. Der C#/WinRT-Quellcode steht unter MIT. Die SDK-Paketmetadaten verweisen für das SDK auf separate Windows-SDK-Lizenzbedingungen. Die Einordnung dieser Windows-Binärdateien und ihrer Weitergabe zusammen mit dem GPL-Programm bleibt vor einer öffentlichen Verteilung zu klären. Dieses Paket ist für einen privaten Test vorgesehen. [Microsoft C#/WinRT](https://github.com/microsoft/CsWinRT), [Windows-SDK-Lizenzhinweis](https://aka.ms/WinSDKLicenseURL), [GNU zur Systembibliotheksausnahme](https://www.gnu.org/licenses/gpl-faq.html#SystemLibraryException)

Inno Setup wird als separates Buildwerkzeug eingesetzt. Avalonia und ein Secret-Service-Client sind für spätere Portierungsschritte vorgesehen und in diesem Build nicht enthalten. [Avalonia-Lizenz](https://github.com/AvaloniaUI/Avalonia/blob/main/licence.md)

## SQLite für verschlüsselte Offline-Kopien

Microsoft.Data.Sqlite und Microsoft.Data.Sqlite.Core 10.0.12 stehen unter MIT. Die SQLitePCLRaw-Pakete bundle_e_sqlite3, core, provider.e_sqlite3 und lib.e_sqlite3 2.1.12 stehen unter Apache-2.0. Die in der Windows-x64-Bibliothek gemessene SQLite-Version ist 3.53.3. SQLite selbst ist gemeinfrei. MIT und Apache-2.0 sind mit GPL-3.0 kompatibel. [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.12) · [SQLitePCLRaw](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.12) · [SQLite-Lizenz](https://www.sqlite.org/copyright.html) · [Mitgelieferte Hinweise](installer/Lizenzen/SQLite-Hinweise.txt) · [Apache-2.0](installer/Lizenzen/Apache-2.0.txt)
