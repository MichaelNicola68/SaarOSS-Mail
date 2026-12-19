# Copyright (C) 2026 Michael Nicola · GPL-3.0-only
param([switch]$NurUmfang, [switch]$Selbsttest, [switch]$AutomatisierteFreigabe, [switch]$NurWindows,
    [string]$Berichtsablage = [IO.Path]::GetTempPath(), [string]$DotnetPfad = '')
$ErrorActionPreference = 'Stop'

function Write-Utf8([string]$Path, [string]$Text) {
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($false))
}

function Write-Bericht([string]$Text) {
    [IO.File]::AppendAllText($report, $Text + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    Write-Host $Text
}

function Start-Pruefprozess([string]$File, [string[]]$Arguments, [string]$LogName, [int]$Seconds) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $work
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.EnvironmentVariables['DOTNET_CLI_HOME'] = $work
    $start.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $start.EnvironmentVariables['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $start.EnvironmentVariables['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $start.EnvironmentVariables['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = '1'
    $start.EnvironmentVariables['DOTNET_NOLOGO'] = '1'
    $start.EnvironmentVariables['NUGET_PACKAGES'] = Join-Path $work 'pakete'
    $start.EnvironmentVariables['NUGET_HTTP_CACHE_PATH'] = Join-Path $work 'nuget-http'
    $start.EnvironmentVariables['NUGET_PLUGINS_CACHE_PATH'] = Join-Path $work 'nuget-plugins'
    $start.EnvironmentVariables['NUGET_SCRATCH'] = Join-Path $work 'nuget-temp'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $reachedDeadline = !$process.WaitForExit($Seconds * 1000)
        if ($reachedDeadline -and !$process.HasExited) { $process.Kill() }
        $process.WaitForExit()
        $result = @{
            Code = if ($reachedDeadline) { 124 } else { $process.ExitCode }
            Output = $stdout.GetAwaiter().GetResult()
            Error = $stderr.GetAwaiter().GetResult()
        }
        Write-Utf8 (Join-Path $work "$LogName.stdout.txt") $result.Output
        Write-Utf8 (Join-Path $work "$LogName.stderr.txt") $result.Error
        return $result
    } finally { $process.Dispose() }
}

function New-Pruefprojekt([string]$Platform, $Rows) {
    $folder = Join-Path $work $Platform
    $null = New-Item -ItemType Directory -Path (Join-Path $folder 'obj')
    $file = Join-Path $folder 'Pruefumfang.csproj'
    $tfm = 'net8.0'
    $direct = @{}
    $declarations = @()
    $targets = @{}
    $libraries = @{}
    $xmlReferences = @()
    foreach ($row in $Rows) {
        $key = "$($row.Paket)/$($row.Version)"
        $targets.Add($key, @{ type='package' })
        $libraries.Add($key, @{ type='package' })
        if ($row.Bezug -eq 'Direkt') {
            $direct.Add($row.Paket, @{ target='Package'; version="[$($row.Version)]" })
            $declarations += "$($row.Paket) >= $($row.Version) <= $($row.Version)"
            $xmlReferences += '<PackageReference Include="{0}" Version="[{1}]" />' -f $row.Paket,$row.Version
        }
    }
    Write-Utf8 $file ("<Project Sdk=`"Microsoft.NET.Sdk`"><PropertyGroup><TargetFramework>$tfm</TargetFramework></PropertyGroup><ItemGroup>" +
        ($xmlReferences -join '') + '</ItemGroup></Project>')
    # Der NuGet-Leser erwartet das Versionsfeld der Assetdatei vor den Nutzdaten.
    $assets = [ordered]@{
        version=3; targets=@{$tfm=$targets}; libraries=$libraries
        projectFileDependencyGroups=@{$tfm=$declarations}; packageFolders=@{}
        project=@{
            restore=@{projectUniqueName=$file; projectName='Pruefumfang'; projectPath=$file; projectStyle='PackageReference'
                originalTargetFrameworks=@($tfm); frameworks=@{$tfm=@{targetAlias=$tfm; projectReferences=@{}}}}
            frameworks=@{$tfm=@{targetAlias=$tfm; dependencies=$direct}}
        }
    }
    Write-Utf8 (Join-Path $folder 'obj\project.assets.json') ($assets | ConvertTo-Json -Depth 10)
    return $file
}

function Read-MicrosoftBericht($Result, [string]$Project, [switch]$Sicherheitsdaten) {
    if ($Result.Code -ne 0) { throw "Microsoft NuGet meldet Prüfcode $($Result.Code). Details stehen in den lokalen stdout-/stderr-Dateien." }
    $startupNotice = '^(Problem beim Verifizieren der Workloads\. Führen Sie "dotnet workload update" aus, um weitere Informationen zu erhalten\.|An issue was encountered verifying workloads\. For more information, run "dotnet workload update"\.)$'
    $errorLines = @($Result.Error -split '\r?\n' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $outputLines = $Result.Output -split '\r?\n'
    if ($errorLines -match $startupNotice -or $outputLines -match $startupNotice) {
        Write-Bericht 'HINWEIS | Das SDK meldete beim Start ein Problem mit optionalen Workloads. Der vollständige Originaltext ist in den Werkzeugausgaben protokolliert.'
    }
    if ($errorLines -notmatch $startupNotice) { throw 'Microsoft NuGet meldet Diagnosen auf stderr. Eine vollständige Prüfung ist nicht belegt.' }
    $jsonText = ($outputLines | Where-Object { $_.Trim() -notmatch $startupNotice }) -join "`n"
    try { $json = ConvertFrom-Json -InputObject $jsonText -ErrorAction Stop }
    catch { throw 'Microsoft NuGet liefert zusätzlich zu oder anstelle von vollständigem JSON Diagnosen. Siehe lokale stdout-Datei.' }
    if ($json.version -ne 1 -or $json.parameters -notmatch '(^| )--include-transitive( |$)' -or
        ([bool]$Sicherheitsdaten -ne ($json.parameters -match '(^| )--vulnerable( |$)'))) {
        throw 'Microsoft NuGet liefert keinen Bericht für den angeforderten Prüfumfang.'
    }
    if ($Sicherheitsdaten -and
        (@($json.sources | Where-Object { $null -ne $_ }).Count -ne 1 -or
         $json.sources[0] -cne 'https://data.nuget.org/v3/index.json')) {
        throw 'Microsoft NuGet bestätigt die vorgesehene offizielle Sicherheitsquelle nicht.'
    }
    if (@($json.projects | Where-Object { $null -ne $_ }).Count -ne 1 -or
        [IO.Path]::GetFullPath([string]$json.projects[0].path) -ine [IO.Path]::GetFullPath($Project)) {
        throw 'Das erwartete isolierte Prüfprojekt fehlt im Microsoft-Bericht.'
    }
    $entry = $json.projects[0]
    if (@($json.problems | Where-Object { $null -ne $_ }).Count -gt 0 -or
        @($entry.problems | Where-Object { $null -ne $_ }).Count -gt 0) {
        throw 'Microsoft NuGet meldet Warnungen oder Fehler im JSON-Bericht. Siehe lokale stdout-Datei.'
    }
    $frameworks = @($entry.frameworks | Where-Object { $null -ne $_ })
    if ($frameworks.Count -ne 1 -or $frameworks[0].framework -ne 'net8.0' -or
        @($frameworks[0].problems | Where-Object { $null -ne $_ }).Count -gt 0) {
        throw 'Das erwartete Prüfziel fehlt im Microsoft-Bericht oder enthält Warnungen.'
    }
    return $frameworks[0]
}

function Confirm-Abdeckung($Framework, $Rows) {
    foreach ($category in 'Direkt','Transitiv') {
        $field = if ($category -eq 'Direkt') { 'topLevelPackages' } else { 'transitivePackages' }
        $expected = @($Rows | Where-Object Bezug -eq $category | ForEach-Object { "$($_.Paket)/$($_.Version)" } | Sort-Object)
        $actual = @($Framework.$field | Where-Object { $null -ne $_ } | ForEach-Object { "$($_.id)/$($_.resolvedVersion)" } | Sort-Object)
        if ($actual.Count -ne $expected.Count -or (Compare-Object -ReferenceObject $expected -DifferenceObject $actual)) {
            throw "Paketbestand im Microsoft-Bericht weicht vom verifizierten Manifest ab ($category)."
        }
    }
}

function Get-MicrosoftTreffer($Framework, $Rows, [string]$Platform) {
    $expected = @($Rows | ForEach-Object { "$($_.Paket)/$($_.Version)" })
    $severities = @{Low='niedrig'; Moderate='mittel'; High='hoch'; Critical='kritisch'}
    foreach ($item in (@($Framework.topLevelPackages) + @($Framework.transitivePackages))) {
        if ($null -eq $item) { continue }
        $key = "$($item.id)/$($item.resolvedVersion)"
        if ($expected -notcontains $key -or @($item.vulnerabilities | Where-Object { $null -ne $_ }).Count -eq 0) {
            throw 'Microsoft NuGet meldet einen unvollständigen oder unerwarteten Paketbefund.'
        }
        foreach ($advisory in $item.vulnerabilities) {
            if ($advisory.severity -notmatch '^(Low|Moderate|High|Critical)$' -or
                $advisory.advisoryurl -notmatch '^https?://[^\s]+$') {
                throw 'Microsoft NuGet meldet eine Schwachstelle mit unvollständigen Angaben.'
            }
            "$Platform · $key · $($severities[[string]$advisory.severity]) · $($advisory.advisoryurl)"
        }
    }
}

function Test-OffiziellenBericht([string]$Project, $Rows) {
    $clean = @{
        version=1; parameters='--include-transitive --vulnerable'
        sources=@('https://data.nuget.org/v3/index.json')
        projects=@(@{path=$Project; frameworks=@(@{framework='net8.0'})})
    }
    $result = @{ Code=0; Error=''; Output=($clean | ConvertTo-Json -Depth 10) }
    $framework = Read-MicrosoftBericht $result $Project -Sicherheitsdaten
    if (@(Get-MicrosoftTreffer $framework $Rows 'TEST').Count -ne 0) { throw 'Leerer Test-Bericht enthält unerwartete Treffer.' }
    $notice = 'An issue was encountered verifying workloads. For more information, run "dotnet workload update".'
    $null = Read-MicrosoftBericht @{Code=0; Error=''; Output=($notice + "`n" + $result.Output)} $Project -Sicherheitsdaten
    foreach ($bad in 'stderr','warnung','fehlendes-ziel','json','falsche-quelle') {
        $copy = @{Code=0; Error=''; Output=$result.Output}
        $change = $result.Output | ConvertFrom-Json
        switch ($bad) {
            'stderr' { $copy.Error = 'NU1900' }
            'warnung' { $change | Add-Member -NotePropertyName problems -NotePropertyValue @(@{text='NU1905'}); $copy.Output = $change | ConvertTo-Json -Depth 10 }
            'fehlendes-ziel' { $change.projects[0].frameworks = @(); $copy.Output = $change | ConvertTo-Json -Depth 10 }
            'json' { $copy.Output = '{"version":' }
            'falsche-quelle' { $change.sources = @('https://example.invalid/v3/index.json'); $copy.Output = $change | ConvertTo-Json -Depth 10 }
        }
        $rejected = $false
        try { $null = Read-MicrosoftBericht $copy $Project -Sicherheitsdaten } catch { $rejected = $true }
        if (!$rejected) { throw "Ungültiger synthetischer Microsoft-Bericht akzeptiert ($bad)." }
    }
    $badPackage = @{ framework='net8.0'; topLevelPackages=@(@{id='Unbekannt';resolvedVersion='1.0'}) }
    $rejected = $false
    try { $null = Get-MicrosoftTreffer $badPackage $Rows 'TEST' } catch { $rejected = $true }
    if (!$rejected) { throw 'Unbekanntes Paket im synthetischen Microsoft-Bericht akzeptiert.' }
    Write-Bericht 'BESTANDEN | Acht synthetische Prüfungen der Microsoft-Berichtsauswertung.'
}

. (Join-Path $PSScriptRoot 'Pruefpaket.ps1')
$work = Join-Path ([IO.Path]::GetFullPath($Berichtsablage)) ('SaarOSS-NuGet-Pruefung-' + [Guid]::NewGuid().ToString('N'))
Assert-NormalerPfad (Split-Path -Parent $work)
$null = New-Item -ItemType Directory -Path $work
$report = Join-Path $work 'Pruefbericht.txt'
Write-Utf8 $report ("SaarOSS Mail Avalonia – NuGet-Sicherheitsprüfung v3" + [Environment]::NewLine)
$exitCode = 3
try {
    $null = Test-Pruefpaket $PSScriptRoot
    Write-Bericht 'BESTANDEN | SHA-256-Prüfung aller Paketdateien.'
    $build = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Build-Nachweis.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($build.version -cnotmatch '^\d+\.\d+\.\d+(-[a-z0-9.]+)?$') { throw 'Der Build-Nachweis enthält keine gültige Version.' }
    Write-Bericht "Prüfstand: $($build.version)."
    $rows = @(Import-Csv -LiteralPath (Join-Path $PSScriptRoot 'Abhaengigkeiten.tsv') -Delimiter "`t" -Encoding ASCII)
    # Eine fehlende Linux-Prüfung zählt ausschließlich bei ausdrücklich angefordertem Windows-Umfang.
    $platforms = if ($NurWindows) { @('win-x64') } else { @('win-x64','linux-x64') }
    if ($NurWindows) {
        if ($build.pruefumfang -cne 'windows-only') { throw 'Der Build-Nachweis ist nicht ausdrücklich auf Windows beschränkt.' }
    } elseif ($build.pruefumfang -and $build.pruefumfang -cne 'windows-linux') {
        throw 'Der Build-Nachweis deckt die angeforderte Windows- und Linux-Prüfung nicht ab.'
    }
    $actualPlatforms = @($build.plattformen.PSObject.Properties.Name)
    if ($actualPlatforms.Count -ne @($platforms).Count -or
        @($actualPlatforms | Where-Object { $platforms -cnotcontains $_ }).Count -ne 0 -or
        @($rows | Where-Object { $platforms -cnotcontains $_.Plattform }).Count -ne 0) {
        throw 'Der Plattformumfang von Build-Nachweis oder Paketliste stimmt nicht.'
    }
    Write-Bericht ("Prüfumfang: " + ($platforms -join ', '))
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $rows) {
        if ($row.Plattform -cnotmatch '^(win-x64|linux-x64)$' -or $row.Bezug -cnotmatch '^(Direkt|Transitiv)$' -or
            $row.Herkunft -cnotmatch '^(Ausgeliefert|Aufloesung|Laufzeit)$' -or
            $row.Paket -notmatch '\A[A-Za-z0-9._-]{1,128}\z' -or $row.Version -notmatch '\A[A-Za-z0-9.+-]{1,128}\z' -or
            !$seen.Add("$($row.Plattform)/$($row.Paket)")) { throw 'Ungültiger oder doppelter Eintrag im Abhängigkeitsmanifest.' }
    }
    $dotnet = if ($DotnetPfad) { [IO.Path]::GetFullPath($DotnetPfad) }
        else { (Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source }
    if (!$dotnet) { throw 'Ein installiertes .NET SDK ab 9.0.300 wird benötigt.' }
    $discovery = Start-Pruefprozess $dotnet @('--list-sdks') 'SDK' 15
    if ($discovery.Code -ne 0 -or $discovery.Error.Trim()) { throw 'Die installierten .NET SDKs konnten nicht ermittelt werden.' }
    $sdks = @(foreach ($line in ($discovery.Output -split '\r?\n')) {
        if ($line -match '^(\d+\.\d+\.\d+) +\[([^\]]+)\]$') {
            $version = [version]$Matches[1]
            if ($version -ge [version]'9.0.300') { [pscustomobject]@{Version=$version; Folder=(Join-Path $Matches[2] $Matches[1])} }
        }
    })
    $sdk = $sdks | Sort-Object Version -Descending | Select-Object -First 1
    if (!$sdk) { throw 'Kein unterstütztes .NET SDK ab 9.0.300 gefunden.' }
    Write-Bericht "Prüfwerkzeug: Microsoft .NET SDK $($sdk.Version)."
    $sdkCli = Join-Path $sdk.Folder 'dotnet.dll'
    $versioning = Join-Path $sdk.Folder 'NuGet.Versioning.dll'
    $helper = Join-Path $PSScriptRoot 'NuGetPruefer.dll'
    $config = Join-Path $PSScriptRoot 'NuGet.Config'
    $covered = @()
    $projects = @{}
    foreach ($platform in $platforms) {
        $scope = @($rows | Where-Object Plattform -eq $platform)
        $candidate = $build.plattformen.$platform
        $expectedCount = $candidate.geprueftePaketversionen
        if (!$expectedCount -and $build.version -eq '0.5.0-alpha2.1') { $expectedCount = if ($platform -eq 'win-x64') { 37 } else { 36 } }
        if ($expectedCount -lt 1 -or $scope.Count -ne $expectedCount -or
            $candidate.sha256 -cnotmatch '^[a-f0-9]{64}$') { throw "Der vollständige Paketbestand für $platform fehlt." }
        $project = New-Pruefprojekt $platform $scope
        $command = if ($sdk.Version.Major -ge 10) { @($sdkCli,'package','list','--project',$project,'--no-restore') }
                   else { @($sdkCli,'list',$project,'package') }
        $command = $command + @('--include-transitive','--format','json','--output-version','1')
        $result = Start-Pruefprozess $dotnet $command "Paketumfang-$platform" 45
        $framework = Read-MicrosoftBericht $result $project
        Confirm-Abdeckung $framework $scope
        $covered += $scope
        $projects[$platform] = @{ Command=$command; Path=$project; Scope=$scope }
        Write-Bericht "BESTANDEN | Microsoft NuGet bestätigt den Bestand für $platform ($($scope.Count) Paketversionen)."
    }
    if ($Selbsttest) {
        $probe = Start-Pruefprozess $dotnet @($helper,'--selbsttest',$versioning) 'Selbsttest' 25
        if ($probe.Code -ne 0 -or $probe.Error.Trim() -or $probe.Output -notmatch 'BESTANDEN') { throw 'Der synthetische NuGet-API-Selbsttest ist fehlgeschlagen.' }
        Write-Bericht $probe.Output.Trim()
        Test-OffiziellenBericht $projects['win-x64'].Path $projects['win-x64'].Scope
    }
    if ($NurUmfang -or $Selbsttest) {
        Write-Bericht 'NICHT AUSGEFÜHRT | Live-NuGet-Audit (lokale Prüfung).'
        $exitCode = 0
    } elseif (!$AutomatisierteFreigabe -and (Read-Host 'Mit NUGET den Live-Abruf von den offiziellen NuGet-Servern starten') -cne 'NUGET') {
        Write-Bericht 'NICHT AUSGEFÜHRT | Live-NuGet-Audit abgebrochen.'
        $exitCode = 2
    } else {
        $inventory = Join-Path $work 'Paketversionen.tsv'
        $union = @($covered | ForEach-Object { $_.Paket + "`t" + $_.Version } | Sort-Object -Unique)
        Write-Utf8 $inventory (($union -join "`n") + "`n")
        $api = Start-Pruefprozess $dotnet @($helper,$inventory,$versioning) 'NuGet-API-live' 105
        if ($api.Output.Trim()) { Write-Bericht $api.Output.Trim() }
        $findings = @()
        $officialFailed = $false
        foreach ($platform in $platforms) {
            $job = $projects[$platform]
            try {
                $result = Start-Pruefprozess $dotnet ($job.Command + @('--vulnerable','--config',$config)) "Microsoft-Audit-$platform" 100
                $framework = Read-MicrosoftBericht $result $job.Path -Sicherheitsdaten
                $platformFindings = @(Get-MicrosoftTreffer $framework $job.Scope $platform)
                $findings += $platformFindings
                Write-Bericht "Microsoft NuGet · $platform · $($platformFindings.Count) bekannte Sicherheitsmeldungen."
                foreach ($finding in $platformFindings) { Write-Bericht $finding }
            } catch {
                $officialFailed = $true
                Write-Bericht "FEHLGESCHLAGEN | Microsoft NuGet · $platform · $($_.Exception.Message)"
            }
        }
        $summary = [regex]::Match($api.Output, "(?m)^NuGet\.org live: $($union.Count) Paketversionen, (?:[2-9]|1[0-6]) Datenblätter, (\d+) Treffer\.\r?$")
        $apiComplete = !$api.Error.Trim() -and $summary.Success -and
            (($api.Code -eq 0 -and $summary.Groups[1].Value -eq '0') -or
             ($api.Code -eq 1 -and $summary.Groups[1].Value -ne '0'))
        if ($apiComplete -and !$officialFailed) {
            if ($NurWindows) {
                Write-Bericht 'VOLLSTÄNDIG | API-Abruf und offizieller Microsoft-Audit für Windows x64 abgeschlossen. Linux nicht geprüft.'
            } else {
                Write-Bericht 'VOLLSTÄNDIG | API-Abruf und offizieller Microsoft-Audit für beide Plattformen abgeschlossen.'
            }
        }
        if ($apiComplete -and !$officialFailed -and $api.Code -eq 0 -and $findings.Count -eq 0) {
            Write-Bericht 'BESTANDEN | API-Abruf und offizieller Microsoft-Audit vollständig. Kein bekannter Treffer im bestätigten Bestand.'
            $exitCode = 0
        } elseif ($api.Code -eq 1 -or $findings.Count -gt 0) {
            Write-Bericht 'FEHLGESCHLAGEN | Bekannte Schwachstellen im ausgelieferten oder aufgelösten Paketbestand gemeldet.'
            $exitCode = 1
        } else {
            Write-Bericht "FEHLGESCHLAGEN | Kein vollständiger Live-Nachweis. API-Prüfcode $($api.Code)."
        }
    }
} catch { Write-Bericht "FEHLGESCHLAGEN | $($_.Exception.Message)" }
finally { Write-Host "Lokaler Prüfbericht: $report" }
exit $exitCode
