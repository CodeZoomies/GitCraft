#requires -Version 5.1
<#
    Makes GitCraft runnable on machines where Windows SmartScreen flags the
    download ("Windows protected your PC").

    Files downloaded from the internet carry a Mark of the Web (Zone.Identifier
    stream). This script removes it from every file next to the script, so
    GitCraft.exe starts without the SmartScreen prompt. No admin rights needed.

    Usage (from the extracted folder):
        powershell -NoProfile -ExecutionPolicy Bypass -File .\Unblock-GitCraft.ps1
    or just double-click Unblock-GitCraft.cmd.

    Note: this cannot override a company policy (AppLocker / WDAC / Intune)
    that blocks unsigned executables; ask IT to allow-list GitCraft.exe then.
#>
[CmdletBinding()]
param(
    # Do not wait for Enter at the end (for scripts/automation).
    [switch]$NoPause
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$count = 0
Get-ChildItem -LiteralPath $root -File -Recurse | ForEach-Object {
    if (Get-Item -LiteralPath $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue) {
        Unblock-File -LiteralPath $_.FullName
        $count++
    }
}

$exe = Join-Path $root 'GitCraft.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    Write-Host "Unblocked $count file(s), but GitCraft.exe was not found next to this script." -ForegroundColor Yellow
}
else {
    Write-Host "Unblocked $count file(s). GitCraft.exe should now start without the SmartScreen warning."
}

if (-not $NoPause) {
    Read-Host 'Press Enter to close' | Out-Null
}
