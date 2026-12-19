# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
param([ValidateSet('Menue','Status','Lokal','NuGet','Vorpruefung')][string]$Modus = 'Menue')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Pruefpaket.ps1')

$cases = [ordered]@{
    'Paketprüfung' = 'NICHT AUSGEFÜHRT'
    'Installationsdateien' = 'NICHT AUSGEFÜHRT'
    'IMAP-Zertifikat' = 'NICHT AUSGEFÜHRT'
    'SMTP-Transport' = 'NICHT AUSGEFÜHRT'
    'OAuth-Rückruf' = 'NICHT AUSGEFÜHRT'
    'Live-NuGet-Audit' = 'NICHT AUSGEFÜHRT'
    'Installationslauf' = 'NICHT AUSGEFÜHRT'
    'Neuinstallation' = 'NICHT AUSGEFÜHRT'
    'Upgrade von 0.5.0-alpha1' = 'NICHT AUSGEFÜHRT'
    'Signaturgeprüfter Versionswechsel im Prüfer' = 'NICHT AUSGEFÜHRT'
    'Kennwort- und Datenerhalt' = 'NICHT AUSGEFÜHRT'
    'Rollback nach Installationsfehler' = 'NICHT AUSGEFÜHRT'
    'Wiederherstellung' = 'NICHT AUSGEFÜHRT'
    'Deinstallation mit Datenerhalt' = 'NICHT AUSGEFÜHRT'
    'Start und Beenden der installierten Ausgabe' = 'NICHT AUSGEFÜHRT'
    'Update-Menü und ausdrückliche Bestätigung' = 'MANUELLE PRÜFUNG ERFORDERLICH'
    'Native Maus- und Tastaturbedienung' = 'MANUELLE PRÜFUNG ERFORDERLICH'
    'Windows-Hello-Entsperrung' = 'MANUELLE PRÜFUNG ERFORDERLICH'
}

function Write-Status([string]$Case, [string]$Status, [string]$Reason) {
    $cases[$Case] = $Status
    Write-Report "$Status | $Case | $Reason"
}

function Write-Report([string]$Line) {
    Add-Content -LiteralPath $report -Value $Line -Encoding UTF8
    Write-Host $Line
}

function Invoke-LocalProbe([string]$Name, [string[]]$Arguments, [int]$Seconds) {
    $exec = Join-Path $PSScriptRoot "Laufzeit\$Name.exe"
    $start = [Diagnostics.ProcessStartInfo]::new($exec)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $run
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.EnvironmentVariables['DOTNET_EnableDiagnostics'] = '0'
    $start.EnvironmentVariables['COMPlus_DbgEnableMiniDump'] = '0'
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $null = $process.StandardError.ReadToEndAsync()
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while (!$process.WaitForExit(400)) {
            if ($deadline.Elapsed.TotalSeconds -ge $Seconds) { return @{ Code=124; Lines=@() } }
        }
        $lines = $stdout.GetAwaiter().GetResult() -split '\r?\n'
        return @{ Code=$process.ExitCode; Lines=$lines }
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Test-LocalNetwork {
    $tls = Invoke-LocalProbe 'AvaloniaChecks' @() 100
    foreach ($item in @{ 'IMAP-Zertifikat'='IMAP'; 'SMTP-Transport'='SMTP' }.GetEnumerator() | Sort-Object Name) {
        $detail = "BESTANDEN · $($item.Value) blockiert die ungültige Kette und den falschen Namen vor Dialog und Anmeldung"
        if ($tls.Lines -ccontains $detail) {
            Write-Status $item.Key 'BESTANDEN' 'IPv6-Loopback: Zertifikat abgelehnt, keine Zugangsdaten übertragen.'
        } else {
            Write-Status $item.Key 'FEHLGESCHLAGEN' "Keine bestätigte Zertifikatsablehnung. Prüfcode $($tls.Code)."
        }
    }
    $oauth = Invoke-LocalProbe 'OAuthRest' @() 30
    if ($oauth.Code -eq 0 -and @($oauth.Lines | Where-Object { $_ -match '^BESTANDEN: Synthetischer OAuth-Browser-Rückruf' }).Count -eq 1) {
        Write-Status 'OAuth-Rückruf' 'BESTANDEN' 'Fremder State abgewiesen, gültiger Code mit PKCE lokal verarbeitet.'
    } else { Write-Status 'OAuth-Rückruf' 'FEHLGESCHLAGEN' "Synthetischer Rückruf nicht bestätigt. Prüfcode $($oauth.Code)." }
}

function Test-NuGet {
    $dotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if (!$dotnet) { Write-Status 'Live-NuGet-Audit' 'NICHT AUSGEFÜHRT' 'Ein vorhandenes .NET-SDK mit NuGet-Versionsparser wird benötigt.'; return }
    $parser = $null
    $previousOptOut = $env:DOTNET_CLI_TELEMETRY_OPTOUT
    try {
        $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        $availableSdks = @(& $dotnet.Source --list-sdks 2>$null)
    } finally { $env:DOTNET_CLI_TELEMETRY_OPTOUT = $previousOptOut }
    foreach ($entry in ($availableSdks | Select-Object -Last 10)) {
        if ($entry -match '^(\d+\.\d+\.\d+[^ ]*) +\[([^\]]+)\]$') {
            $candidate = Join-Path (Join-Path $Matches[2] $Matches[1]) 'NuGet.Versioning.dll'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $parser = $candidate }
        }
    }
    if (!$parser) { Write-Status 'Live-NuGet-Audit' 'NICHT AUSGEFÜHRT' 'Im vorhandenen SDK fehlt der NuGet-Versionsparser.'; return }
    $inventory = Join-Path $PSScriptRoot 'Pruefdaten\NuGet-Paketbestand.tsv'
    $audit = Invoke-LocalProbe 'NuGetPruefer' @($inventory, $parser) 105
    $summary = '^NuGet\.org live: \d+ Paketversionen, \d+ Datenblätter, \d+ Treffer\.$'
    foreach ($line in $audit.Lines) {
        if ($line -match $summary -or
            $line -match '^Bekannte Schwachstelle: [a-zA-Z0-9 ._+/:%#-]+ · (niedrig|mittel|hoch|kritisch) · [a-zA-Z0-9 ._+/:%#-]+$' -or
            $line -match '^NuGet-Abruf unvollständig · [\p{L}0-9 _-]{1,80} · [\p{L}0-9 /.,+()-]{1,350}\.$') {
            Write-Report $line
        }
    }
    if ($audit.Code -eq 0 -and @($audit.Lines -cmatch '^NuGet\.org live: \d+ Paketversionen, \d+ Datenblätter, 0 Treffer\.$').Count -ne 1) {
        Write-Status 'Live-NuGet-Audit' 'FEHLGESCHLAGEN' 'Der Abschlussnachweis des Live-Audits fehlt.'
        return
    }
    switch ($audit.Code) {
        0 { Write-Status 'Live-NuGet-Audit' 'BESTANDEN' 'Offizielle NuGet-Daten geladen, kein Treffer für den bestätigten Paketbestand.' }
        1 { Write-Status 'Live-NuGet-Audit' 'FEHLGESCHLAGEN' 'Der NuGet-Datenbestand enthält Treffer für ausgelieferte Paketversionen.' }
        2 { Write-Status 'Live-NuGet-Audit' 'NICHT AUSGEFÜHRT' 'Der Paketbestand oder der NuGet-Versionsparser ließ sich nicht öffnen.' }
        default { Write-Status 'Live-NuGet-Audit' 'FEHLGESCHLAGEN' "Abruf der offiziellen NuGet-Daten nicht vollständig. Prüfcode $($audit.Code)." }
    }
}

function Test-Installation {
    Write-Host 'Die Prüfung installiert ausschließlich in einem neu erzeugten lokalen Standardkonto.'
    Write-Host 'Dafür benötigt Windows eine Administratorbestätigung. Vorhandene Installationen und Profile werden nicht verwendet.'
    if ((Read-Host 'Mit ISOLIERT die Installationstests und anschließende Bereinigung des Testkontos freigeben') -cne 'ISOLIERT') { return }
    $driver = Join-Path $PSScriptRoot 'Installationspruefung.ps1'
    $resultFile = Join-Path $run 'Installation.txt'
    $params = '-NoProfile -File "{0}" -ResultFile "{1}" -IsoliertePruefung' -f $driver, $resultFile
    try {
        $exe = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
        $installer = Start-Process -FilePath $exe -ArgumentList $params -Verb RunAs -WindowStyle Hidden -Wait -PassThru
    } catch {
        Write-Status 'Installationslauf' 'NICHT AUSGEFÜHRT' 'Die Administratorbestätigung fehlte oder der Prüfprozess konnte nicht gestartet werden.'
        return
    }
    $evidence = @()
    if (Test-Path -LiteralPath $resultFile -PathType Leaf) {
        Assert-NormalerPfad $resultFile
        $evidence = Get-Content -LiteralPath $resultFile -Encoding UTF8
        foreach ($item in @{
            'Neuinstallation'='Neuinstallation Alpha2.1'; 'Upgrade von 0.5.0-alpha1'='Upgrade Alpha1 auf Alpha2.1';
            'Signaturgeprüfter Versionswechsel im Prüfer'='Signaturgeprüfter Versionswechsel im Prüfer';
            'Kennwort- und Datenerhalt'='Kennwort- und Datenerhalt';
            'Rollback nach Installationsfehler'='Rollback nach Installationsfehler';
            'Wiederherstellung'='Wiederherstellung';
            'Deinstallation mit Datenerhalt'='Deinstallation mit Datenerhalt';
            'Start und Beenden der installierten Ausgabe'='Start und Beenden der installierten Ausgabe'
        }.GetEnumerator()) {
            if ($evidence -ccontains ('BESTANDEN | ' + $item.Value)) {
                Write-Status $item.Key 'BESTANDEN' 'Im temporären Windows-Testkonto bestätigt.'
            }
        }
        foreach ($line in $evidence) {
            if ($line -match '^(FEHLGESCHLAGEN|NICHT AUSGEFÜHRT|BESTANDEN|DETAIL) \| (Temporäres Standardkonto und Testprofil entfernt|Temporäre Installationskopien entfernt|Installationsprüfung|Installationsprüfer|Bereinigung).*$') {
                Write-Report $line
            }
        }
    }
    if ($installer.ExitCode -ne 0 -or $evidence -cnotcontains 'BESTANDEN | Installationsprüfung vollständig bestätigt.') {
        Write-Status 'Installationslauf' 'FEHLGESCHLAGEN' "Der isolierte Lauf wurde nicht vollständig bestätigt. Prüfcode $($installer.ExitCode)."
    } else {
        Write-Status 'Installationslauf' 'BESTANDEN' 'Installationsszenarien und Bereinigung bestätigt.'
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or ![Environment]::Is64BitProcess) {
    throw 'Windows x64 und Windows PowerShell in der 64-Bit-Ausgabe sind erforderlich.'
}
$run = Join-Path ([IO.Path]::GetTempPath()) ('SaarOSS-Windows-Pruefung-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
Assert-NormalerPfad $run
$report = Join-Path $run 'Pruefbericht.txt'
$integrity = 'Paketprüfung'
"SaarOSS Mail Avalonia 0.5.0-alpha2.1 · Lokale Prüfung v2 · $(Get-Date -Format o)" | Set-Content -LiteralPath $report -Encoding UTF8
try {
    $selection = $Modus
    if ($Modus -eq 'Menue') {
        Write-Host '1  Lokale IMAP-, SMTP- und OAuth-Prüfungen'
        Write-Host '2  Live-NuGet-Audit über api.nuget.org'
        Write-Host '3  Neuinstallation, Upgrade und Rollback im temporären Standardkonto'
        Write-Host '4  Anleitung für native Bedienung und Windows Hello anzeigen'
        Write-Host '5  Installationsdateien prüfen, ohne Programme zu installieren'
        Write-Host '0  Beenden'
        $selection = Read-Host 'Auswahl'
    }
    if ($selection -in '3','5','Vorpruefung') {
        $integrity = 'Installationsdateien'
        $null = Get-Installationsmanifest $PSScriptRoot
        Write-Status $integrity 'BESTANDEN' 'Beide Installer und alle Dateien für den Installationslauf stimmen mit ihren SHA-256-Prüfsummen überein.'
    } elseif ($selection -in '1','2','4','Status','Lokal','NuGet') {
        $null = Test-Pruefpaket $PSScriptRoot
        Write-Status $integrity 'BESTANDEN' 'Alle enthaltenen Dateien stimmen mit dem Manifest überein.'
    }
    switch ($selection) {
        '1' { Test-LocalNetwork }
        'Lokal' { Test-LocalNetwork }
        '2' { Test-NuGet }
        'NuGet' { if ((Read-Host 'Offizielle NuGet-Sicherheitsdaten abrufen? Mit NUGET bestätigen') -ceq 'NUGET') { Test-NuGet } }
        '3' { Test-Installation }
        '4' { Get-Content -LiteralPath (Join-Path $PSScriptRoot 'BEDIENUNG.md') -Encoding UTF8 }
    }
} catch {
    if ($cases[$integrity] -ne 'BESTANDEN') { Write-Status $integrity 'FEHLGESCHLAGEN' (Format-Prueffehler $_) }
    else { Write-Status 'Prüflauf' 'FEHLGESCHLAGEN' (Format-Prueffehler $_) }
} finally {
    @('', 'Zusammenfassung') | Out-File -LiteralPath $report -Append -Encoding UTF8
    $cases.GetEnumerator() | ForEach-Object { "$($_.Value) | $($_.Key)" } | Out-File -LiteralPath $report -Append -Encoding UTF8
    Write-Host "Lokaler Prüfbericht: $report"
}
if ($cases.Values -contains 'FEHLGESCHLAGEN') { exit 1 }
