# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
param([ValidateSet('Menue','Vorpruefung','Selbsttest')][string]$Modus = 'Menue')
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'Installation\Pruefpaket.ps1')
$run = Join-Path ([IO.Path]::GetTempPath()) ('SaarOSS-Windows-Pruefung-' + [guid]::NewGuid().ToString('N'))
Assert-NormalerPfad (Split-Path -Parent $run)
$null = New-Item -ItemType Directory -Path $run
$report = Join-Path $run 'Pruefbericht.txt'
'SaarOSS Mail Avalonia 0.5.0-alpha2.2 – Abschlussprüfung' | Set-Content -LiteralPath $report -Encoding UTF8

function Write-Bericht([string]$Text) {
    Add-Content -LiteralPath $report -Value $Text -Encoding UTF8
    Write-Host $Text
}

function Invoke-WindowsRestpruefung([switch]$NurUmgebung) {
    $dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $runner = Join-Path $PSScriptRoot 'Windows\WindowsRestpruefung.dll'
    $params = @($runner)
    if ($NurUmgebung) { $params += '--nur-umgebung' }
    $details = Join-Path $run 'Windows-Restpruefung.txt'
    & $dotnet.Source @params | ForEach-Object {
        Add-Content -LiteralPath $details -Value $_ -Encoding UTF8
        Write-Host $_
    }
    $code = $LASTEXITCODE
    if ($NurUmgebung) {
        if ($code -ne 0) { throw "Windows-Prüfumgebung nicht bestätigt (Code $code)." }
        Write-Bericht 'BESTANDEN | Windows-Prüfumgebung und alle sieben erwarteten Testgruppen.'
        return 0
    }
    $passed = @(Select-String -LiteralPath $details -Pattern '^BESTANDEN[: ·]' -ErrorAction SilentlyContinue).Count
    $text = "Windows-Restprüfung · $passed von 47 bestätigt · Rückgabecode $code. Details: Windows-Restpruefung.txt."
    if ($code -eq 0 -and $passed -eq 47) {
        Write-Bericht "BESTANDEN | $text"
        return 0
    }
    Write-Bericht "FEHLGESCHLAGEN | $text"
    return 3
}

function Confirm-Installation {
    $null = Get-Installationsmanifest (Join-Path $PSScriptRoot 'Installation')
    Write-Bericht 'BESTANDEN | Installationsvorprüfung: Beide Setup-Dateien und sämtliche Dateien des Installationsprüfers sind verifiziert.'
}

function Invoke-IsolierteInstallation {
    Confirm-Installation
    Write-Host 'Die Prüfung erstellt ein neues lokales Standardkonto. Windows benötigt dafür eine Administratorbestätigung.'
    Write-Host 'Die geprüften Installer laufen ausschließlich im neuen Testkonto. Der Prüfer bereinigt nur seine eigenen Testobjekte.'
    if ((Read-Host 'Mit ISOLIERT die Installationstests und die Bereinigung des Testkontos freigeben') -cne 'ISOLIERT') {
        Write-Bericht 'NICHT AUSGEFÜHRT | Isolierte Installationsabnahme abgebrochen.'
        return 2
    }
    $driver = Join-Path $PSScriptRoot 'Installation\Installationspruefung.ps1'
    $result = Join-Path $run 'Installation.txt'
    $params = '-NoProfile -File "{0}" -ResultFile "{1}" -IsoliertePruefung' -f $driver, $result
    try {
        $process = Start-Process -FilePath $windowsPowerShell -ArgumentList $params -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    } catch {
        Write-Bericht 'NICHT AUSGEFÜHRT | Windows hat den Administratorprozess nicht gestartet.'
        return 2
    }
    try {
        if (!(Test-Path -LiteralPath $result -PathType Leaf)) {
            Write-Bericht "FEHLGESCHLAGEN | Kein Installationsbericht vorhanden. Rückgabecode $($process.ExitCode)."
            return 3
        }
        Assert-NormalerPfad $result
        $findings = Get-Content -LiteralPath $result -Encoding UTF8
        foreach ($line in $findings) { Write-Bericht $line }
        if ($process.ExitCode -ne 0 -or $findings -cnotcontains 'BESTANDEN | Installationsprüfung vollständig bestätigt.' -or
            $findings -cnotcontains 'BESTANDEN | Temporäres Standardkonto und Testprofil entfernt.' -or
            $findings -cnotcontains 'BESTANDEN | Temporäre Installationskopien entfernt.') {
            Write-Bericht "FEHLGESCHLAGEN | Installationsabnahme oder Bereinigung unvollständig. Rückgabecode $($process.ExitCode)."
            return 3
        }
        Write-Bericht 'BESTANDEN | Isolierte Installationsabnahme einschließlich Bereinigung.'
        return 0
    } finally { $process.Dispose() }
}

function Invoke-Bedienpruefung {
    Write-Host 'Die portable Ausgabe öffnet ein neues, leeres SaarOSS-Prüfprofil.'
    Write-Host 'Prüfe Hauptmenü, Symbolleiste, Rechtsklick und Fokuswechsel mit Tab. Beende die Anwendung anschließend regulär.'
    Write-Host 'Falls Windows Hello bereits eingerichtet ist, öffne Sicherheit → Datenschutz-Zentrum → Programm sperren.'
    Write-Host 'Bestätige die Entsperrung persönlich im Windows-Dialog. Gib kein Konto und kein Kennwort in SaarOSS ein.'
    if ((Read-Host 'Zum Start des leeren Prüfprofils FENSTER eingeben') -cne 'FENSTER') {
        Write-Bericht 'NICHT AUSGEFÜHRT | Native Bedienprüfung abgebrochen.'
        return 2
    }
    $exe = Join-Path $PSScriptRoot 'Installation\Laufzeit\SaarOSS.Mail.Desktop.Avalonia.exe'
    $id = [guid]::NewGuid().ToString('N')
    $proc = Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -ArgumentList '--pruefprofil',$id -PassThru -Wait
    try {
        Write-Bericht "MANUELLE PRÜFUNG ERFORDERLICH | Bedienung und Windows Hello selbst im Prüfbericht vermerken. Programm-Rückgabecode: $($proc.ExitCode)."
        if ($proc.ExitCode -ne 0) { return 3 }
        return 0
    } finally { $proc.Dispose() }
}

$windowsPowerShell = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
$exitCode = 3
try {
    $null = Test-Pruefpaket $PSScriptRoot
    Write-Bericht 'BESTANDEN | SHA-256 und Vollständigkeit des gesamten entpackten Prüfpakets geprüft.'
    if ($Modus -eq 'Vorpruefung' -or $Modus -eq 'Selbsttest') {
        Confirm-Installation
        if ($Modus -eq 'Selbsttest') { $null = Invoke-WindowsRestpruefung -NurUmgebung }
        $exitCode = 0
    } else {
        Write-Host '1  Live-NuGet-Audit'
        Write-Host '2  Verbleibende Windows-Sicherheitsprüfungen'
        Write-Host '3  Installationsvorprüfung'
        Write-Host '4  Isolierte Installationsabnahme'
        Write-Host '5  Native Bedienprüfung und Windows Hello'
        Write-Host '6  Beenden'
        switch (Read-Host 'Auswahl') {
            '1' {
                & (Join-Path $PSScriptRoot 'NuGet\NuGet-Pruefung.ps1') -Berichtsablage $run
                $exitCode = $LASTEXITCODE
            }
            '2' {
                $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
                try {
                    if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
                        Write-Bericht 'NICHT AUSGEFÜHRT | Starte Punkt 2 als normaler Benutzer ohne Administratorrechte.'
                        $exitCode = 2
                    } elseif ((Read-Host 'Mit PRUEFEN die lokalen Tests mit synthetischen Zugangsdaten starten') -ceq 'PRUEFEN') {
                        $exitCode = Invoke-WindowsRestpruefung
                    } else {
                        Write-Bericht 'NICHT AUSGEFÜHRT | Windows-Restprüfung abgebrochen.'
                        $exitCode = 2
                    }
                } finally { $identity.Dispose() }
            }
            '3' { Confirm-Installation; $exitCode = 0 }
            '4' { $exitCode = Invoke-IsolierteInstallation }
            '5' { $exitCode = Invoke-Bedienpruefung }
            '6' { Write-Bericht 'NICHT AUSGEFÜHRT | Menü beendet.'; $exitCode = 0 }
            default { Write-Bericht 'NICHT AUSGEFÜHRT | Ungültige Auswahl.'; $exitCode = 2 }
        }
    }
} catch { Write-Bericht ('FEHLGESCHLAGEN | ' + (Format-Prueffehler $_)) }
finally { Write-Host "Lokaler Prüfbericht: $report" }
exit $exitCode
