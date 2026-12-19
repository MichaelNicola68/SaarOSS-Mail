# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
param([string]$ResultFile, [switch]$IsoliertePruefung, [switch]$NurVorpruefung)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Pruefpaket.ps1')
if ($NurVorpruefung) {
    try {
        $null = Get-Installationsmanifest $PSScriptRoot
        Write-Output 'BESTANDEN | Vorprüfung. Beide Installer und alle Dateien für den Installationslauf sind vollständig verifiziert.'
        exit 0
    } catch {
        Write-Output ('FEHLGESCHLAGEN | Vorprüfung · ' + (Format-Prueffehler $_))
        exit 1
    }
}
if (!$IsoliertePruefung) { throw 'Starte die ausdrücklich bestätigte Installationsprüfung über das Prüfmenü.' }
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Windows-Administratorbestätigung fehlt.'
}
$ResultFile = [IO.Path]::GetFullPath($ResultFile)
$resultDir = Split-Path -Parent $ResultFile
if ([IO.Path]::GetFileName($ResultFile) -cne 'Installation.txt' -or
    (Split-Path -Leaf $resultDir) -cnotmatch '^SaarOSS-Windows-Pruefung-[0-9a-f]{32}$' -or
    !(Test-Path -LiteralPath (Join-Path $resultDir 'Pruefbericht.txt') -PathType Leaf) -or
    (Test-Path -LiteralPath $ResultFile)) { throw 'Ungültiger Ergebnisordner.' }
Assert-NormalerPfad $resultDir
$newResult = [IO.File]::Open($ResultFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$newResult.Dispose()
function Write-Result([string]$line) { Add-Content -LiteralPath $ResultFile -Value $line -Encoding UTF8 }

$guid = [Guid]::NewGuid().ToString('N')
$account = 'SaarQA' + $guid.Substring(0,10)
$common = [Environment]::GetFolderPath('CommonApplicationData')
$workspace = Join-Path $common ('SaarOSS-Abnahme-' + $guid)
$accountSid = $null
$accountAttempted = $false
$createdDirectory = $false
$child = $null
$failed = $false
$phase = 'Installationsdateien prüfen'

try {
    $manifest = Get-Installationsmanifest $PSScriptRoot
    $inputs = Get-Installationsquellen
    Write-Result 'BESTANDEN | Installationsprüfung · Die Installationsdateien wurden im Administratorprozess erneut verifiziert.'
    $phase = 'Temporäre Testkennung prüfen'
    Assert-NormalerPfad $common
    if ((Test-Path -LiteralPath $workspace) -or (Test-Path -LiteralPath (Join-Path 'C:\Users' $account)) -or
        (Get-LocalUser | Where-Object Name -eq $account)) { throw [IO.IOException]::new('Eine temporäre Testkennung ist bereits belegt.') }

    $phase = 'Temporäres Standardkonto anlegen'
    $random = [byte[]]::new(32)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($random); $secret = ConvertTo-SecureString ('T7!a' + [Convert]::ToBase64String($random)) -AsPlainText -Force }
    finally { [Array]::Clear($random,0,$random.Length); $rng.Dispose() }
    $accountAttempted = $true
    $user = New-LocalUser -Name $account -Password $secret -Description 'Temporäre SaarOSS-Installationsabnahme' -AccountExpires (Get-Date).AddHours(2)
    $accountSid = $user.SID
    Write-Result "BESTANDEN | Installationsprüfung · Temporäres Testkonto angelegt: $account."
    $phase = 'Standardkontorechte und getrennten Arbeitsordner einrichten'
    $group = Get-LocalGroup -SID 'S-1-5-32-545'
    if (!(Get-LocalGroupMember -Group $group | Where-Object { $_.SID -eq $accountSid })) { Add-LocalGroupMember -Group $group -Member $user }
    New-Item -ItemType Directory -Path $workspace | Out-Null
    $createdDirectory = $true
    $acl = Get-Acl -LiteralPath $workspace
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($accountSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $workspace -AclObject $acl
    $childReport = Join-Path $workspace 'Bericht'
    New-Item -ItemType Directory -Path $childReport | Out-Null
    $reportAcl = Get-Acl -LiteralPath $childReport
    $reportAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($accountSid,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $childReport -AclObject $reportAcl

    $phase = 'Verifizierte Installationsdateien in den isolierten Arbeitsordner kopieren'
    foreach ($relative in ($manifest.Keys | Where-Object { $_ -clike 'Laufzeit/*' -and !(Test-SeparaterPruefstart $_) })) {
        $source = Join-Path $PSScriptRoot $relative
        $target = Join-Path $workspace $relative.Substring('Laufzeit/'.Length)
        Assert-NormalerPfad $source
        $targetDirectory = Split-Path -Parent $target
        if (!(Test-Path -LiteralPath $targetDirectory -PathType Container)) {
            New-Item -ItemType Directory -Path $targetDirectory -Force | Out-Null
        }
        Copy-Item -LiteralPath $source -Destination $target
        if ((Get-FileHash -LiteralPath $target).Hash -cne $manifest[$relative]) {
            throw [IO.InvalidDataException]::new("Kopie des Prüfprogramms weicht ab: $relative.")
        }
    }
    foreach ($inputFile in $inputs) {
        $target = Join-Path $workspace $inputFile.Target
        $source = Join-Path $PSScriptRoot $inputFile.Relative
        Assert-NormalerPfad $source
        Copy-Item -LiteralPath $source -Destination $target
        if ((Get-FileHash -LiteralPath $target).Hash -cne $inputFile.Hash) {
            throw [IO.InvalidDataException]::new("Installer-Kopie weicht ab: $($inputFile.Target).")
        }
    }
    $phase = 'Installationsszenarien im temporären Standardkonto ausführen'
    $credentials = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$account",$secret)
    $child = Start-Process -FilePath (Join-Path $workspace 'Abnahme.exe') -ArgumentList $account -WorkingDirectory $workspace -Credential $credentials -LoadUserProfile -PassThru -WindowStyle Hidden
    $null = $child.Handle
    if (!$child.WaitForExit(900000)) { throw [TimeoutException]::new('Der Installationsprüfer hat die Laufzeitgrenze erreicht.') }
    $child.WaitForExit()
    $phase = 'Den Ergebnisbericht des Testkontos auswerten'
    $log = Join-Path $childReport 'Ergebnis.log'
    if (!(Test-Path -LiteralPath $log -PathType Leaf)) { throw [IO.InvalidDataException]::new('Der Prüferbericht fehlt oder überschreitet die zulässige Größe.') }
    Assert-NormalerPfad $log
    if ((Get-Item -LiteralPath $log).Length -gt 262144) { throw [IO.InvalidDataException]::new('Der Prüferbericht fehlt oder überschreitet die zulässige Größe.') }
    $observed = @(Get-Content -LiteralPath $log -Encoding UTF8)
    foreach ($line in ($observed | Where-Object { $_ -match '^FEHLER · [A-Za-z0-9]+Exception$|^PROZESS · (Start|Entfernung|Upgrade)-(Alt|Neu)\.log · Code -?\d+$|^PROZESS · Fehler\.log · Code -?\d+$' })) {
        Write-Result "DETAIL | Installationsprüfer · $line"
    }
    $signals = [ordered]@{
        'Neuinstallation Alpha2.1' = @('^BESTANDEN · Erstinstallation Version Neu$')
        'Upgrade Alpha1 auf Alpha2.1' = @('^BESTANDEN · Upgrade Version Alt auf 0\.5\.0-alpha2\.1 und verifizierte Programmsicherung\.$')
        'Signaturgeprüfter Versionswechsel im Prüfer' = @('^BESTANDEN · Echter Upgrade-Installer per Signatur', '^BESTANDEN · Upgrade Version Alt auf 0\.5\.0-alpha2\.1')
        'Kennwort- und Datenerhalt' = @('^BESTANDEN · Nach Upgrade von Alt · Konto, Kennwort, OAuth-Token,', '^BESTANDEN · Nach Wiederanlauf von 0\.5\.0-alpha2\.1 · Konto, Kennwort, OAuth-Token,')
        'Rollback nach Installationsfehler' = @('^BESTANDEN · Erzwungener Installationsfehler', '^BESTANDEN · Nach Rollback · Konto, Kennwort, OAuth-Token,')
        'Wiederherstellung' = @('^BESTANDEN · Wiederherstellung in separater Ablage')
        'Deinstallation mit Datenerhalt' = @('^BESTANDEN · Nach Deinstallation \(Ausgangspunkt Version Neu\)', '^BESTANDEN · Nach Deinstallation \(Ausgangspunkt Version Alt\)')
        'Start und Beenden der installierten Ausgabe' = @('^BESTANDEN · Installiertes Hauptfenster Version Neu gestartet und regulär beendet\. Code 0\.$')
    }
    $unconfirmed = @()
    foreach ($signal in $signals.GetEnumerator()) {
        $confirmed = $true
        foreach ($expression in $signal.Value) { if (!($observed -match $expression)) { $confirmed = $false; break } }
        if ($confirmed) { Write-Result ('BESTANDEN | ' + $signal.Key) }
        else { $unconfirmed += $signal.Key }
    }
    foreach ($name in $unconfirmed) {
        Write-Result "NICHT AUSGEFÜHRT | Installationsprüfung · Kein Nachweis im Prüferbericht für: $name."
    }
    if ($child.ExitCode -ne 0 -or $observed.Count -eq 0 -or $observed[-1] -notlike 'ABGESCHLOSSEN *' -or $unconfirmed.Count -ne 0) {
        throw [IO.InvalidDataException]::new("Abschlussnachweis des Installationsprüfers fehlt (Rückgabecode $($child.ExitCode)).")
    }
    Write-Result 'BESTANDEN | Installationsprüfung vollständig bestätigt.'
} catch {
    $failed = $true
    Write-Result "FEHLGESCHLAGEN | Installationsprüfung · $phase · $(Format-Prueffehler $_)"
} finally {
    $busy = $null -ne $child -and !$child.HasExited
    if ($accountSid) {
        try {
            if ($busy) { throw [InvalidOperationException]::new() }
            $current = Get-LocalUser -SID $accountSid
            if ($current.Name -cne $account) { throw [IO.InvalidDataException]::new() }
            for ($attempt=0; $attempt -lt 20; $attempt++) {
                $profile = Get-CimInstance -ClassName Win32_UserProfile -Filter "SID='$($accountSid.Value)'"
                if (!$profile -or !$profile.Loaded) { break }
                Start-Sleep -Seconds 1
            }
            if ($profile) {
                $expectedProfile = Join-Path 'C:\Users' $account
                if ($profile.Special -or $profile.Loaded -or $profile.LocalPath -ine $expectedProfile -or $profile.SID -ne $accountSid.Value) { throw [IO.InvalidDataException]::new() }
                Assert-NormalerPfad $expectedProfile
                Remove-CimInstance -InputObject $profile
            }
            Remove-LocalUser -SID $accountSid
            if ((Get-LocalUser -SID $accountSid -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath "C:\Users\$account")) { throw [IO.IOException]::new() }
            Write-Result 'BESTANDEN | Temporäres Standardkonto und Testprofil entfernt.'
        } catch { $failed=$true; Write-Result "FEHLGESCHLAGEN | Bereinigung · Testkonto $account oder Testprofil benötigt Prüfung. $(Format-Prueffehler $_)" }
    } elseif ($accountAttempted) {
        $failed=$true
        Write-Result "FEHLGESCHLAGEN | Bereinigung · Für $account konnte keine vom Prüfer erzeugte Identität belegt werden. Eine manuelle Kontrolle ist erforderlich."
    } else {
        Write-Result 'NICHT AUSGEFÜHRT | Bereinigung · Der Prüfer hat kein Testkonto angelegt.'
    }
    if ($createdDirectory) {
        try {
            if ($busy) { throw [InvalidOperationException]::new() }
            Assert-NormalerPfad $workspace
            $resolved = (Resolve-Path -LiteralPath $workspace).Path
            if ($resolved -cne (Join-Path $common ('SaarOSS-Abnahme-' + $guid)) -or
                (Get-ChildItem -LiteralPath $resolved -Recurse -Force -Attributes ReparsePoint)) { throw [IO.IOException]::new() }
            Remove-Item -LiteralPath $resolved -Recurse -Force
            Write-Result 'BESTANDEN | Temporäre Installationskopien entfernt.'
        } catch { $failed=$true; Write-Result "FEHLGESCHLAGEN | Bereinigung · Temporäre Installationskopien benötigen Prüfung. $(Format-Prueffehler $_)" }
    }
    if ($child) { $child.Dispose() }
}
if ($failed) { exit 1 }
exit 0
