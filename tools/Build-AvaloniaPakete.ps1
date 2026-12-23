# Copyright (C) 2026 Michael Nicola
# SPDX-License-Identifier: GPL-3.0-only

param(
    [string]$IsccPath = '',
    [switch]$VorhandeneBuilds,
    [switch]$NurKandidat,
    [switch]$NurWindows,
    [switch]$OhneLinuxUsb,
    [string]$Arbeitsverzeichnis = '',
    [string]$Ausgabeverzeichnis = '',
    [string]$DotnetPath = 'dotnet.exe'
)

$ErrorActionPreference = 'Stop'
$env:AVALONIA_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\SaarOSS.Mail.Desktop.Avalonia\SaarOSS.Mail.Desktop.Avalonia.csproj'
$helloProject = Join-Path $repo 'src\SaarOSS.Mail.Platform.WindowsHello\SaarOSS.Mail.Platform.WindowsHello.csproj'
$buildProperties = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version = $buildProperties.Version
$fileVersion = $buildProperties.FileVersion
$rids = if ($NurWindows) { @('win-x64') } else { @('win-x64','linux-x64') }
$runtimeMinimum = [version]$buildProperties.RuntimeFrameworkVersion
$output = if ($Ausgabeverzeichnis) { [IO.Path]::GetFullPath($Ausgabeverzeichnis) } else { Join-Path $repo "artifacts\Avalonia-$version" }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$working = if ($Arbeitsverzeichnis) { (Resolve-Path -LiteralPath $Arbeitsverzeichnis).Path } else { $output }
$deployment = Join-Path $working ('Kandidat-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Path $deployment | Out-Null
$dotnet = (Get-Command $DotnetPath -CommandType Application -ErrorAction Stop).Source

function Confirm-RuntimeVersion([string]$Build, [string]$Rid) {
    $runtimeInfo = (Get-Item -LiteralPath (Join-Path $Build 'System.Private.CoreLib.dll')).VersionInfo.ProductVersion
    $actual = [regex]::Match($runtimeInfo,'^\d+\.\d+\.\d+').Value
    $metadata = Get-Content -LiteralPath (Join-Path $Build 'SaarOSS.Mail.Desktop.Avalonia.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    if ($actual -ne $runtimeMinimum.ToString() -or
        $metadata.runtimeTarget.name -notlike "*/$Rid" -or
        !$metadata.libraries.Contains("runtimepack.Microsoft.NETCore.App.Runtime.$Rid/$actual") -or
        !$metadata.libraries.Contains("SaarOSS.Mail.Desktop.Avalonia/$version")) {
        throw "Nicht freigegebene Programm- oder Laufzeitversion im Build für $Rid. Erwartet: $runtimeMinimum. Enthalten: $actual."
    }
}

if ($VorhandeneBuilds) {
    foreach ($rid in $rids) { Confirm-RuntimeVersion (Join-Path $working $rid) $rid }
}
if ($NurKandidat) {
    if (!$VorhandeneBuilds -or $IsccPath) { throw 'Für einen lokalen Prüfkandidaten sind vorhandene Builds ohne Installerausgabe erforderlich.' }
} else {
    $lts = Invoke-RestMethod -Uri 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json' -MaximumRedirection 0 -TimeoutSec 30
    if ($lts.'channel-version' -ne '10.0' -or $lts.'latest-release' -cnotmatch '^10\.0\.\d+$' -or
        $runtimeMinimum.Major -ne 10 -or $runtimeMinimum -lt [version]$lts.'latest-release') {
        throw 'Die Projektlaufzeit entspricht nicht dem aktuellen veröffentlichten .NET-10-LTS-Sicherheitsstand.'
    }
}
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
$locked = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $project) 'packages.lock.json') -Raw | ConvertFrom-Json -AsHashtable

if (-not $VorhandeneBuilds) {
    & $dotnet restore $project --locked-mode --no-http-cache -p:SelfContained=true -p:NuGetAudit=true -p:NuGetAuditMode=all
    if ($LASTEXITCODE) { throw 'NuGet-Wiederherstellung fehlgeschlagen.' }
    & $dotnet restore $helloProject --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all
    if ($LASTEXITCODE) { throw 'Wiederherstellung für das Windows-Hello-Modul fehlgeschlagen.' }
}

$packages = @()
foreach ($rid in $rids) {
    $build = Join-Path $working $rid
    if (-not $VorhandeneBuilds) {
        if (Test-Path -LiteralPath $build) { throw "Der Publish-Ordner muss neu sein: $build" }
        & $dotnet publish $project --no-restore -c Release -r $rid --self-contained true -m:1 -o $build
        if ($LASTEXITCODE) { throw "Build fehlgeschlagen für $rid." }
        if ($rid -eq 'win-x64') {
            $helloBuild = Join-Path $working 'WindowsHello-Build'
            & $dotnet build $helloProject --no-restore -c Release -m:1 -o $helloBuild
            if ($LASTEXITCODE) { throw 'Das Windows-Hello-Modul konnte nicht gebaut werden.' }
            $hello = Join-Path $build 'WindowsHello'
            New-Item -ItemType Directory -Force -Path $hello | Out-Null
            foreach ($file in 'SaarOSS.Mail.Platform.WindowsHello.dll','SaarOSS.Mail.Platform.WindowsHello.deps.json','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll') {
                Copy-Item -LiteralPath (Join-Path $helloBuild $file) -Destination $hello
            }
        }
    }

    $entrypoint = if ($rid -eq 'win-x64') { 'SaarOSS.Mail.Desktop.Avalonia.exe' } else { 'SaarOSS.Mail.Desktop.Avalonia' }
    if (-not (Test-Path -LiteralPath (Join-Path $build $entrypoint) -PathType Leaf)) { throw "Startdatei fehlt für $rid." }
    if ($rid -eq 'win-x64') {
        foreach ($file in 'SaarOSS.Mail.Platform.WindowsHello.dll','SaarOSS.Mail.Platform.WindowsHello.deps.json','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll') {
            if (-not (Test-Path -LiteralPath (Join-Path $build "WindowsHello\$file") -PathType Leaf)) {
                throw "Windows-Hello-Datei fehlt im Paket: $file"
            }
        }
    }
    $name = "SaarOSS-Mail-$version-Avalonia-$rid"
    $stage = Join-Path $working ('Paket-' + [Guid]::NewGuid().ToString('N'))
    $top = Join-Path $stage $name
    $licenses = Join-Path $top 'Lizenzen'
    New-Item -ItemType Directory -Path $licenses | Out-Null
    Get-ChildItem -LiteralPath $build -Force | Where-Object Extension -NE '.pdb' |
        Copy-Item -Destination $top -Recurse -Force
    foreach ($file in 'LICENSE','AUTHORS.md','THIRD_PARTY_NOTICES.md') {
        Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $licenses
    }
    Copy-Item -LiteralPath (Join-Path $repo "docs\AVALONIA-$version.md") -Destination (Join-Path $top 'Start-und-Bedienung.md')
    Copy-Item -LiteralPath (Join-Path $repo "docs\AVALONIA-LIZENZEN-$version.md") -Destination $licenses
    $inventory = @('# Paket- und Lizenzmetadaten', '', '| Paket | Version | Lizenzlaut Paket | Quellen |', '| --- | --- | --- | --- |')
    foreach ($item in $locked.dependencies['net10.0'].GetEnumerator() | Where-Object { $_.Value.resolved }) {
        $id = $item.Key.ToLowerInvariant()
        $resolved = $item.Value.resolved
        $folder = Join-Path (Join-Path $nuget $id) $resolved
        [xml]$spec = Get-Content -LiteralPath (Join-Path $folder "$id.nuspec") -Raw
        $meta = $spec.package.metadata
        $license = $meta.license.'#text'
        $source = if ($meta.repository.url) { "[Repository]($($meta.repository.url))" } else { "" }
        $inventory += "| $($item.Key) | $resolved | $license | [NuGet](https://www.nuget.org/packages/$id/$resolved) $source |"
        $files = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match '^(license|licence|notice|third.party|copying|copyright)')
        if ($files.Count -gt 0) {
            $destination = Join-Path $licenses "$id-$resolved"
            New-Item -ItemType Directory -Path $destination | Out-Null
            $files | Copy-Item -Destination $destination
        }
    }

    Confirm-RuntimeVersion $build $rid
    $runtimeVersion = $runtimeMinimum.ToString()
    $runtime = Join-Path $nuget "microsoft.netcore.app.runtime.$rid\$runtimeVersion"
    if (-not (Test-Path -LiteralPath (Join-Path $runtime 'THIRD-PARTY-NOTICES.TXT'))) {
        throw "Lizenzhinweise der verwendeten .NET-Laufzeit fehlen für $rid ($runtimeVersion)."
    }
    $runtimeAssets = Get-ChildItem -LiteralPath (Join-Path $runtime "runtimes\$rid\native"),
        (Join-Path $runtime "runtimes\$rid\lib\net10.0") -File
    $runtimeNames = $runtimeAssets.Name
    foreach ($asset in $runtimeAssets) {
        $binary = Join-Path $build $asset.Name
        if ((Test-Path -LiteralPath $binary -PathType Leaf) -and
            (Get-FileHash -LiteralPath $binary).Hash -cne (Get-FileHash -LiteralPath $asset.FullName).Hash) {
            throw "Laufzeitdatei weicht vom geprüften Runtime-Paket ab ($rid): $($asset.Name)"
        }
    }
    $nativeFiles = if ($rid -eq 'win-x64') { @('coreclr.dll','hostfxr.dll','hostpolicy.dll') }
        else { @('libcoreclr.so','libhostfxr.so','libhostpolicy.so') }
    foreach ($nativeName in $nativeFiles) {
        if ($runtimeNames -notcontains $nativeName -or !(Test-Path -LiteralPath (Join-Path $build $nativeName) -PathType Leaf)) {
            throw "Erforderliche native Laufzeitdatei fehlt ($rid): $nativeName"
        }
    }
    if (Get-ChildItem -LiteralPath $build -File -Filter 'mscordaccore_*.dll' | Where-Object { $runtimeNames -notcontains $_.Name }) {
        throw "Der Build für $rid enthält eine Laufzeitdatei einer anderen Version."
    }
    $runtimeLicense = Join-Path $licenses "Microsoft.NETCore.App-$runtimeVersion"
    New-Item -ItemType Directory -Path $runtimeLicense | Out-Null
    foreach ($file in 'LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $runtime $file) -Destination $runtimeLicense
    }
    $inventory | Set-Content -LiteralPath (Join-Path $licenses 'Paketquellen.md') -Encoding utf8

    $zip = Join-Path $deployment "$name.zip"
    $temporary = "$zip.$([Guid]::NewGuid().ToString('N')).tmp"
    [IO.Compression.ZipFile]::CreateFromDirectory($top,$temporary,[IO.Compression.CompressionLevel]::Optimal,$true)
    $zipArchive = [IO.Compression.ZipFile]::OpenRead($temporary)
    try {
        if (@($zipArchive.Entries | Where-Object { -not $_.FullName.StartsWith("$name/",[StringComparison]::Ordinal) }).Count -ne 0) {
            throw 'Die ZIP enthält mehr als einen Hauptordner.'
        }
        $entry = $zipArchive.GetEntry("$name/$entrypoint")
        if ($null -eq $entry) { throw 'Die ZIP enthält keine Startdatei.' }
        $stream = $entry.Open()
        try { $inside = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        if ($inside -ne (Get-FileHash -LiteralPath (Join-Path $build $entrypoint) -Algorithm SHA256).Hash) {
            throw 'Startdatei im Archiv weicht ab.'
        }
    } finally { $zipArchive.Dispose() }
    [IO.File]::Move($temporary,$zip,$true)
    $packages += $zip

    if ($rid -eq 'linux-x64' -and !$OhneLinuxUsb) {
        $usb = Join-Path $deployment "SaarOSS-Mail-$version-Avalonia-Linux-USB.zip"
        & python (Join-Path $repo 'tools\Linux-USB.py') $zip $version $usb
        if ($LASTEXITCODE) { throw 'Linux-Mint-USB-Paket konnte nicht erstellt werden.' }
        $packages += $usb
    }

    if ($rid -eq 'win-x64') { $windowsPayload = $top }
}

$packages | ForEach-Object { "$((Get-FileHash -LiteralPath $_).Hash)  $([IO.Path]::GetFileName($_))" } |
    Set-Content -LiteralPath (Join-Path $deployment 'SHA256SUMS.txt') -Encoding utf8
if ($NurKandidat) {
    "Prüfkandidat ohne Auslieferungsfreigabe: $deployment"
    return
}
& (Join-Path $PSScriptRoot 'LocalAcceptance\Invoke-ReleaseNuGetAudit.ps1') -Projektordner $repo -Paketordner $deployment -Version $version -Dotnet $dotnet -NurWindows:$NurWindows

if ($IsccPath) {
    & $IsccPath "/DPublishDir=$windowsPayload" "/DAppVersion=$version" "/DAppFileVersion=$fileVersion" "/O$deployment" (Join-Path $repo 'installer\SaarOSS-Mail-Avalonia.iss')
    if ($LASTEXITCODE) { throw 'Avalonia-Testinstaller konnte nicht erstellt werden.' }
    $base = "SaarOSS-Mail-$version-Avalonia-Setup"
    $setup = Join-Path $deployment "$base.exe"
    $packages += $setup
    $hash = (Get-FileHash -LiteralPath $setup).Hash
    $setupZip = Join-Path $deployment "$base.zip"
    $temporary = "$setupZip.$([Guid]::NewGuid().ToString('N')).tmp"
    $archive = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
    try {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $setup, "$base/$base.exe", [IO.Compression.CompressionLevel]::NoCompression)
        $entry = $archive.CreateEntry("$base/$base.exe.sha256")
        $writer = [IO.StreamWriter]::new($entry.Open())
        try { $writer.WriteLine("$hash  $base.exe") } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
    $archive = [IO.Compression.ZipFile]::OpenRead($temporary)
    try {
        if ($archive.Entries.Count -ne 2 -or @($archive.Entries | Where-Object FullName -NotLike "$base/*").Count -ne 0) {
            throw 'Der Installer-ZIP enthält keinen eindeutigen Hauptordner.'
        }
        $input = $archive.GetEntry("$base/$base.exe").Open()
        try {
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($input)) -ne $hash) { throw 'Der Installer im ZIP weicht ab.' }
        } finally { $input.Dispose() }
    } finally { $archive.Dispose() }
    [IO.File]::Move($temporary, $setupZip, $true)
    $packages += $setupZip
}

$sums = foreach ($package in $packages) {
    $hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
    $line = "$hash  $([IO.Path]::GetFileName($package))"
    $line | Set-Content -LiteralPath "$package.sha256" -Encoding utf8
    $line
}
$sums | Set-Content -LiteralPath (Join-Path $deployment 'SHA256SUMS.txt') -Encoding utf8
$releaseFiles = @($packages) + @($packages | ForEach-Object { "$_.sha256" }) + @((Join-Path $deployment 'SHA256SUMS.txt'))
foreach ($file in $releaseFiles) {
    if (Test-Path -LiteralPath (Join-Path $output ([IO.Path]::GetFileName($file)))) {
        throw "Die Ausgabedatei ist bereits belegt: $([IO.Path]::GetFileName($file))"
    }
}
foreach ($file in $releaseFiles) { Copy-Item -LiteralPath $file -Destination $output }
Copy-Item -LiteralPath (Join-Path $deployment 'Sicherheitsnachweise') -Destination $output -Recurse
$sums
