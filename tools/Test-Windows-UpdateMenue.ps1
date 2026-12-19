# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
# Erzeugt ein einmaliges signiertes Testmanifest und einen harmlosen Prüfhelfer.
# Kein Produktionsschlüssel, keine Änderung an einer installierten Anwendung.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Paketordner,[Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $PSVersionTable.PSVersion.Major -lt 7 -or $Version -cne '0.9.0-beta1') {
    throw 'Windows, PowerShell 7 und der passende Teststand werden benötigt.'
}
. (Join-Path $PSScriptRoot 'LocalAcceptance\Pruefpaket.ps1')
$Paketordner = (Resolve-Path -LiteralPath $Paketordner).Path
Assert-NormalerPfad $Paketordner
$name = "SaarOSS-Mail-$Version-Avalonia-win-x64"
$archive = Join-Path $Paketordner "$name.zip"
$manifestFile = Join-Path $Paketordner 'SHA256SUMS.txt'
Assert-NormalerPfad $archive
Assert-NormalerPfad $manifestFile
$escaped = [regex]::Escape("$name.zip")
$check = @(Get-Content -LiteralPath $manifestFile | Where-Object { $_ -match "^[A-Fa-f0-9]{64}  $escaped$" })
if ($check.Count -ne 1 -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $check[0].Substring(0,64)) {
    throw 'Das portable Windows-Paket stimmt nicht mit seiner Prüfsumme überein.'
}
Write-Host 'BESTANDEN | Paketidentität (SHA-256).'
Write-Host 'Es wird ausschließlich eine neue, getrennte Testkopie geöffnet. Kein E-Mail-Konto einrichten.'
Write-Host 'Ein harmloser signierter Prüfhelfer erzeugt nach der Update-Bestätigung nur eine Textdatei.'
if ((Read-Host 'Native Prüfung starten? MENUE eingeben') -cne 'MENUE') { return }
$id = [Guid]::NewGuid().ToString('N')
$temp = [IO.Path]::GetTempPath()
Assert-NormalerPfad $temp
$run = Join-Path $temp ('SaarMenu-' + $id.Substring(0,8))
New-Item -ItemType Directory -Path $run | Out-Null
$report = Join-Path $run 'Pruefbericht.txt'
function Report([string]$Text) {
    Add-Content -LiteralPath $report -Value $Text -Encoding UTF8
    Write-Host $Text
}
$marker = Join-Path $temp "SaarOSS-QA-$id.txt"
if (Test-Path -LiteralPath $marker) { throw 'Die einmalige Testkennung ist bereits belegt.' }
try {
    Report "Windows-Menüprüfung $Version | Testprofil $id"
    [IO.Compression.ZipFile]::ExtractToDirectory($archive,$run)
    $portable = Join-Path $run $name
    $app = Join-Path $portable 'SaarOSS.Mail.Desktop.Avalonia.exe'
    if (!(Test-Path -LiteralPath $app -PathType Leaf)) { throw 'Startdatei in der getrennten Kopie fehlt.' }
    $keyFile = Join-Path $portable 'Avalonia-UpdatePublicKey.pem'
    if (Test-Path -LiteralPath $keyFile) { throw 'Die Ausgangskopie enthält bereits einen Updateschlüssel. Test abgebrochen.' }
    $update = Join-Path $run 'NUR-SYNTHETISCHES-UPDATE'
    New-Item -ItemType Directory -Path $update | Out-Null
    $helperSource = Join-Path $update 'Pruefhelfer.cs'
    $helper = Join-Path $update 'SaarOSS-Mail-0.9.0-beta2-Avalonia-Setup.exe'
    # Eigenständige .NET-Framework-Konsolenanwendung. Keine Installation oder Serveroperation.
    $source = @"
using System;
using System.IO;
using System.Text;
internal static class Probe
{
    private static int Main()
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "SaarOSS-QA-$id.txt");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write("$id");
            return 0;
        }
        catch { return 1; }
    }
}
"@
    [IO.File]::WriteAllText($helperSource,$source,[Text.UTF8Encoding]::new($false))
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (!(Test-Path -LiteralPath $csc -PathType Leaf)) { throw 'Der lokale .NET-Framework-C#-Compiler fehlt; Menüprobe bleibt offen.' }
    & $csc '/nologo' '/target:exe' "/out:$helper" $helperSource
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $helper -PathType Leaf)) { throw 'Der harmlose Prüfhelfer konnte nicht gebaut werden.' }
    $description = Join-Path $update 'Test-Update.json'
    $json = [ordered]@{
        Product = 'SaarOSS.Mail.Desktop.Avalonia'
        Platform = 'win-x64'
        Version = '0.9.0-beta2'
        Changes = 'Ausschließlich lokaler Prüfhelfer: erzeugt eine Textdatei. Kein echtes Update, keine Installation.'
        Sha256 = (Get-FileHash -LiteralPath $helper -Algorithm SHA256).Hash
    } | ConvertTo-Json -Compress
    [byte[]]$bytes = [Text.Encoding]::UTF8.GetBytes($json)
    [IO.File]::WriteAllBytes($description,$bytes)
    $rsa = [Security.Cryptography.RSA]::Create(3072)
    try {
        $signature = $rsa.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)
        [IO.File]::WriteAllText($description + '.sig',[Convert]::ToBase64String($signature),[Text.Encoding]::ASCII)
        [IO.File]::WriteAllText($keyFile,$rsa.ExportSubjectPublicKeyInfoPem(),[Text.UTF8Encoding]::new($false))
        if (!$rsa.VerifyData($bytes,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)) {
            throw 'Testsignatur konnte nicht verifiziert werden.'
        }
    } finally { $rsa.Dispose() }
    Report 'BESTANDEN | Einmalig signierte Testbeschreibung und SHA-256 des Prüfhelfers erstellt. Privater Schlüssel nicht gespeichert.'
    Report 'Optionale persönliche Hello-Prüfung: zuerst Sicherheit > Datenschutz-Zentrum öffnen und Programmsperre prüfen, falls angeboten.'
    Report 'Danach Hilfe > Lokale Aktualisierung wählen, die unten genannte Datei öffnen und die Schaltfläche Installer öffnen bestätigen.'
    Report "Test-Updatebeschreibung: $description"
    Report 'Es wird keine echte Anwendung installiert. Das Testfenster schließt nach Bestätigung automatisch.'
    # Pfad für den Dateiauswahldialog unkompliziert verfügbar machen. Keine
    # Zwischenablageänderung und kein Zugriff auf eine bestehende Installation.
    Start-Process explorer.exe -ArgumentList ('"' + $update + '"')
    $process = Start-Process -FilePath $app -ArgumentList '--pruefprofil',$id -WorkingDirectory $portable -PassThru
    try {
        if (!$process.WaitForExit(900000)) { throw 'Zeitlimit von 15 Minuten. Testfenster bitte regulär schließen. Kein positiver Nachweis.' }
        $code = $process.ExitCode
    } finally { $process.Dispose() }
    $hello = Read-Host 'Windows Hello im getrennten Prüfprofil persönlich erfolgreich getestet? HELLO eingeben, sonst Enter'
    if ($hello -ceq 'HELLO') { Report 'BENUTZERBESTAETIGUNG | Persönliche Windows-Hello-Entsperrung gemeldet; keine automatische Verifikation.' }
    else { Report 'OFFEN | Windows-Hello-Entsperrung nicht bestätigt.' }
    for ($i=0; $i -lt 50 -and !(Test-Path -LiteralPath $marker -PathType Leaf); $i++) {
        Start-Sleep -Milliseconds 200
    }
    if ($code -ne 0 -or !(Test-Path -LiteralPath $marker -PathType Leaf) -or
        [IO.File]::ReadAllText($marker) -cne $id) {
        throw "Kein vollständiger nativer Startnachweis (Programmcode $code)."
    }
    Report 'BESTANDEN | Signierter Start über das native Programmmenü und reguläres Beenden (Code 0).'
    Report "Startnachweis: $marker"
    Report 'OFFEN | Echte Installer-Abnahme mit Datenerhalt und Rollback sowie Langzeittest separat erforderlich.'
} catch {
    Report "OFFEN/FEHLGESCHLAGEN | $($_.Exception.Message)"
    throw
} finally {
    Write-Host "Prüfbericht: $report"
    Write-Host 'Die isolierte Testkopie bleibt zur Diagnose erhalten; kein produktiver Datenbestand wurde benutzt.'
}
