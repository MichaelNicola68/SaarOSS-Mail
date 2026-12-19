# Michael Nicola, SaarOSS Mail, GPL-3.0-only
param([Parameter(Mandatory)][string]$ResultFile,[Parameter(Mandatory)][string]$Expected)
$ErrorActionPreference = 'Stop'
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

function Format-Prueffehler([Management.Automation.ErrorRecord]$Record) {
    $details = @()
    for ($errorItem = $Record.Exception; $null -ne $errorItem; $errorItem = $errorItem.InnerException) {
        $details += "$($errorItem.GetType().Name), Code $('0x{0:X8}' -f $errorItem.HResult)"
    }
    $invocation = $Record.InvocationInfo
    $position = if ($invocation.ScriptName) { "$([IO.Path]::GetFileName($invocation.ScriptName)), Zeile $($invocation.ScriptLineNumber)" } else { 'Skriptposition nicht verfügbar' }
    $message = $Record.Exception.Message
    if ($message -notmatch '^(Paketdatei fehlt: [A-Za-z0-9._/-]+\.|SHA-256 stimmt nicht überein: [A-Za-z0-9._/-]+\.|Der Installationsprüfer benötigt Laufzeit/[A-Za-z0-9._/-]+\.|Mitgelieferter Installer stimmt nicht mit der freigegebenen SHA-256-Prüfsumme überein: Installer/[A-Za-z0-9._/-]+\.|Ungültige SHA-256-Liste in Zeile \d+\.|Ungültiger oder doppelter Dateiname in der SHA-256-Liste, Zeile \d+\.|Die SHA-256-Liste ist unvollständig\.|Im Paket liegt eine zusätzliche Datei außerhalb der SHA-256-Liste\.|Kopie des Prüfprogramms weicht ab: Laufzeit/[A-Za-z0-9._/-]+\.|Installer-Kopie weicht ab: (Alt|Neu)\.exe\.|Abschlussnachweis des Installationsprüfers fehlt \(Rückgabecode -?\d+\)\.|Der Installationsprüfer hat die Laufzeitgrenze erreicht\.|Der Prüferbericht fehlt oder überschreitet die zulässige Größe\.|Eine temporäre Testkennung ist bereits belegt\.|Umleitung im Prüfpaket\.|Ein Pfad des Prüflaufs ist umgeleitet\.)$') {
        $message = 'Windows oder der Prüfer konnte den Schritt nicht abschließen.'
    }
    return "$message $position ($($details -join ' · '))."
}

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
function Write-Result([string]$line) {
    Assert-NormalerPfad $ResultFile
    Add-Content -LiteralPath $ResultFile -Value $line -Encoding UTF8
}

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
    $payload = Join-Path $resultDir 'Paket'
    $list = Join-Path $resultDir 'Paket.sha256'
    $dotnet = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet\dotnet.exe'
    foreach ($location in $payload,$list,$dotnet) { Assert-NormalerPfad $location }
    if ($Expected -cnotmatch '^[A-F0-9]{64}$' -or (Get-FileHash -LiteralPath $list).Hash -cne $Expected) { throw 'Manifest verändert.' }
    $manifest = @{}
    foreach ($line in [IO.File]::ReadAllLines($list)) {
        if ($line -cnotmatch '^([A-F0-9]{64})  ([a-zA-Z0-9][a-zA-Z0-9.-]+)$') { throw 'Pfad im Manifest ungültig.' }
        $file = $Matches[2]
        $digest = $Matches[1]
        $source = Join-Path $payload $file
        Assert-NormalerPfad $source
        if ($manifest.ContainsKey($file) -or (Get-FileHash -LiteralPath $source).Hash -cne $digest) { throw 'Datei weicht ab.' }
        $manifest[$file]=$digest
    }
    foreach ($file in 'Pruefung.dll','Pruefung.deps.json','Pruefung.runtimeconfig.json','SaarOSS.Mail.Core.dll','SaarOSS.Mail.Platform.Desktop.dll','SaarOSS-Mail-0.9.0-beta1-Avalonia-Setup.exe','SaarOSS-Mail-0.9.0-beta1-Avalonia-win-x64.zip') {
        if (!$manifest.ContainsKey($file)) { throw 'Unvollständiges Prüfprogramm.' }
    }
    $withOld = $manifest.ContainsKey('SaarOSS-Mail-0.5.0-alpha2.13-Avalonia-Setup.exe')
    if ($withOld -ne $manifest.ContainsKey('SaarOSS-Mail-0.5.0-alpha2.13-Avalonia-win-x64.zip')) { throw 'Unvollständige Vorversion.' }
    Write-Result 'BESTANDEN | Dateien erneut mit SHA-256 abgeglichen.'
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
    foreach ($relative in $manifest.Keys) {
        $source = Join-Path $payload $relative
        $target = Join-Path $workspace $relative
        Assert-NormalerPfad $source
        [IO.File]::Copy($source,$target,$false)
        if ((Get-FileHash -LiteralPath $target).Hash -cne $manifest[$relative]) { throw 'Kopie weicht ab.' }
    }
    $phase = 'Installationsszenarien im temporären Standardkonto ausführen'
    $credentials = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$account",$secret)
    foreach ($variable in 'DOTNET_STARTUP_HOOKS','DOTNET_ADDITIONAL_DEPS','DOTNET_SHARED_STORE','CORECLR_ENABLE_PROFILING','COR_ENABLE_PROFILING') {
        [Environment]::SetEnvironmentVariable($variable,$null,'Process')
    }
    $child = Start-Process -FilePath $dotnet -ArgumentList 'Pruefung.dll','install',$account,$accountSid.Value -WorkingDirectory $workspace -Credential $credentials -LoadUserProfile -PassThru -WindowStyle Hidden
    $null = $child.Handle
    if (!$child.WaitForExit(900000)) {
        throw [TimeoutException]::new('Der Installationsprüfer hat die Laufzeitgrenze erreicht.')
    }
    $child.WaitForExit()
    $phase = 'Den Ergebnisbericht des Testkontos auswerten'
    $log = Join-Path $childReport 'Ergebnis.log'
    if (!(Test-Path -LiteralPath $log -PathType Leaf)) { throw [IO.InvalidDataException]::new('Der Prüferbericht fehlt oder überschreitet die zulässige Größe.') }
    Assert-NormalerPfad $log
    if ((Get-Item -LiteralPath $log).Length -gt 262144) { throw [IO.InvalidDataException]::new('Der Prüferbericht fehlt oder überschreitet die zulässige Größe.') }
    $observed = @(Get-Content -LiteralPath $log -Encoding UTF8)
    foreach ($line in $observed) {
        if ($line -match '^(SCHRITT|FEHLER|PROZESS|DATEN_OK|DATEIEN_OK|FENSTER_OK|LIZENZ_OK|OFFEN) \| ') { Write-Result $line }
    }
    $required = @('NEU_OK','ENTFERNT_OK')
    if ($withOld) { $required += @('ROLLBACK_OK','UPGRADE_OK','ENTFERNT_UPGRADE_OK') }
    $required += 'ENDE_OK'
    foreach ($proof in $required) {
        if ($observed -cnotcontains $proof) {
            Write-Result "OFFEN | Fehlender Nachweis $proof"
            throw [IO.InvalidDataException]::new("Kein Nachweis für $proof")
        }
        Write-Result "BESTANDEN | $proof"
    }
    if ($child.ExitCode -ne 0 -or $observed[-1] -cne 'ENDE_OK') { throw "Unvollständiger Lauf, Code $($child.ExitCode)" }
    if ($withOld) { Write-Result 'INSTALLATION_OK' }
    else { Write-Result 'TEILTEST_OK' }
} catch {
    $failed = $true
    Write-Result "FEHLGESCHLAGEN | Installationsprüfung · $phase · $(Format-Prueffehler $_)"
} finally {
    $busy = $null -ne $child -and !$child.HasExited
    if ($accountSid) {
        try {
            if ($busy) { Disable-LocalUser -SID $accountSid; throw [InvalidOperationException]::new() }
            $current = Get-LocalUser -SID $accountSid
            if ($current.Name -cne $account) { throw [IO.InvalidDataException]::new() }
            Disable-LocalUser -SID $accountSid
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
