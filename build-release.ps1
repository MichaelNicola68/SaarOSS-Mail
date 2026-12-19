# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$RuntimeIdentifier = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$mainProject = Join-Path $PSScriptRoot 'src\SaarOSS.Mail\SaarOSS.Mail.csproj'
$updaterProject = Join-Path $PSScriptRoot 'src\SaarOSS.Mail.Updater\SaarOSS.Mail.Updater.csproj'
$output = Join-Path $PSScriptRoot "artifacts\publish\$RuntimeIdentifier"
$updaterOutput = Join-Path $PSScriptRoot "artifacts\updater\$RuntimeIdentifier"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK 10 wurde nicht gefunden. Bitte .NET 10 SDK installieren und PowerShell neu starten.'
}
$version = (& dotnet --version).Trim()
if ([version]($version.Split('-')[0]) -lt [version]'10.0.100') {
    throw "Mindestens .NET SDK 10.0.100 wird benötigt; gefunden: $version"
}

Write-Host 'Stelle NuGet-Abhängigkeiten wieder her ...' -ForegroundColor Cyan
dotnet restore $mainProject
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore der Hauptanwendung ist fehlgeschlagen.' }
dotnet restore $updaterProject
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore des Update-Helfers ist fehlgeschlagen.' }

if (Test-Path $output) { Remove-Item $output -Recurse -Force }
if (Test-Path $updaterOutput) { Remove-Item $updaterOutput -Recurse -Force }
New-Item -ItemType Directory -Force -Path $output, $updaterOutput | Out-Null

Write-Host "Veröffentliche SaarOSS Mail für $RuntimeIdentifier ..." -ForegroundColor Cyan
dotnet publish $mainProject -c Release -r $RuntimeIdentifier --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=embedded -o $output
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish der Hauptanwendung ist fehlgeschlagen.' }

$iconOutput = Join-Path $output 'Assets'
New-Item -ItemType Directory -Force -Path $iconOutput | Out-Null
Copy-Item (Join-Path (Split-Path -Parent $mainProject) 'Assets\saaross-mail.ico') (Join-Path $iconOutput 'saaross-mail.ico') -Force

Write-Host 'Veröffentliche separaten Update-Helfer ...' -ForegroundColor Cyan
dotnet publish $updaterProject -c Release -r $RuntimeIdentifier --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $updaterOutput
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish des Update-Helfers ist fehlgeschlagen.' }

$updaterExe = Join-Path $updaterOutput 'SaarOSS.Mail.Updater.exe'
if (-not (Test-Path $updaterExe)) { throw 'Die veröffentlichte Update-Helfer-EXE wurde nicht gefunden.' }
Copy-Item $updaterExe (Join-Path $output 'SaarOSS.Mail.Updater.exe') -Force

Write-Host 'Erzeuge Update-Paket (ohne den laufenden Update-Helfer) ...' -ForegroundColor Cyan
$packageDir = Join-Path $PSScriptRoot "artifacts\packages\$RuntimeIdentifier"
New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
$packageZip = Join-Path $packageDir 'SaarOSS-Mail-update-build.zip'
if (Test-Path $packageZip) { Remove-Item $packageZip -Force }
$payload = Join-Path $packageDir ('.payload-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $payload | Out-Null
try {
    Get-ChildItem -Path $output -File -Recurse -Force | Where-Object { $_.Name -ne 'SaarOSS.Mail.Updater.exe' } | ForEach-Object {
        $basePath = $output.TrimEnd('\') + '\'
        $relative = $_.FullName.Substring($basePath.Length)
        $target = Join-Path $payload $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item $_.FullName $target -Force
    }
    Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $packageZip -CompressionLevel Optimal
}
finally { if (Test-Path $payload) { Remove-Item $payload -Recurse -Force } }
$hash = (Get-FileHash $packageZip -Algorithm SHA256).Hash

Write-Host "Fertig: $output\SaarOSS.Mail.exe" -ForegroundColor Green
Write-Host "Update-Helfer: $output\SaarOSS.Mail.Updater.exe" -ForegroundColor Green
Write-Host "Unsigniertes Testpaket: $packageZip" -ForegroundColor Green
Write-Host "SHA-256: $hash" -ForegroundColor Green
Write-Host 'Öffentliche Updates erst nach Einrichtung des Release-Schlüssels, Signieren des Manifests und Veröffentlichung des HTTPS-Feeds möglich.' -ForegroundColor Yellow
Write-Host 'Vor Veröffentlichung: Windows-Start, Update-Abbruch, Rollback, IMAP-/SMTP-, Sicherheits- und Wiederherstellungstests durchführen.' -ForegroundColor Yellow
