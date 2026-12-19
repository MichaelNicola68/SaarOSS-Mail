# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishDirectory,
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$PackageUrl,
    [Parameter(Mandatory = $true)][string]$ReleaseNotes,
    [string]$MinimumVersion = '0.1.0',
    [ValidateSet('win-x64', 'win-arm64')][string]$RuntimeIdentifier = 'win-x64',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\update-release')
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path (Join-Path $PublishDirectory 'SaarOSS.Mail.exe'))) { throw 'SaarOSS.Mail.exe fehlt im Publish-Verzeichnis.' }
if ($PackageUrl -notmatch '^https://') { throw 'Die Paket-URL muss mit https:// beginnen.' }
if ($Version -notmatch '^\d+\.\d+\.\d+$' -or $MinimumVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Version und MinimumVersion müssen im Format X.Y.Z angegeben werden.' }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$zipName = "SaarOSS-Mail-update-$Version-$RuntimeIdentifier.zip"
$zipPath = Join-Path $OutputDirectory $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
$payload = Join-Path $OutputDirectory ('.payload-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $payload | Out-Null
try {
    Get-ChildItem -Path $PublishDirectory -File -Recurse -Force | Where-Object { $_.Name -ne 'SaarOSS.Mail.Updater.exe' } | ForEach-Object {
        $basePath = (Resolve-Path $PublishDirectory).Path.TrimEnd('\') + '\'
        $relative = $_.FullName.Substring($basePath.Length)
        $target = Join-Path $payload $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item $_.FullName $target -Force
    }
    if (-not (Test-Path (Join-Path $payload 'SaarOSS.Mail.exe'))) { throw 'SaarOSS.Mail.exe fehlt im Update-Paketinhalt.' }
    Compress-Archive -Path (Join-Path $payload '*') -DestinationPath $zipPath -CompressionLevel Optimal
}
finally { if (Test-Path $payload) { Remove-Item $payload -Recurse -Force } }
$sha = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    version = $Version
    minimumVersion = $MinimumVersion
    packageUrl = $PackageUrl
    packageSha256 = $sha
    releaseNotes = $ReleaseNotes
    publishedAt = [DateTimeOffset]::UtcNow.ToString('O')
}
$manifestPath = Join-Path $OutputDirectory 'update-manifest.json'
$manifestJson = $manifest | ConvertTo-Json -Depth 4
# Signiert wird die exakt geschriebene UTF-8-Datei ohne BOM.
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($manifestPath, $manifestJson + "`n", $utf8NoBom)
Write-Host "Update-Paket: $zipPath" -ForegroundColor Green
Write-Host "SHA-256:      $sha" -ForegroundColor Green
Write-Host "Manifest:     $manifestPath" -ForegroundColor Green
Write-Host 'Nächster Schritt: tools/Sign-UpdateManifest.ps1 ausführen und Manifest, Signatur sowie ZIP auf dem HTTPS-Feed bereitstellen.' -ForegroundColor Yellow
