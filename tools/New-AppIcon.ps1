# SaarOSS Mail - Copyright (C) 2026 Michael Nicola
# Project lead: Michael Nicola | AI programming assistance: ChatGPT (OpenAI)
# SPDX-License-Identifier: GPL-3.0-only

[CmdletBinding()]
param(
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
if (-not $OutputPath) {
    $scriptDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
    $OutputPath = Join-Path $scriptDirectory '..\src\SaarOSS.Mail\Assets\saaross-mail.ico'
}
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $resolvedOutput) | Out-Null
$sizes = @(16, 32, 48, 64, 128, 256)
$frames = [Collections.Generic.List[byte[]]]::new()

foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.Clear([Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit

        $inset = [Math]::Max(0.5, $size * 0.035)
        $edge = $size - 2 * $inset
        $radius = $size * 0.22
        $path = [Drawing.Drawing2D.GraphicsPath]::new()
        $diameter = $radius * 2
        $path.AddArc($inset, $inset, $diameter, $diameter, 180, 90)
        $path.AddArc($size - $inset - $diameter, $inset, $diameter, $diameter, 270, 90)
        $path.AddArc($size - $inset - $diameter, $size - $inset - $diameter, $diameter, $diameter, 0, 90)
        $path.AddArc($inset, $size - $inset - $diameter, $diameter, $diameter, 90, 90)
        $path.CloseFigure()
        $blue = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(255, 23, 105, 170))
        $graphics.FillPath($blue, $path)

        $fontSize = $size * 0.70
        $family = [Drawing.FontFamily]::new('Segoe UI')
        $white = [Drawing.SolidBrush]::new([Drawing.Color]::White)
        $format = [Drawing.StringFormat]::new([Drawing.StringFormat]::GenericTypographic)
        $letter = [Drawing.Drawing2D.GraphicsPath]::new()
        $letter.AddString('S', $family, [int][Drawing.FontStyle]::Bold, $fontSize,
            [Drawing.RectangleF]::new(0, 0, $size, $size), $format)
        $letterBounds = $letter.GetBounds()
        $matrix = [Drawing.Drawing2D.Matrix]::new()
        $matrix.Translate(($size - $letterBounds.Width) / 2 - $letterBounds.X,
            ($size - $letterBounds.Height) / 2 - $letterBounds.Y - ($size * 0.045))
        $letter.Transform($matrix)
        $graphics.FillPath($white, $letter)

        $rect = [Drawing.Rectangle]::new(0, 0, $size, $size)
        $locked = $bitmap.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly,
            [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $imageStream = [IO.MemoryStream]::new()
        $imageWriter = [IO.BinaryWriter]::new($imageStream)
        try {
            $xorBytes = $size * $size * 4
            $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
            $maskBytes = $maskStride * $size
            $imageWriter.Write([UInt32]40)
            $imageWriter.Write([Int32]$size)
            $imageWriter.Write([Int32](2 * $size))
            $imageWriter.Write([UInt16]1)
            $imageWriter.Write([UInt16]32)
            $imageWriter.Write([UInt32]0)
            $imageWriter.Write([UInt32]$xorBytes)
            $imageWriter.Write([Int32]0)
            $imageWriter.Write([Int32]0)
            $imageWriter.Write([UInt32]0)
            $imageWriter.Write([UInt32]0)
            $pixelRow = New-Object byte[] ($size * 4)
            for ($y = $size - 1; $y -ge 0; $y--) {
                [Runtime.InteropServices.Marshal]::Copy([IntPtr]::Add($locked.Scan0, $y * $locked.Stride), $pixelRow, 0, $pixelRow.Length)
                $imageWriter.Write($pixelRow)
            }
            $maskRow = New-Object byte[] $maskStride
            for ($y = $size - 1; $y -ge 0; $y--) {
                [Array]::Clear($maskRow, 0, $maskRow.Length)
                [Runtime.InteropServices.Marshal]::Copy([IntPtr]::Add($locked.Scan0, $y * $locked.Stride), $pixelRow, 0, $pixelRow.Length)
                for ($x = 0; $x -lt $size; $x++) {
                    if ($pixelRow[($x * 4) + 3] -eq 0) { $maskRow[[int][Math]::Floor($x / 8.0)] = $maskRow[[int][Math]::Floor($x / 8.0)] -bor (0x80 -shr ($x % 8)) }
                }
                $imageWriter.Write($maskRow)
            }
            $imageWriter.Flush()
            $frames.Add($imageStream.ToArray())
        }
        finally {
            $bitmap.UnlockBits($locked)
            $imageWriter.Dispose()
            $imageStream.Dispose()
        }
    }
    finally {
        if ($format) { $format.Dispose() }
        if ($white) { $white.Dispose() }
        if ($family) { $family.Dispose() }
        if ($letter) { $letter.Dispose() }
        if ($matrix) { $matrix.Dispose() }
        if ($blue) { $blue.Dispose() }
        if ($path) { $path.Dispose() }
        $graphics.Dispose()
        $bitmap.Dispose()
    }
    Remove-Variable stream,format,white,font,blue,path -ErrorAction SilentlyContinue
}

$file = [IO.File]::Create($resolvedOutput)
$writer = [IO.BinaryWriter]::new($file)
try {
    $writer.Write([UInt16]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]$sizes.Count)
    $offset = 6 + (16 * $sizes.Count)
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $size = $sizes[$index]
        $frame = $frames[$index]
        $writer.Write([Byte]($(if ($size -eq 256) { 0 } else { $size })))
        $writer.Write([Byte]($(if ($size -eq 256) { 0 } else { $size })))
        $writer.Write([Byte]0)
        $writer.Write([Byte]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([UInt32]$frame.Length)
        $writer.Write([UInt32]$offset)
        $offset += $frame.Length
    }
    foreach ($frame in $frames) { $writer.Write($frame) }
}
finally {
    $writer.Dispose()
    $file.Dispose()
}
Write-Host "Mehrgrößen-ICO erstellt: $resolvedOutput ($($sizes -join ', ') px)" -ForegroundColor Green
