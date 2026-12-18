#requires -Version 5.1
<#
    GitCraft icon generator
    --------------------
    Draws the GitCraft app tile (violet -> blue gradient, white git-branch glyph)
    at several sizes with supersampling, writes PNGs and a PNG-compressed
    multi-resolution .ico. Re-runnable: outputs are overwritten.

    Usage:
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-icon.ps1
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $scriptRoot = Split-Path -Parent $PSCommandPath
    $OutputDirectory = Join-Path $scriptRoot '..\src\GitCraft\Assets'
}

Add-Type -AssemblyName System.Drawing

$assetDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($assetDirectory) | Out-Null

$iconSizes = @(16, 24, 32, 48, 64, 128, 256)

function New-RoundedRectanglePath {
    param(
        [single]$X,
        [single]$Y,
        [single]$Width,
        [single]$Height,
        [single]$Radius
    )

    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $diameter = [single]($Radius * 2)
    if ($diameter -gt $Width) { $diameter = $Width }
    if ($diameter -gt $Height) { $diameter = $Height }

    $path.AddArc($X, $Y, $diameter, $diameter, 180, 90)
    $path.AddArc($X + $Width - $diameter, $Y, $diameter, $diameter, 270, 90)
    $path.AddArc($X + $Width - $diameter, $Y + $Height - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($X, $Y + $Height - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap {
    param([int]$Size)

    # Supersample small icons more aggressively so the glyph stays crisp.
    $supersample = 4
    if ($Size -le 32) { $supersample = 8 }

    $canvas = $Size * $supersample
    $bitmap = New-Object System.Drawing.Bitmap $canvas, $canvas, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $graphics.Clear([System.Drawing.Color]::Transparent)

    $inset = [single]($canvas * 0.02)
    $tileSize = [single]($canvas - (2 * $inset))
    $radius = [single]($tileSize * 0.235)
    $tilePath = New-RoundedRectanglePath $inset $inset $tileSize $tileSize $radius

    # Diagonal violet -> blue tile.
    $tileRect = New-Object System.Drawing.RectangleF $inset, $inset, $tileSize, $tileSize
    $gradient = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $tileRect,
        [System.Drawing.Color]::FromArgb(255, 0x8B, 0x5C, 0xF6),
        [System.Drawing.Color]::FromArgb(255, 0x3B, 0x82, 0xF6),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal)
    $graphics.FillPath($gradient, $tilePath)

    # Soft glossy highlight across the top half, clipped to the tile.
    $glossRect = New-Object System.Drawing.RectangleF $inset, $inset, $tileSize, ([single]($tileSize * 0.58))
    $gloss = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $glossRect,
        [System.Drawing.Color]::FromArgb(52, 255, 255, 255),
        [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
        [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
    $graphics.SetClip($tilePath)
    $graphics.FillRectangle($gloss, $glossRect)
    $graphics.ResetClip()

    # Subtle inner rim keeps the tile crisp on any background.
    $rimWidth = [single][Math]::Max(1.0, ($supersample * 0.8))
    $rimPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(58, 255, 255, 255)), $rimWidth
    $rimPen.Alignment = [System.Drawing.Drawing2D.PenAlignment]::Inset
    $graphics.DrawPath($rimPen, $tilePath)

    # ------------------------------------------------------------
    # Git branch glyph
    #   trunk with two commit nodes, plus a forked lane ending in a
    #   third node. Strokes stay thick so it reads at 16 px.
    # ------------------------------------------------------------
    $w = [single]$canvas
    $trunkX = [single]($w * 0.365)
    $trunkTopY = [single]($w * 0.245)
    $trunkBottomY = [single]($w * 0.755)
    $topNodeY = [single]($w * 0.305)
    $bottomNodeY = [single]($w * 0.695)
    $forkNodeX = [single]($w * 0.665)
    $forkNodeY = [single]($w * 0.335)
    $forkStartY = [single]($w * 0.550)

    $strokeWidth = [single]($w * 0.082)
    $nodeRadius = [single]($w * 0.093)
    $white = [System.Drawing.Color]::White

    $glyphPen = New-Object System.Drawing.Pen $white, $strokeWidth
    $glyphPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $glyphPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $glyphPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    # Trunk.
    $graphics.DrawLine($glyphPen, $trunkX, $trunkTopY, $trunkX, $trunkBottomY)

    # Forked lane: rises from the trunk to the third node.
    $forkPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $forkPath.AddBezier(
        $trunkX, $forkStartY,
        [single]($w * 0.500), $forkStartY,
        [single]($w * 0.500), $forkNodeY,
        $forkNodeX, $forkNodeY)
    $graphics.DrawPath($glyphPen, $forkPath)

    # Commit nodes.
    $nodeBrush = New-Object System.Drawing.SolidBrush $white
    $nodeDiameter = [single]($nodeRadius * 2)
    $graphics.FillEllipse($nodeBrush, [single]($trunkX - $nodeRadius), [single]($topNodeY - $nodeRadius), $nodeDiameter, $nodeDiameter)
    $graphics.FillEllipse($nodeBrush, [single]($trunkX - $nodeRadius), [single]($bottomNodeY - $nodeRadius), $nodeDiameter, $nodeDiameter)
    $graphics.FillEllipse($nodeBrush, [single]($forkNodeX - $nodeRadius), [single]($forkNodeY - $nodeRadius), $nodeDiameter, $nodeDiameter)

    # Downsample to the requested size.
    $final = New-Object System.Drawing.Bitmap $Size, $Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $finalGraphics = [System.Drawing.Graphics]::FromImage($final)
    $finalGraphics.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
    $finalGraphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $finalGraphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $finalGraphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $finalGraphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $finalGraphics.Clear([System.Drawing.Color]::Transparent)
    $destination = New-Object System.Drawing.Rectangle 0, 0, $Size, $Size
    $finalGraphics.DrawImage($bitmap, $destination, 0, 0, $canvas, $canvas, [System.Drawing.GraphicsUnit]::Pixel)
    $finalGraphics.Dispose()

    # Clean up drawing resources.
    $glyphPen.Dispose()
    $forkPath.Dispose()
    $nodeBrush.Dispose()
    $rimPen.Dispose()
    $gloss.Dispose()
    $gradient.Dispose()
    $tilePath.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()

    return $final
}

function Get-PngBytes {
    param([System.Drawing.Bitmap]$Bitmap)

    $stream = New-Object System.IO.MemoryStream
    $Bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $stream.ToArray()
    $stream.Dispose()
    return ,$bytes
}

$entries = New-Object System.Collections.ArrayList

foreach ($size in $iconSizes) {
    $bitmap = New-IconBitmap $size
    $pngBytes = Get-PngBytes $bitmap
    $bitmap.Dispose()

    [void]$entries.Add([pscustomobject]@{
        Size  = $size
        Bytes = [byte[]]$pngBytes
    })

    if ($size -eq 64) {
        [System.IO.File]::WriteAllBytes((Join-Path $assetDirectory 'GitCraft-64.png'), [byte[]]$pngBytes)
    }
    elseif ($size -eq 256) {
        [System.IO.File]::WriteAllBytes((Join-Path $assetDirectory 'GitCraft-256.png'), [byte[]]$pngBytes)
    }
}

# ----------------------------------------------------------------
# Pack a PNG-compressed multi-resolution ICO (Vista+ layout).
# ICONDIR (6 bytes) + ICONDIRENTRY (16 bytes per image) + PNG data.
# ----------------------------------------------------------------
$icoPath = Join-Path $assetDirectory 'GitCraft.ico'
$fileStream = [System.IO.File]::Create($icoPath)
$writer = New-Object System.IO.BinaryWriter $fileStream

$writer.Write([uint16]0)                 # reserved
$writer.Write([uint16]1)                 # type: icon
$writer.Write([uint16]$entries.Count)    # image count

$dataOffset = 6 + (16 * $entries.Count)
foreach ($entry in $entries) {
    $dimension = [byte]0
    if ($entry.Size -lt 256) { $dimension = [byte]$entry.Size }  # 0 means 256

    $writer.Write($dimension)            # width
    $writer.Write($dimension)            # height
    $writer.Write([byte]0)               # palette count
    $writer.Write([byte]0)               # reserved
    $writer.Write([uint16]1)             # color planes
    $writer.Write([uint16]32)            # bits per pixel
    $writer.Write([uint32]$entry.Bytes.Length)
    $writer.Write([uint32]$dataOffset)
    $dataOffset += $entry.Bytes.Length
}

foreach ($entry in $entries) {
    $writer.Write([byte[]]$entry.Bytes)
}

$writer.Flush()
$writer.Dispose()
$fileStream.Dispose()

Write-Host ''
Write-Host ("GitCraft icon generated in {0}" -f $assetDirectory) -ForegroundColor Cyan
Write-Host ("  GitCraft.ico        {0,6} bytes  ({1} entries: {2})" -f (Get-Item $icoPath).Length, $entries.Count, (($iconSizes | ForEach-Object { "${_}px" }) -join ', '))
Write-Host ("  GitCraft-64.png     {0,6} bytes" -f (Get-Item (Join-Path $assetDirectory 'GitCraft-64.png')).Length)
Write-Host ("  GitCraft-256.png    {0,6} bytes" -f (Get-Item (Join-Path $assetDirectory 'GitCraft-256.png')).Length)
Write-Host ''
