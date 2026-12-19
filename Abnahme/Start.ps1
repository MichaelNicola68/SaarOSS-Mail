# SaarOSS Mail, Michael Nicola, GPL-3.0-only
[CmdletBinding()]
param([string]$VorversionOrdner)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$base = $PSScriptRoot
$libs = @('SaarOSS.Mail.Core.dll','SaarOSS.Mail.Platform.Desktop.dll','MimeKit.Core.dll','BouncyCastle.Cryptography.dll','DnsClient.dll')
function Hash([string]$path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Log([string]$line) {
    Write-Host $line
    Add-Content -LiteralPath $report -Value $line -Encoding utf8
}
# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
function Assert-NormalerPfad {
    param([Parameter(Mandatory)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    do {
        if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw [IO.IOException]::new('Ein Pfad des Prüflaufs ist umgeleitet.')
        }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory }
        else { $item = $item.Parent }
    } while ($null -ne $item)
}

function Test-Set {
    $items = @('Start.ps1','Isoliert.ps1','Code/Installation.cs','Code/Gegenprobe.cs','Code/Pruefung.csproj')
    $lines = [IO.File]::ReadAllLines((Join-Path $base 'SHA256SUMS.txt'))
    if ($lines.Count -ne $items.Count) { throw 'Prüfarchiv unvollständig.' }
    foreach ($item in $items) {
        $path = Join-Path $base $item
        Assert-NormalerPfad $path
        if ($lines -cnotcontains "$(Hash $path)  $item") { throw "Prüfpaket verändert oder unvollständig. Bitte neu entpacken. $item" }
    }
}
function Find-Set([string]$version,[string]$artifacts,[string]$prefix) {
    $stem="SaarOSS-Mail-$version-Avalonia"
    $names=@("$stem-win-x64.zip","$stem-Setup.exe","$stem-Setup.zip")
    $folder=$null
    if ([IO.Directory]::Exists($artifacts)) {
        Assert-NormalerPfad $artifacts
        $dirs=Get-ChildItem -LiteralPath $artifacts -Directory -Filter "$prefix-*" |
            Where-Object { $_.Name -cmatch ('^'+[regex]::Escape($prefix)+'-[a-f0-9]{8}$') } |
            Sort-Object LastWriteTimeUtc -Descending
        foreach ($d in $dirs) {
            Assert-NormalerPfad $d.FullName
            if ([IO.File]::Exists((Join-Path $d.FullName 'SHA256SUMS.txt'))) { $folder=$d.FullName; break }
        }
    }
    if (!$folder) { Log "OFFEN | Kein abgeschlossener Build $prefix unter $artifacts."; return }
    Log "$version | $folder"
    $proof=Join-Path $folder 'Sicherheitsnachweise/Build-Nachweis.json'
    $sums=Join-Path $folder 'SHA256SUMS.txt'
    Assert-NormalerPfad $proof
    Assert-NormalerPfad $sums
    $info=Get-Content -LiteralPath $proof -Raw | ConvertFrom-Json
    $win=$info.plattformen.'win-x64'
    if ($info.version -cne $version -or $info.pruefumfang -cne 'windows-only' -or
        $win.archiv -cne $names[0] -or $win.sha256 -notmatch '^[a-f0-9]{64}$') { throw 'Windows-Build-Nachweis passt nicht zum Prüfstand.' }
    $lines=[IO.File]::ReadAllLines($sums)
    foreach ($name in $names) {
        $source=Join-Path $folder $name
        $expected=@($lines | Where-Object { $_ -match ('^[a-f0-9]{64}  '+[regex]::Escape($name)+'$') })
        if ($expected.Count -ne 1) { throw "Kein eindeutiger SHA-256-Eintrag für $name" }
        $sha=$expected[0].Substring(0,64)
        if ((Hash $source) -ine $sha) { throw "SHA-256 stimmt nicht für $name" }
        Assert-NormalerPfad $source
        Assert-NormalerPfad "$source.sha256"
        $side=[IO.File]::ReadAllLines("$source.sha256")
        if ($side.Count -ne 1 -or $side[0] -cne $expected[0]) { throw "Einzelprüfsumme weicht ab. $name" }
        if ($name -ceq $names[0] -and $sha -ine $win.sha256) { throw 'Windows-ZIP passt nicht zum Build-Nachweis.' }
        if ($name -ceq "$stem-Setup.zip") {
            $archive=[IO.Compression.ZipFile]::OpenRead($source)
            try {
                $entry=$archive.GetEntry("$stem-Setup/$stem-Setup.exe")
                if ($archive.Entries.Count -ne 2 -or !$entry -or !$archive.GetEntry("$stem-Setup/$stem-Setup.exe.sha256") -or
                    $entry.Length -ne (Get-Item -LiteralPath (Join-Path $payload "$stem-Setup.exe")).Length) { throw 'Setup-Archiv unerwartet.' }
                $stream=$entry.Open()
                try { $embedded=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
                if ($embedded -cne (Hash (Join-Path $payload "$stem-Setup.exe"))) { throw 'Installer und Setup-Archiv weichen voneinander ab.' }
            } finally { $archive.Dispose() }
            Log "BESTANDEN | $name | $sha"
            continue
        }
        $copy=Join-Path $payload $name
        [IO.File]::Copy($source,$copy,$false)
        if ((Hash $copy) -ine $sha) { throw "SHA-256-Kopierfehler bei $name" }
        Log "BESTANDEN | $name | $sha"
    }
    return (Join-Path $payload $names[0])
}
function Build-Runner([string]$archive) {
    $lib=Join-Path $build 'lib'
    [void][IO.Directory]::CreateDirectory($lib)
    foreach ($file in 'Pruefung.csproj','Installation.cs','Gegenprobe.cs') {
        [IO.File]::Copy((Join-Path $base "Code/$file"),(Join-Path $build $file),$false)
    }
    $zip=[IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($dll in $libs) {
            $entryName=[IO.Path]::GetFileNameWithoutExtension($archive)+'/'+$dll
            $entries=@($zip.Entries | Where-Object FullName -ceq $entryName)
            if ($entries.Count -ne 1 -or $entries[0].Length -gt 100MB) { throw "Bibliothek fehlt oder ist nicht eindeutig. $dll" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[0],(Join-Path $lib $dll))
        }
    } finally { $zip.Dispose() }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_NOLOGO='1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1'
    $project=Join-Path $build 'Pruefung.csproj'
    Push-Location -LiteralPath $build
    try {
        & $dotnet build $project -m:1 -c Release -o $payload -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false 2>&1 |
          Tee-Object -FilePath (Join-Path $run 'Build.log') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Der lokale Build des Prüfhelfers ist fehlgeschlagen. Siehe Build.log.' }
    } finally { Pop-Location }
    foreach ($dll in $libs) {
        if ((Hash (Join-Path $lib $dll)) -cne (Hash (Join-Path $payload $dll))) { throw "Bibliothek weicht ab. $dll" }
    }
    Log 'BESTANDEN | Prüfhelfer mit den Bibliotheken aus dem Windows-ZIP der Beta 1 gebaut.'
}
function Find-Gpg {
    $choices=foreach ($dir in @($env:ProgramFiles, [Environment]::GetEnvironmentVariable('ProgramFiles(x86)'),"$env:LOCALAPPDATA\Programs")) {
        if ($dir) {
            foreach ($rel in 'GnuPG\bin','Gpg4win\bin','Git\usr\bin') { Join-Path $dir "$rel\gpg.exe" }
        }
    }
    $choices+=@(Get-Command gpg.exe -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object Source)
    foreach ($exe in $choices) {
        if ([IO.File]::Exists($exe) -and [IO.File]::Exists((Join-Path (Split-Path $exe) 'gpgconf.exe'))) { return $exe }
    }
    $exe=(Read-Host 'GnuPG fehlt. Pfad zu gpg.exe einfügen oder mit Enter überspringen').Trim().Trim('"').Trim("'")
    if ($exe -and [IO.File]::Exists($exe) -and [IO.Path]::GetFileName($exe) -ieq 'gpg.exe' -and [IO.File]::Exists((Join-Path (Split-Path $exe) 'gpgconf.exe'))) { return [IO.Path]::GetFullPath($exe) }
}
function Clear-TestFolder([string]$dir) {
    if (!(Test-Path -LiteralPath $dir)) { return }
    if ((Get-Item -LiteralPath $dir -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-ChildItem -LiteralPath $dir -Recurse -Force -Attributes ReparsePoint)) { throw "Umleitung im Prüfverzeichnis. Bitte prüfen. $dir" }
    Remove-Item -LiteralPath $dir -Force -Recurse
}
function Run-Gpg {
    $gpg=Find-Gpg
    if (!$gpg) { Log 'OFFEN | GnuPG mit gpgconf.exe nicht gefunden.'; return 2 }
    Log "GnuPG | $gpg"
    $temp=Join-Path $env:LOCALAPPDATA ('Sg-'+$id.Substring(0,10))
    $logfile=Join-Path $run 'GnuPG.log'
    New-Item -Path $temp -ItemType Directory | Out-Null
    try {
        & $dotnet (Join-Path $payload 'Pruefung.dll') gpg $gpg $temp 2>&1 | Tee-Object -FilePath $logfile | Out-Host
        if ($LASTEXITCODE -ne 0 -or [IO.File]::ReadAllLines($logfile) -cnotcontains 'GPG_OK') { throw 'GnuPG-Gegenprobe fehlgeschlagen. Siehe GnuPG.log.' }
    } finally { Clear-TestFolder $temp }
    Log 'BESTANDEN | GnuPG, Schlüssel, gegenseitige Entschlüsselung und PGP/MIME-Signaturen.'
    return 0
}
function Run-Installation([bool]$old) {
    if (!$old) { Log 'OFFEN | Alpha2.13 fehlt. Upgrade und Rollback werden ausgelassen.' }
    $list=Join-Path $run 'Paket.sha256'
    $lines=foreach($file in Get-ChildItem -LiteralPath $payload -File) {
        if ($file.Name -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9.-]+$') { throw 'Unerwarteter Dateiname im Prüfprogramm.' }
        "$(Hash $file.FullName)  $($file.Name)"
    }
    [IO.File]::WriteAllLines($list,[string[]]$lines)
    $sha=Hash $list
    $driver=Join-Path $base 'Isoliert.ps1'
    $result=Join-Path $run 'Installation.txt'
    Write-Host 'Weiter nur mit deinen eigenen oben angezeigten Builds. Vorhandene Installationen bleiben unberührt.'
    Write-Host 'Windows legt ein separates lokales Standardkonto an und entfernt es mit den Testdaten nach dem Lauf.'
    Write-Host 'Während der Prüfung können sich Testfenster kurz öffnen. Bitte bis zum Ergebnis warten.'
    if ((Read-Host 'Mit ISOLIERT bestätigen, sonst mit Enter auslassen') -cne 'ISOLIERT') { Log 'OFFEN | Installation ausgelassen.'; return 2 }
    Assert-NormalerPfad $driver
    $guard=[IO.File]::Open($driver,'Open','Read','Read')
    try {
    Test-Set
    if ((Hash $driver) -cne '4DB147958FB9829E98025111CEE6C0C5A95CA92E6C1746690AB13BD122310FC5') { throw 'Installationsprüfer weicht ab.' }
    $ps=Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
    $argsText='-NoLogo -NoProfile -NonInteractive -File "{0}" -ResultFile "{1}" -Expected {2}' -f $driver,$result,$sha
    Log 'START | Isolierte Windows-Installation. Bitte die Windows-Abfrage beachten.'
    try {
        $p=Start-Process -FilePath $ps -ArgumentList $argsText -Verb RunAs -Wait -PassThru
    } catch {
        if ($_.Exception.NativeErrorCode -eq 1223) { Log 'OFFEN | Windows-Bestätigung abgebrochen.'; return 2 }
        throw
    }
    } finally { $guard.Dispose() }
    if (![IO.File]::Exists($result)) { throw 'Kein Installationsbericht. Bitte auch die Windows-Skriptrichtlinie prüfen.' }
    $data=[IO.File]::ReadAllLines($result)
    foreach ($line in $data) { Log $line }
    if ($data -cnotcontains 'BESTANDEN | Temporäres Standardkonto und Testprofil entfernt.' -or
        $data -cnotcontains 'BESTANDEN | Temporäre Installationskopien entfernt.') { throw 'Bereinigung unvollständig. Bitte Installation.txt kontrollieren.' }
    if ($p.ExitCode -ne 0) { throw 'Installationstest fehlgeschlagen. Bereinigung bestätigt. Siehe FEHLER in Installation.txt.' }
    if (!$old -and $data -ccontains 'TEILTEST_OK') { Log 'BESTANDEN | Neuinstallation, Start, Datenerhalt und Deinstallation. Versionswechsel bleibt offen.'; return 2 }
    if (!$old -or $data -cnotcontains 'INSTALLATION_OK') { throw 'Vollständiger Installationsnachweis fehlt.' }
    Log 'BESTANDEN | Neuinstallation, Upgrade, Datenerhalt, Rollback, Wiederherstellung und Deinstallation.'
    return 0
}
# HAUPTSTART
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Windows x64 mit PowerShell 7 erforderlich.' }
Test-Set
$dotnet=Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (![IO.File]::Exists($dotnet)) { throw 'Bitte .NET SDK 10 x64 installieren.' }
$parent=Split-Path -Parent $base
Write-Host 'Windows-Abnahme für Beta 1 mit GnuPG und isoliertem Installationstest.'
Write-Host 'Die Prüfsummen belegen den Abgleich mit den lokalen Builds. Prüfe deren Herkunft vor der Bestätigung.'
$id=[guid]::NewGuid().ToString('N')
$run=Join-Path ([IO.Path]::GetTempPath()) "SaarOSS-Windows-Pruefung-$id"
New-Item -Path $run -ItemType Directory | Out-Null
$payload=Join-Path $run 'Paket'
$build=Join-Path $run 'Build'
$report=Join-Path $run 'Pruefbericht.txt'
$code=0
try {
    Log "SaarOSS Mail 0.9.0-beta1 | Windows | $(Get-Date -Format s)"
    Log "Bericht | $report"
    New-Item -Path $payload -ItemType Directory | Out-Null
    $current=Find-Set '0.9.0-beta1' (Join-Path $parent 'artifacts') 'WB1'
    if ($current) {
        Build-Runner $current
        try { $g=Run-Gpg; if ($g -ne 0) { $code=2 } }
        catch { Log "FEHLGESCHLAGEN | GnuPG | $($_.Exception.Message)"; $code=1 }
        $previous = if ($VorversionOrdner) { (Resolve-Path -LiteralPath $VorversionOrdner -ErrorAction Stop).Path }
            else { Join-Path (Split-Path -Parent $parent) 'Saar5213' }
        $old=Find-Set '0.5.0-alpha2.13' (Join-Path $previous 'artifacts') 'W5213'
        $i=Run-Installation ([bool]$old)
        if ($i -ne 0 -and $code -eq 0) { $code=2 }
    } else { Log 'OFFEN | Erst Menüpunkt 1 für Beta 1 erfolgreich abschließen.'; $code=2 }
} catch { Log "FEHLGESCHLAGEN | Zeile $($_.InvocationInfo.ScriptLineNumber) | $($_.Exception.Message)"; $code=1 }
finally {
    foreach ($dir in $build,$payload) {
        try { Clear-TestFolder $dir } catch { Log "FEHLGESCHLAGEN | Temporärer Ordner nicht entfernt. $dir"; $code=1 }
    }
    Log "ENDE | Rückgabecode $code | 0 = Auswahl bestanden, 1 = Fehler, 2 = unvollständig"
    $last=$report
    try {
        $copy=Join-Path $parent "artifacts/AbnahmeB1-$id"
        New-Item -ItemType Directory -Path $copy | Out-Null
        foreach ($name in 'Pruefbericht.txt','Installation.txt','GnuPG.log','Build.log','Paket.sha256') {
            $file=Join-Path $run $name
            if ([IO.File]::Exists($file)) { [IO.File]::Copy($file,(Join-Path $copy $name),$false) }
        }
        $last=Join-Path $copy 'Pruefbericht.txt'
    } catch { Write-Host 'Der Originalbericht bleibt im temporären Ordner.' }
    Write-Host "Prüfbericht | $last"
    try { Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\notepad.exe') -ArgumentList ('"'+$last+'"') } catch {}
}
exit $code
