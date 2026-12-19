# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ManifestPath,
    [Parameter(Mandatory = $true)][string]$PrivateKeyPath
)
$ErrorActionPreference = 'Stop'
$openssl = Get-Command openssl -ErrorAction SilentlyContinue
if (-not $openssl) { throw 'OpenSSL wurde nicht gefunden. Bitte OpenSSL installieren und in PATH aufnehmen.' }
if (-not (Test-Path $ManifestPath)) { throw "Manifest nicht gefunden: $ManifestPath" }
if (-not (Test-Path $PrivateKeyPath)) { throw "Privater Schlüssel nicht gefunden: $PrivateKeyPath" }
$signatureBinary = "$ManifestPath.sig.bin"
$signatureBase64 = "$ManifestPath.sig"
& $openssl.Source dgst -sha256 -sign $PrivateKeyPath -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:-1 -out $signatureBinary $ManifestPath
if ($LASTEXITCODE -ne 0) { throw 'Manifest konnte nicht signiert werden.' }
[Convert]::ToBase64String([IO.File]::ReadAllBytes($signatureBinary)) | Set-Content -Path $signatureBase64 -NoNewline -Encoding ascii
Remove-Item $signatureBinary -Force
Write-Host "Signatur erstellt: $signatureBase64" -ForegroundColor Green
Write-Host 'Manifest und .sig-Datei unverändert gemeinsam auf den HTTPS-Update-Server hochladen.' -ForegroundColor Yellow
