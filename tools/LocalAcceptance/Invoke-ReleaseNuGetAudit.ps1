# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
param(
    [Parameter(Mandatory)][string]$Projektordner,
    [Parameter(Mandatory)][string]$Paketordner,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Dotnet,
    [switch]$NurWindows
)

$ErrorActionPreference = 'Stop'
$package = Join-Path $Paketordner 'SaarOSS-Mail-NuGet-Sicherheitspruefung'
$reports = Join-Path $Paketordner 'Sicherheitsnachweise'
$null = New-Item -ItemType Directory -Path $package,$reports
$sdkVersion = & $Dotnet --version
if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^10\.0\.\d+$') { throw 'Für die Veröffentlichung ist ein stabiles .NET-10-SDK erforderlich.' }
$dotnetRoot = Split-Path -Parent $Dotnet
$sdk = Join-Path (Join-Path $dotnetRoot 'sdk') $sdkVersion
$ref = Get-ChildItem -LiteralPath (Join-Path $dotnetRoot 'packs\Microsoft.NETCore.App.Ref') -Directory |
    Where-Object Name -Match '^10\.0\.\d+$' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (!$ref) { throw 'Die .NET-10-Referenzassemblies fehlen.' }
$references = Get-ChildItem -LiteralPath (Join-Path $ref.FullName 'ref\net10.0') -Filter '*.dll' |
    ForEach-Object { '-r:' + $_.FullName }
$helper = Join-Path $package 'NuGetPruefer.dll'
& $Dotnet (Join-Path $sdk 'Roslyn\bincore\csc.dll') -nologo -nostdlib+ -target:exe -optimize+ -nullable:enable -warnaserror+ -deterministic+ "-out:$helper" @references (Join-Path $PSScriptRoot 'NuGetPruefer.cs')
if ($LASTEXITCODE -ne 0) { throw 'Der unabhängige NuGet-API-Prüfer konnte nicht gebaut werden.' }
'{"runtimeOptions":{"tfm":"net10.0","rollForward":"LatestPatch","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' |
    Set-Content -LiteralPath (Join-Path $package 'NuGetPruefer.runtimeconfig.json') -Encoding ascii
foreach ($file in 'NuGet-Pruefung.ps1','Pruefpaket.ps1') {
    $scriptText = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $file))
    [IO.File]::WriteAllText((Join-Path $package $file),$scriptText,[Text.UTF8Encoding]::new($true))
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'NuGet-Pruefung.Config') -Destination (Join-Path $package 'NuGet.Config')
$manifestArguments = @((Join-Path $PSScriptRoot 'NuGetManifest.py'),$Projektordner,$package,'--version',$Version,'--release',$Paketordner)
if ($NurWindows) { $manifestArguments += '--windows-only' }
& python @manifestArguments
if ($LASTEXITCODE -ne 0) { throw 'Das Abhängigkeitsmanifest des finalen Builds konnte nicht erzeugt werden.' }
python (Join-Path $PSScriptRoot 'Archiv.py') $package (Join-Path $Paketordner 'NuGet-Sicherheitspruefung.zip') --manifest
if ($LASTEXITCODE -ne 0) { throw 'Die Integritätsliste des Sicherheitsprüfers konnte nicht erzeugt werden.' }
& (Join-Path $package 'NuGet-Pruefung.ps1') -AutomatisierteFreigabe -Berichtsablage $reports -DotnetPfad $Dotnet -NurWindows:$NurWindows
if ($LASTEXITCODE -ne 0) { throw "Auslieferung gesperrt. Der Live-NuGet-Audit ist unvollständig oder enthält Sicherheitsbefunde. Nachweise: $reports" }
Copy-Item -LiteralPath (Join-Path $package 'Abhaengigkeiten.tsv'),(Join-Path $package 'Build-Nachweis.json') -Destination $reports
