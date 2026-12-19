# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
# Lokale Windows-Prüfung. Kein Zugriff auf produktive Profile oder Installationen.
# Auslieferung bleibt an Live-Audit und separate Sicherheitsabnahme gebunden.
[CmdletBinding()]
param([ValidateSet('Menue','Build','Tests','Native','Nachtest')][string]$Aktion = 'Menue')
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'Windows mit PowerShell 7 wird benötigt.' }
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$PSNativeCommandUseErrorActionPreference = $false
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:AVALONIA_TELEMETRY_OPTOUT = '1'
$env:PYTHONDONTWRITEBYTECODE = '1'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\SaarOSS.Mail.Desktop.Avalonia\SaarOSS.Mail.Desktop.Avalonia.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($version -ne '0.9.0-beta1') { throw 'Dieser Starter gehört zur Windows-Ausgabe 0.9.0-beta1.' }
. (Join-Path $PSScriptRoot 'LocalAcceptance\Pruefpaket.ps1')

function Confirm-Source {
    $manifest = Join-Path $repo 'QUELLSTAND-SHA256.txt'
    Assert-NormalerPfad $repo
    Assert-NormalerPfad $manifest
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($line in Get-Content -LiteralPath $manifest -Encoding UTF8) {
        if ($line -notmatch '^([a-fA-F0-9]{64})  ([\p{L}\p{N}_. /()\-]+)$') { throw 'Ungültige Quellstand-Prüfsummenliste.' }
        $digest = $Matches[1]; $relative = $Matches[2]
        if ($relative.StartsWith('/') -or ($relative -split '/') -contains '..' -or
            ($relative -split '/') -contains '.' -or !$seen.Add($relative)) { throw 'Ungültiger oder doppelter Quellstand-Dateiname.' }
        $path = Join-Path $repo $relative
        Assert-NormalerPfad $path
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $digest) {
            throw "Quellstand weicht ab: $relative. Entpacke eine frische Kopie des ZIPs."
        }
    }
    if ($seen.Count -lt 500 -or !$seen.Contains('src/SaarOSS.Mail.Desktop.Avalonia/SaarOSS.Mail.Desktop.Avalonia.csproj')) {
        throw 'Quellstand ist unvollständig.'
    }
    # Zusätzliche Quelldateien könnten über SDK-Wildcards einbezogen werden.
    foreach ($folder in 'src','tools','installer','Abnahme') {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repo $folder) -File -Recurse -Force) {
            $relative = [IO.Path]::GetRelativePath($repo,$file.FullName).Replace('\','/')
            if (($relative -split '/') | Where-Object { $_ -in 'bin','obj','__pycache__' }) { continue }
            if (!$seen.Contains($relative)) { throw "Zusätzliche Datei im Quellstand: $relative" }
        }
    }
    Write-Host "BESTANDEN | $($seen.Count) Quellstand-Dateien und SHA-256-Prüfsummen." -ForegroundColor Green
}

function Find-Iscc {
    $command = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    foreach ($directory in @($env:LOCALAPPDATA,$env:ProgramFiles,${env:ProgramFiles(x86)}) | Where-Object { $_ }) {
        foreach ($sub in 'Programs\Inno Setup 7','Programs\Inno Setup 6','Inno Setup 7','Inno Setup 6') {
            $candidate = Join-Path (Join-Path $directory $sub) 'ISCC.exe'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
    $candidate = (Read-Host 'Vollständiger Pfad zu ISCC.exe (Enter = Abbruch)').Trim('"')
    if (!$candidate -or !(Test-Path -LiteralPath $candidate -PathType Leaf) -or
        [IO.Path]::GetFileName($candidate) -ine 'ISCC.exe') { throw 'Inno Setup wurde nicht gefunden.' }
    return [IO.Path]::GetFullPath($candidate)
}

function New-Run([string]$Prefix) {
    $artifacts = Join-Path $repo 'artifacts'
    if (!(Test-Path -LiteralPath $artifacts)) { New-Item -ItemType Directory -Path $artifacts | Out-Null }
    Assert-NormalerPfad $artifacts
    $path = Join-Path $artifacts ($Prefix + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
    New-Item -ItemType Directory -Path $path | Out-Null
    return $path
}
function Run-Logged([string]$Program, [string[]]$Arguments, [string]$Log) {
    & $Program @Arguments 2>&1 | Tee-Object -FilePath $Log | ForEach-Object { Write-Host $_ }
    return $LASTEXITCODE
}
function Find-Dotnet {
    $dotnet = (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $sdk = (& $dotnet --version).Trim()
    if ($LASTEXITCODE -ne 0 -or $sdk -cnotmatch '^10\.0\.\d+$') { throw 'Ein stabiles .NET-10-SDK wird benötigt.' }
    Write-Host "SDK: $sdk"
    return $dotnet
}
function Build-Candidate {
    Confirm-Source
    $dotnet = Find-Dotnet
    $iscc = Find-Iscc
    $python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    & $python --version
    if ($LASTEXITCODE) { throw 'Python 3 wird für den vorhandenen NuGet-Nachweis benötigt.' }
    if ((Read-Host 'Windows-Build, NuGet-Live-Audit und Testinstaller starten? BUILD eingeben') -cne 'BUILD') {
        Write-Host 'Abgebrochen. Kein Build gestartet.'; return
    }
    $path = New-Run 'WB1'
    $log = Join-Path $path 'Build.log'
    $pwsh = Join-Path $PSHOME 'pwsh.exe'
    $code = Run-Logged $pwsh @('-NoProfile','-File',
        (Join-Path $PSScriptRoot 'Build-AvaloniaPakete.ps1'),'-NurWindows','-IsccPath',$iscc,
        '-Ausgabeverzeichnis',$path,'-DotnetPath',$dotnet) $log
    if ($code -ne 0) { throw "Build/Live-Audit/Installer fehlgeschlagen (Code $code). Protokoll: $log" }
    $setup = Join-Path $path "SaarOSS-Mail-$version-Avalonia-Setup.exe"
    if (!(Test-Path -LiteralPath $setup -PathType Leaf)) { throw "Installer fehlt. Protokoll: $log" }
    $hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
    Write-Host "BESTANDEN | Installer erstellt und SHA-256: $hash" -ForegroundColor Green
    Write-Host "Setup.exe: $setup"
    Write-Host 'Windows-Beta 1 gebaut. Für die Abnahme den Installer in einem getrennten Testkonto prüfen.'
    Start-Process explorer.exe -ArgumentList ('"' + $path + '"')
}
function Find-TestGpg {
    $choices = foreach ($dir in @($env:ProgramFiles, [Environment]::GetEnvironmentVariable('ProgramFiles(x86)'), "$env:LOCALAPPDATA\Programs")) {
        if ($dir) {
            foreach ($rel in 'GnuPG\bin','Gpg4win\bin','Git\usr\bin') { Join-Path $dir "$rel\gpg.exe" }
        }
    }
    $choices += @(Get-Command gpg.exe -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object Source)
    foreach ($file in $choices) {
        if ([IO.File]::Exists($file) -and [IO.File]::Exists((Join-Path (Split-Path -Parent $file) 'gpgconf.exe'))) { return $file }
    }
}

function Invoke-PairCheck([string]$Name,[string]$DotnetPath,[string]$Folder,[string]$Report,[string]$Dll) {
    $log = Join-Path $Folder "$Name.log"
    $temp = $null
    $code = 1
    $marker = 'ADRESSBUCH_OK'
    $testArgs = @('--adressbuch-daten')
    try {
        if ($Name -eq 'GnuPG') {
            $marker = 'GPG_OK'
            $gpg = Find-TestGpg
            if (!$gpg) { throw 'gpg.exe und gpgconf.exe fehlen im selben GnuPG- oder Git-Ordner.' }
            Write-Host "GnuPG | $gpg"
            Assert-NormalerPfad $env:LOCALAPPDATA
            $candidate = Join-Path $env:LOCALAPPDATA ('Sg-' + [Guid]::NewGuid().ToString('N').Substring(0,12))
            $null = New-Item -Path $candidate -ItemType Directory -ErrorAction Stop
            $temp = $candidate
            Assert-NormalerPfad $temp
            $testArgs = @('--alpha6-gnupg',$gpg,$temp)
        }
        if ($Dll) { $command = @($Dll) + $testArgs }
        else { $command = @('run','--project',(Join-Path $PSScriptRoot 'AvaloniaSetupUiChecks/AvaloniaSetupUiChecks.csproj'),'-c','Release','--') + $testArgs }
        $code = Run-Logged $DotnetPath $command $log
        if ($code -eq 0 -and @([IO.File]::ReadAllLines($log) | Where-Object { $_ -ceq $marker }).Count -ne 1) {
            throw "Eindeutiger Abschlussnachweis $marker fehlt."
        }
    } catch {
        $code = 1
        "FEHLER | $($_.Exception.Message)" | Tee-Object -FilePath $log -Append | Write-Host
    } finally {
        if ($temp) {
            try {
                Assert-NormalerPfad $temp
                if (Get-ChildItem -LiteralPath $temp -Force -Recurse -Attributes ReparsePoint) { throw 'Umleitung im temporären GnuPG-Ordner.' }
                Remove-Item -LiteralPath $temp -Force -Recurse -ErrorAction Stop
            } catch {
                $code = 1
                "FEHLER | GnuPG-Testordner konnte nicht sicher entfernt werden. $temp" | Tee-Object -FilePath $log -Append | Write-Host
            }
        }
    }
    $status = if ($code -eq 0) { 'BESTANDEN' } else { 'FEHLGESCHLAGEN' }
    "$status | $Name | Code $code" | Tee-Object -FilePath $Report -Append | Write-Host
    if ($code -ne 0) {
        $details = @(Get-Content -LiteralPath $log -Encoding utf8 -Tail 36)
        foreach ($line in $details) {
            $clean = $line
            foreach ($privatePath in @($repo,$env:USERPROFILE,$env:LOCALAPPDATA,$env:TEMP)) {
                if ($privatePath) { $clean = $clean.Replace($privatePath,'[lokal]',[StringComparison]::OrdinalIgnoreCase) }
            }
            $clean = $clean -replace '(?i)/[a-z]/users/[^/\\\s]+','/[Benutzer]'
            $clean | Add-Content -LiteralPath $Report -Encoding utf8
        }
    }
    return [int]($code -ne 0)
}

function Start-PairCheck {
    Confirm-Source
    $dotnet = Find-Dotnet
    $path = New-Run 'NachtestB1'
    $summary = Join-Path $path 'Nachtest.txt'
    $proj = Join-Path $PSScriptRoot 'AvaloniaSetupUiChecks/AvaloniaSetupUiChecks.csproj'
    $dll = Join-Path $PSScriptRoot 'AvaloniaSetupUiChecks/bin/Release/net10.0/AvaloniaSetupUiChecks.dll'
    "SaarOSS Mail $version | Windows-Nachtest 1 | $(Get-Date -Format s)" | Set-Content -LiteralPath $summary -Encoding utf8
    try {
        Write-Host 'Prüfprogramm wird gebaut. Anschließend laufen nur Adressbuch und GnuPG.'
        $buildLog = Join-Path $path 'Build.log'
        $rc = Run-Logged $dotnet @('build',$proj,'-c','Release','-m:1','-p:UseSharedCompilation=false') $buildLog
        if ($rc -ne 0 -or ![IO.File]::Exists($dll)) {
            'FEHLGESCHLAGEN | Prüfprogramm konnte nicht gebaut werden. Siehe Build.log.' | Add-Content -LiteralPath $summary
            throw "Prüfprogramm fehlt oder Build fehlgeschlagen. $buildLog"
        }
        Assert-NormalerPfad $dll
        "SHA-256 | Prüfprogramm | $((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash)" | Add-Content -LiteralPath $summary
        $errors = 0
        foreach ($name in 'Adressbuch-Daten','GnuPG') { $errors += Invoke-PairCheck $name $dotnet $path $summary $dll }
        if ($errors -ne 0) {
            "OFFEN | $errors von 2 Prüfungen ohne positiven Abschluss." | Add-Content -LiteralPath $summary
            throw 'Nachtest nicht vollständig bestanden. Siehe Nachtest.txt.'
        }
        'BESTANDEN | Beide Nachprüfungen erfolgreich.' | Tee-Object -FilePath $summary -Append | Write-Host
    } finally {
        Write-Host "Ergebnis | $summary"
        if ($IsWindows) {
            try { Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe') -ArgumentList ('/select,"' + $summary + '"') } catch { Write-Host 'Bitte den Ergebnisordner manuell öffnen.' }
        }
    }
}

function Run-Tests {
    Confirm-Source
    $dotnet = Find-Dotnet
    if ((Read-Host 'Synthetische Prüfungen inklusive 60-Sekunden-Kurztest starten? TEST eingeben') -cne 'TEST') { return }
    $path = New-Run 'QAB1'
    $summary = Join-Path $path 'Pruefbericht.txt'
    $failed = 0
    function Run-Suite([string]$Name,[string]$Project,[string[]]$TestArguments) {
        $command = @('run','--project',(Join-Path $PSScriptRoot $Project),'-c','Release','--') + $TestArguments
        $code = Run-Logged $dotnet $command (Join-Path $path "$Name.log")
        $status = if ($code -eq 0) { 'BESTANDEN' } else { 'FEHLGESCHLAGEN' }
        "$status | $Name | Code $code" | Tee-Object -FilePath $summary -Append | Write-Host
        return [int]($code -ne 0)
    }
    try {
        Start-DurationTest -Automatisch
        'BESTANDEN | Automatischer 60-Sekunden-Kurztest mit Wiederanlauf und erneut geöffnetem Testprofil.' | Tee-Object -FilePath $summary -Append | Write-Host
    } catch {
        $failed++
        "FEHLGESCHLAGEN | Automatischer Kurztest | $_" | Tee-Object -FilePath $summary -Append | Write-Host
    }
    $failed += Run-Suite 'Zertifikatsdiagnose' 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--diagnose-datenschutz')
    $failed += Run-Suite 'Core' 'CoreChecks\CoreChecks.csproj' @()
    $failed += Run-Suite 'Windows-Sicherheit' 'TlsValidationChecks\TlsValidationChecks.csproj' @()
    $failed += Run-Suite 'Release-Update' 'ReleaseChecks\ReleaseChecks.csproj' @('--sicherheit',(Join-Path $path 'Update-Pruefdaten'))
    foreach ($item in @('konten','transport','nachrichtenaktionen','ordnernavigation','starttls-ohne-angebot','tls-ausnahmen','abbruch')) {
        $failed += Run-Suite "Avalonia-$item" 'AvaloniaChecks\AvaloniaChecks.csproj' @("--$item")
    }
    $failed += Run-Suite 'Avalonia-Offline' 'AvaloniaChecks\AvaloniaChecks.csproj' @((Join-Path $path 'Offline-Pruefdaten'))
    foreach ($mode in 'Light','Dark','System','HighContrast') {
        foreach ($check in 'nachrichtenoptionen','nachrichtenaktionen','schutzfenster','bildentwurf','spaltengriff','unterstuetzung') {
            $failed += Run-Suite "$check-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @("--$check",$mode)
        }
        $navigationProfile = [Guid]::NewGuid().ToString('N')
        foreach ($check in 'ordnerfenster','ordnerfenster-neustart') {
            $failed += Run-Suite "$check-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @("--$check",$mode,$navigationProfile)
        }
        $failed += Run-Suite "Menues-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--menues',$mode,(Join-Path $path "Bilder-$mode"))
        $failed += Run-Suite "Editor-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--visueller-editor',$mode)
        $failed += Run-Suite "Kontoeinrichtung-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--fenster-mit-simulation',$mode,(Join-Path $path "Kontobilder-$mode"))
        $failed += Run-Suite "Empfaenger-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--empfaengerfelder',$mode)
        $failed += Run-Suite "Antworten-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--antwortfenster',$mode)
        $failed += Run-Suite "Adressbuch-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--adressbuch',$mode,(Join-Path $path "Kontaktbilder-$mode"))
        $failed += Run-Suite "Sicherheitszentren-$mode" 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--alpha6-fenster',$mode,(Join-Path $path "Zentrumsbilder-$mode"))
    }
    $failed += Invoke-PairCheck 'Adressbuch-Daten' $dotnet $path $summary ''
    $failed += Run-Suite 'Datenschutz-Daten' 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--datenschutz-daten',(Join-Path $path 'Datenschutz-Pruefdaten'))
    $failed += Run-Suite 'PGP-Offline-Regeln' 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--alpha6-daten',(Join-Path $path 'Zentrums-Pruefdaten'))
    $failed += Run-Suite 'Anhaenge' 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--anhang-speichern')
    $failed += Run-Suite 'Editor-Daten' 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj' @('--nachrichteneditor')
    $failed += Invoke-PairCheck 'GnuPG' $dotnet $path $summary ''
    'OFFEN | Native Bedienung, persönliche Hello-Entsperrung, Installation, Rollback und Langzeitstabilität sind separat zu prüfen.' | Tee-Object -FilePath $summary -Append | Write-Host
    Write-Host "Prüfbericht: $summary"
    if ($failed) { throw "$failed Prüfsuiten ohne positiven Abschluss. Siehe $summary" }
}
function Start-DurationTest {
    param([switch]$Automatisch)
    Confirm-Source
    $dotnet = Find-Dotnet
    Write-Host 'Zwei synthetische Konten, keine Verbindung zu echten Postfächern. Fenster offen lassen und Standby vermeiden.'
    $choice = if ($Automatisch) { 'KURZ' } else { Read-Host '60 Sekunden mit KURZ oder 24 Stunden mit 24H starten, sonst Enter' }
    if ($choice -ceq 'KURZ') { $seconds = '60' }
    elseif ($choice -ceq '24H') { $seconds = '86400' }
    else { return }
    $path = New-Run 'ZeitB1'
    $log = Join-Path $path 'Dauerlauf.log'
    $report = Join-Path $path 'Pruefbericht.txt'
    Write-Host "Prüfbericht: $report"
    $header = "SaarOSS Mail $version | $seconds Sekunden | Start $([DateTimeOffset]::Now.ToString('o'))"
    @($header,'OFFEN | Ohne vollständigen Abschluss kein bestandener Lauf.') | Set-Content -LiteralPath $report
    $projectFile = Join-Path $PSScriptRoot 'AvaloniaSetupUiChecks\AvaloniaSetupUiChecks.csproj'
    $code = Run-Logged $dotnet @('run','--project',$projectFile,'-c','Release','--','--dauerlauf',$seconds) $log
    $markers = @()
    if ($seconds -eq '86400') { $markers += @('ETAPPE 3600','ETAPPE 14400','ETAPPE 86400') }
    $markers += @("DAUER_OK $seconds","PROFIL_OK $seconds")
    $found = @(Get-Content -LiteralPath $log | Where-Object { $_ -cmatch '^(ETAPPE|DAUER_OK|PROFIL_OK) ' })
    if ($code -ne 0 -or ($found -join ',') -cne ($markers -join ',')) {
        "FEHLGESCHLAGEN | Code $code oder unvollständige Prüfmarken. Siehe Dauerlauf.log." | Add-Content -LiteralPath $report
        throw "Lauf unvollständig. Siehe $log"
    }
    $digest = (Get-FileHash -LiteralPath $log -Algorithm SHA256).Hash
    @($header,$found,"SHA-256 Dauerlauf.log $digest","BESTANDEN | $seconds Sekunden mit synthetischem Transport und erneut geöffnetem Profil. Code 0.") |
        Set-Content -LiteralPath $report
    Get-Content -LiteralPath $report | Write-Host
}
function Start-NativeTest {
    Confirm-Source
    $folder = Get-ChildItem -LiteralPath (Join-Path $repo 'artifacts') -Directory -Filter 'WB1-*' |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "SaarOSS-Mail-$version-Avalonia-Setup.exe") } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (!$folder) { throw 'Zuerst den Windows-Build (Menüpunkt 1) abschließen.' }
    & (Join-Path $PSScriptRoot 'Test-Windows-UpdateMenue.ps1') -Paketordner $folder.FullName -Version $version
}
Push-Location $repo
try {
    if ($Aktion -ne 'Menue') {
        switch ($Aktion) { 'Build' { Build-Candidate }; 'Tests' { Run-Tests }; 'Native' { Start-NativeTest }; 'Nachtest' { Start-PairCheck } }
    } else {
        $hadFailure = $false
        while ($true) {
            Write-Host ''
            Write-Host "SaarOSS Mail Avalonia $version - Windows-Prüfkandidat" -ForegroundColor Cyan
            Write-Host '1  Windows-Build, Live-NuGet-Audit und Testinstaller'
            Write-Host '2  Automatische Prüfungen inklusive 60-Sekunden-Kurztest'
            Write-Host '3  Native Menü- und Windows-Hello-Prüfung im neuen Testprofil'
            Write-Host '4  Optionaler Einzellauf (60 Sekunden oder 24 Stunden)'
            Write-Host '5  GnuPG, isolierte Installation, Upgrade von Alpha2.13 und Rollback'
            Write-Host '0  Beenden'
            switch (Read-Host 'Auswahl') {
                '0' { if ($hadFailure) { exit 1 }; return }
                '1' { try { Build-Candidate } catch { $hadFailure = $true; Write-Host "FEHLGESCHLAGEN | $_" -ForegroundColor Red } }
                '2' { try { Run-Tests } catch { $hadFailure = $true; Write-Host "FEHLGESCHLAGEN | $_" -ForegroundColor Red } }
                '3' { try { Start-NativeTest } catch { $hadFailure = $true; Write-Host "OFFEN/FEHLGESCHLAGEN | $_" -ForegroundColor Red } }
                '4' { try { Start-DurationTest } catch { $hadFailure = $true; Write-Host "OFFEN/FEHLGESCHLAGEN | $_" -ForegroundColor Red } }
                '5' {
                    try {
                        Confirm-Source
                        & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -File (Join-Path $repo 'Abnahme/Start.ps1')
                        if ($LASTEXITCODE -eq 2) { Write-Host 'OFFEN | Abnahme unvollständig.' -ForegroundColor Yellow }
                        elseif ($LASTEXITCODE -ne 0) { throw 'Abnahme fehlgeschlagen. Bitte Prüfbericht ansehen.' }
                    } catch { $hadFailure=$true; Write-Host "FEHLGESCHLAGEN | $_" -ForegroundColor Red }
                }
                default { Write-Host 'Bitte eine Zahl von 0 bis 5 eingeben.' }
            }
        }
    }
} finally { Pop-Location }
