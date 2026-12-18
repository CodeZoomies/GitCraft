<#
.SYNOPSIS
    Captures the GitCraft main window to docs/screenshot.png.
.DESCRIPTION
    Start GitCraft with a repository open, then run this script. It uses
    PrintWindow so the capture is correct even when other windows overlap.
#>
param(
    [string]$Output = (Join-Path $PSScriptRoot '..\docs\screenshot.png'),
    [int]$Width = 1700,
    [int]$Height = 1040
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class GitCraftCapture {
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
try { [GitCraftCapture]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null } catch { }

$process = Get-Process GitCraft -ErrorAction SilentlyContinue |
    Where-Object { $_.MainWindowHandle -ne 0 } |
    Select-Object -First 1
if (-not $process) { throw 'GitCraft is not running. Start it with a repository open first.' }

# Wait until the repository is loaded (the title becomes "GitCraft - <repo>").
for ($i = 0; $i -lt 60; $i++) {
    $process.Refresh()
    if ($process.MainWindowTitle -match '-') { break }
    Start-Sleep -Milliseconds 250
}

$handle = $process.MainWindowHandle
[GitCraftCapture]::ShowWindow($handle, 9) | Out-Null
[GitCraftCapture]::SetWindowPos($handle, [IntPtr](-1), 110, 70, $Width, $Height, 0x0040) | Out-Null
Start-Sleep -Seconds 2

$rect = New-Object GitCraftCapture+RECT
[GitCraftCapture]::GetWindowRect($handle, [ref]$rect) | Out-Null
$windowWidth = $rect.Right - $rect.Left
$windowHeight = $rect.Bottom - $rect.Top

$bitmap = New-Object System.Drawing.Bitmap $windowWidth, $windowHeight
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$hdc = $graphics.GetHdc()
$ok = [GitCraftCapture]::PrintWindow($handle, $hdc, 2)
$graphics.ReleaseHdc($hdc)
$graphics.Dispose()

if (-not $ok) {
    # Fall back to a screen grab of the exact window rectangle.
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, (New-Object System.Drawing.Size $windowWidth, $windowHeight))
    $graphics.Dispose()
}

$outputPath = [System.IO.Path]::GetFullPath($Output)
New-Item -ItemType Directory -Path (Split-Path $outputPath) -Force | Out-Null
$bitmap.Save($outputPath, [System.Drawing.Imaging.ImageFormat]::Png)
$bitmap.Dispose()

# Leave the window on the primary monitor, no longer topmost.
[GitCraftCapture]::SetWindowPos($handle, [IntPtr](-2), 110, 70, $Width, $Height, 0x0004) | Out-Null

Write-Output "Captured $outputPath ($($windowWidth)x$($windowHeight), title='$($process.MainWindowTitle)')"
