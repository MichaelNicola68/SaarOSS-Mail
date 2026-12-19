# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [string]$PrivateKeyPath = (Join-Path $env:USERPROFILE '.saaross-mail\release-private.pem'),
    [string]$PublicKeyPath = (Join-Path $PSScriptRoot '..\src\SaarOSS.Mail\UpdatePublicKey.pem')
)
$ErrorActionPreference = 'Stop'
$openssl = Get-Command openssl -ErrorAction SilentlyContinue
if (-not $openssl) { throw 'OpenSSL wurde nicht gefunden. Bitte OpenSSL installieren und in PATH aufnehmen.' }
$privateDirectory = Split-Path -Parent $PrivateKeyPath
New-Item -ItemType Directory -Force -Path $privateDirectory | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $PublicKeyPath) | Out-Null
if ((Test-Path $PrivateKeyPath) -or (Test-Path $PublicKeyPath)) {
    throw 'Ein Schlüssel existiert bereits. Er wird nicht überschrieben. Sichere ihn oder verwende einen neuen Dateipfad.'
}
& $openssl.Source genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out $PrivateKeyPath
if ($LASTEXITCODE -ne 0) { throw 'Privater Release-Schlüssel konnte nicht erstellt werden.' }
& $openssl.Source pkey -in $PrivateKeyPath -pubout -out $PublicKeyPath
if ($LASTEXITCODE -ne 0) { throw 'Öffentlicher Release-Schlüssel konnte nicht erstellt werden.' }
# Private Schlüsseldatei nur für das aktuelle Windows-Konto und SYSTEM lesbar machen.
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
& icacls.exe $PrivateKeyPath /inheritance:r /grant:r "$($identity):F" 'NT AUTHORITY\SYSTEM:F' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Die Zugriffsrechte des privaten Release-Schlüssels konnten nicht eingeschränkt werden.' }
Write-Host "Öffentlicher Schlüssel: $PublicKeyPath" -ForegroundColor Green
Write-Host "Privater Schlüssel:     $PrivateKeyPath" -ForegroundColor Yellow
Write-Host 'WICHTIG: Den privaten Schlüssel niemals veröffentlichen oder in Git einchecken. Er wird zum Signieren aller späteren Updates benötigt.' -ForegroundColor Yellow
