# Copyright (C) 2026 Michael Nicola
# SPDX-License-Identifier: GPL-3.0-only

param(
    [Parameter(Mandatory)][string]$Programm,
    [Parameter(Mandatory)][string]$Pruefverzeichnis
)

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $Programm).Path
$version = (Get-Item -LiteralPath $executable).VersionInfo.ProductVersion -replace '\+.*$',''
$output = Join-Path (Resolve-Path -LiteralPath $Pruefverzeichnis).Path ('Vier-Designs-' + (Get-Date -Format 'HHmmss'))
New-Item -ItemType Directory -Path $output | Out-Null
$log = Join-Path $output 'Design-Pruefung.log'
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SaarossDesignWindow {
    [StructLayout(LayoutKind.Sequential)] public struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Bounds bounds);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr deviceContext, uint flags);
}
'@
$themes = @('Hell','Dunkel','Systemautomatik','Hoher-Kontrast')
for ($index=0; $index -lt $themes.Count; $index++) {
    $name = $themes[$index]
    $id = [guid]::NewGuid().ToString('N')
    $configuration = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SaarOSS-Mail-Avalonia\pruefprofile\$id\konfiguration"
    New-Item -ItemType Directory -Path $configuration | Out-Null
    @{Appearance=@{Mode=$index};WindowWidth=1320;WindowHeight=780;ReaderPosition=@('Bottom','Right','Hidden','Bottom')[$index]} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $configuration 'ansicht.json') -Encoding utf8
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $executable -ArgumentList '--pruefprofil',$id -PassThru
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(12)
        do {
            Start-Sleep -Milliseconds 160
            $process.Refresh()
        } until ($process.HasExited -or $process.MainWindowHandle -ne 0 -or [DateTime]::UtcNow -gt $deadline)
        if ($process.HasExited -or $process.MainWindowTitle -ne "SaarOSS Mail · Avalonia $version") { throw "Fenster fehlt in $name." }
        $start = $clock.ElapsedMilliseconds
        $handle = $process.MainWindowHandle
        $bounds = [SaarossDesignWindow+Bounds]::new()
        [void][SaarossDesignWindow]::SetForegroundWindow($handle)
        Start-Sleep -Milliseconds 600
        if (-not [SaarossDesignWindow]::GetWindowRect($handle,[ref]$bounds)) { throw "Fensterrechteck fehlt für $name." }
        $image = [Drawing.Bitmap]::new($bounds.Right-$bounds.Left,$bounds.Bottom-$bounds.Top)
        $graphics = [Drawing.Graphics]::FromImage($image)
        try {
            if ([SaarossDesignWindow]::GetForegroundWindow() -eq $handle) {
                $graphics.CopyFromScreen($bounds.Left,$bounds.Top,0,0,$image.Size)
            } else {
                $deviceContext = $graphics.GetHdc()
                try { $rendered = [SaarossDesignWindow]::PrintWindow($handle,$deviceContext,2) }
                finally { $graphics.ReleaseHdc($deviceContext) }
                if (-not $rendered) { throw "Das isolierte Fenster konnte nicht gerendert werden: $name." }
            }
            $palette = @{}
            for ($x=35; $x -lt $image.Width-20; $x+=57) {
                for ($y=45; $y -lt $image.Height-20; $y+=45) {
                    $color = $image.GetPixel($x,$y).ToArgb()
                    $palette[$color] = $true
                }
            }
            if ($palette.Count -lt 6) { throw "Der Screenshot hat keine erkennbare Oberfläche: $name." }
            $image.Save((Join-Path $output "Avalonia-$name.png"),[Drawing.Imaging.ImageFormat]::Png)
        } finally { $graphics.Dispose(); $image.Dispose() }
        if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(9000) -or $process.ExitCode -ne 0) { throw "Reguläres Schließen fehlgeschlagen: $name." }
        "BESTANDEN · $name, Hauptfenster nach $start ms sichtbar, Screenshot gespeichert, regulär beendet." | Tee-Object -FilePath $log -Append
    } finally {
        if (-not $process.HasExited) { [void]$process.CloseMainWindow(); [void]$process.WaitForExit(4000) }
        $process.Dispose()
    }
}
