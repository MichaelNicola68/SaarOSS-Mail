# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [string]$IsccPath = ''
)

$ErrorActionPreference = 'Stop'
$projectPath = Join-Path $PSScriptRoot 'src\SaarOSS.Mail\SaarOSS.Mail.csproj'
$installerPath = Join-Path $PSScriptRoot 'installer\SaarOSS-Mail.iss'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = $project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'In der Projektdatei ist keine Versionsnummer eingetragen.' }

$versionParts = ($version -split '-', 2)[0].Split('.')
if ($versionParts.Count -lt 3) { throw "Ungültige Versionsnummer in der Projektdatei: $version" }
$fileVersion = "$($versionParts[0]).$($versionParts[1]).$($versionParts[2]).0"
if (-not $IsccPath) {
    $compilerCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($compilerCommand) { $IsccPath = $compilerCommand.Source }
    else {
        $candidatePaths = @(
            "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
            "$env:USERPROFILE\AppData\Local\Programs\Inno Setup 7\ISCC.exe"
        )
        $IsccPath = $candidatePaths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if (-not $IsccPath -or -not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw "Inno Setup Compiler wurde nicht gefunden: $IsccPath"
}
if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'artifacts\publish\win-x64\SaarOSS.Mail.exe'))) {
    throw 'Das vollständige win-x64-Publish fehlt. Zuerst .\build-release.ps1 ausführen.'
}

Write-Host "Erstelle SaarOSS-Mail-Setup.exe, Version $version ..." -ForegroundColor Cyan
& $IsccPath "/DAppVersion=$version" "/DAppFileVersion=$fileVersion" $installerPath
if ($LASTEXITCODE -ne 0) { throw "Inno Setup wurde mit Fehlercode $LASTEXITCODE beendet." }

$setupPath = Join-Path $PSScriptRoot 'artifacts\installer\SaarOSS-Mail-Setup.exe'
if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) { throw 'Die Setup.exe wurde nicht erstellt.' }
Write-Host "Fertig: $setupPath" -ForegroundColor Green
