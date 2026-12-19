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

function Test-Pruefpaket {
    param([Parameter(Mandatory)][string]$Root, [switch]$NurInstallation)
    Assert-NormalerPfad $Root
    $table = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    $manifestPath = Join-Path $Root 'SHA256SUMS.txt'
    Assert-NormalerPfad $manifestPath
    $lineNumber = 0
    foreach ($row in Get-Content -LiteralPath $manifestPath -Encoding ASCII) {
        $lineNumber++
        if ($row -cnotmatch '^([a-fA-F0-9]{64})  ([a-zA-Z0-9._/-]+)$') {
            throw [IO.InvalidDataException]::new("Ungültige SHA-256-Liste in Zeile $lineNumber.")
        }
        $relative = $Matches[2]
        $digest = $Matches[1].ToUpperInvariant()
        if ($relative -match '(^|/)\.{1,2}(/|$)|^/|/$|//|\.(?:/|$)' -or $table.ContainsKey($relative)) {
            throw [IO.InvalidDataException]::new("Ungültiger oder doppelter Dateiname in der SHA-256-Liste, Zeile $lineNumber.")
        }
        $table.Add($relative, $digest)
    }
    if ($table.Count -lt 3) { throw [IO.InvalidDataException]::new('Die SHA-256-Liste ist unvollständig.') }
    $prefix = $Root.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in Get-ChildItem -LiteralPath $Root -Force -Recurse) {
        if ($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw [IO.IOException]::new('Umleitung im Prüfpaket.') }
        if ($item.PSIsContainer -or $item.FullName -ceq $manifestPath) { continue }
        if (!$item.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw [IO.InvalidDataException]::new() }
        $relative = $item.FullName.Substring($prefix.Length).Replace('\', '/')
        if (!$table.ContainsKey($relative)) {
            throw [IO.InvalidDataException]::new('Im Paket liegt eine zusätzliche Datei außerhalb der SHA-256-Liste.')
        }
        if ($NurInstallation -and (Test-SeparaterPruefstart $relative)) { continue }
        if ((Get-FileHash -LiteralPath $item.FullName).Hash -cne $table[$relative]) {
            throw [IO.InvalidDataException]::new("SHA-256 stimmt nicht überein: $relative.")
        }
        $null = $seen.Add($relative)
    }
    foreach ($relative in ($table.Keys | Sort-Object)) {
        if ($NurInstallation -and (Test-SeparaterPruefstart $relative)) { continue }
        if (!$seen.Contains($relative)) { throw [IO.InvalidDataException]::new("Paketdatei fehlt: $relative.") }
    }
    return ,$table
}

function Test-SeparaterPruefstart([string]$Relative) {
    return $Relative -match '^Laufzeit/(OAuthRest|AvaloniaChecks|NuGetPruefer)\.(exe|dll|deps\.json|runtimeconfig\.json)$'
}

function Get-Installationsquellen {
    @(
        @{ Relative='Installer/SaarOSS-Mail-0.5.0-alpha1-Avalonia-Setup.exe'; Target='Alt.exe'; Hash='9794CE8E9D5568EC99494F27D374029DD30BB9BBE9EC01F5268AFBB403DC1421' },
        @{ Relative='Installer/SaarOSS-Mail-0.5.0-alpha2.1-Avalonia-Setup.exe'; Target='Neu.exe'; Hash='3AEE64186F7906A2FE9BED31D4850F543CDBC3E6642F8C6DF4BD18C447F77FEC' }
    )
}

function Get-Installationsmanifest([string]$Root) {
    $manifest = Test-Pruefpaket $Root -NurInstallation
    foreach ($inputFile in (Get-Installationsquellen)) {
        if (!$manifest.ContainsKey($inputFile.Relative) -or $manifest[$inputFile.Relative] -cne $inputFile.Hash) {
            throw [IO.InvalidDataException]::new("Mitgelieferter Installer stimmt nicht mit der freigegebenen SHA-256-Prüfsumme überein: $($inputFile.Relative).")
        }
    }
    foreach ($required in 'Abnahme.exe','Abnahme.dll','Abnahme.deps.json','Abnahme.runtimeconfig.json',
        'Alt.hash','Neu.hash','Build.txt','SaarOSS.Mail.Desktop.Avalonia.dll') {
        if (!$manifest.ContainsKey("Laufzeit/$required")) { throw [IO.InvalidDataException]::new("Der Installationsprüfer benötigt Laufzeit/$required.") }
    }
    return ,$manifest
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
