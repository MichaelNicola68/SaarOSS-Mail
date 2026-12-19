# Copyright (C) 2026 Michael Nicola
# SPDX-License-Identifier: GPL-3.0-only

param(
    [Parameter(Mandatory)][string]$Pruefverzeichnis
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repo 'artifacts\upgrade-test\20261210-183618'
$setupFile = Join-Path $source 'SaarOSS-Mail-UpgradeTest.exe'
$testRoot = Join-Path (Resolve-Path -LiteralPath $Pruefverzeichnis).Path ('WPF-Assistent-' + (Get-Date -Format 'HHmmss'))
$program = Join-Path $testRoot 'Programm'
$env:SAAROSS_MAIL_DATA_ROOT = Join-Path $testRoot 'Profil'
$profile = Join-Path $env:SAAROSS_MAIL_DATA_ROOT 'SaarOSS Mail'
$log = Join-Path $testRoot 'Assistent.log'
New-Item -ItemType Directory -Path $profile -Force | Out-Null
$fixtures = @('accounts.json','preferences.json','ui-settings.json')
foreach ($file in $fixtures) { Copy-Item -LiteralPath (Join-Path $source "Profil\SaarOSS Mail\$file") -Destination $profile }
$oldHashes = (Get-FileHash -LiteralPath ($fixtures | ForEach-Object { Join-Path $profile $_ })).Hash
$runtime = Get-ChildItem (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory |
    Where-Object Name -Match '^10\.' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($lib in 'UIAutomationTypes.dll','UIAutomationClient.dll','WindowsBase.dll') {
    Add-Type -LiteralPath (Join-Path $runtime.FullName $lib)
}
$scope = [Windows.Automation.TreeScope]::Descendants
$all = [Windows.Automation.Condition]::TrueCondition
$setup = Start-Process -FilePath $setupFile -ArgumentList "/DIR=`"$program`"",'/NORESTART',"/LOG=`"$(Join-Path $testRoot 'Inno-Setup.log')`"" -PassThru
try {
    $steps = @()
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    while (-not $setup.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $setup.Refresh()
        $allowedProcesses = @($setup.Id) + @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($setup.Id)" | Select-Object -ExpandProperty ProcessId)
        $window = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$all) |
            Where-Object { $_.Current.ProcessId -in $allowedProcesses -and $_.Current.Name -match 'SaarOSS Mail' } |
            Select-Object -First 1
        if (-not $window) { Start-Sleep -Milliseconds 250; continue }
        $elements = @($window.FindAll($scope,$all))
        $selection = $null
        $toggle = $null
        $license = $elements | Where-Object { $_.Current.Name -match 'Ich akzeptiere' -and $_.Current.IsEnabled -and -not $_.Current.IsOffscreen } | Select-Object -First 1
        if ($license -and $license.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selection)) {
            $selection.Select()
        }
        $start = $elements | Where-Object {
            $_.Current.Name -eq 'SaarOSS Mail starten' -and -not $_.Current.IsOffscreen
        } | Select-Object -First 1
        if ($start -and $start.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern,[ref]$toggle) -and $toggle.Current.ToggleState -eq 'On') { $toggle.Toggle() }
        $button = $elements | Where-Object {
            $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and
            ($_.Current.Name -replace '&','') -match '^(Weiter|Installieren|Fertigstellen)' -and
            $_.Current.IsEnabled -and -not $_.Current.IsOffscreen
        } | Select-Object -First 1
        if ($button) {
            $steps += $button.Current.Name
            $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
        Start-Sleep -Milliseconds 350
    }
    if (-not $setup.HasExited -or $setup.ExitCode -ne 0) { throw 'Der interaktive Prüfinstaller wurde nicht erfolgreich beendet.' }
    $app = Get-Item -LiteralPath (Join-Path $program 'SaarOSS.Mail.exe')
    if ($app.VersionInfo.ProductVersion -ne '0.2.8-alpha1') { throw 'Installierte Testversion stimmt nicht.' }
    if (Compare-Object $oldHashes (Get-FileHash -LiteralPath ($fixtures | ForEach-Object { Join-Path $profile $_ })).Hash) { throw 'Die synthetischen Konten oder Einstellungen wurden verändert.' }
    $uninstaller = Get-ChildItem -LiteralPath $program -Filter 'unins*.exe' | Select-Object -First 1
    $uninstall = Start-Process -FilePath $uninstaller.FullName -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -PassThru -Wait -WindowStyle Hidden
    if ($uninstall.ExitCode -or (Test-Path -LiteralPath $app.FullName)) { throw 'Deinstallation des Prüfprogramms fehlgeschlagen.' }
    if (Compare-Object $oldHashes (Get-FileHash -LiteralPath ($fixtures | ForEach-Object { Join-Path $profile $_ })).Hash) { throw 'Die Deinstallation hat Prüfdaten geändert.' }
    @('BESTANDEN · Sichtbarer deutscher Installationsassistent der 0.2.8-Testvariante.',
      "Schaltflächen: $($steps -join ', ')",'BESTANDEN · Synthetische Kontoeinstellungen bei Installation und Deinstallation unverändert.') |
        Tee-Object -FilePath $log
} catch {
    "FEHLER · $($_.Exception.Message)" | Tee-Object -FilePath $log -Append
    throw
} finally {
    if (-not $setup.HasExited) { [void]$setup.CloseMainWindow() }
    $setup.Dispose()
}
