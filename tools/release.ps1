#requires -Version 7
<#
    Builds GitCraft locally and publishes a GitHub release (no GitHub Actions needed).

    Steps: verify clean/pushed main -> build -> smoke tests -> publish win-x64 and
    win-arm64 single-file builds -> bundle the SmartScreen unblock scripts -> zip ->
    create (or update) the GitHub release with `gh`.

    The version defaults to <Version> in src/GitCraft/GitCraft.csproj and the tag is v<Version>.

    Usage:
        pwsh tools/release.ps1
        pwsh tools/release.ps1 -Draft
        pwsh tools/release.ps1 -Version 1.4.0 -Notes "Highlights..."
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [string]$Notes = '',
    [string[]]$Rids = @('win-x64', 'win-arm64'),
    [switch]$Draft,
    [switch]$SkipTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Step([string]$Title, [scriptblock]$Action) {
    Write-Host "==> $Title" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$Title failed (exit code $LASTEXITCODE)." }
}

$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $repo
$csproj = 'src/GitCraft/GitCraft.csproj'

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
$Version = $Version.TrimStart('v')
$tag = "v$Version"

# Preconditions
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub CLI (gh) is not installed.' }
gh auth status *> $null
if ($LASTEXITCODE -ne 0) { throw 'Not logged in to gh. Run: gh auth login' }

if (git status --porcelain) { throw 'Working tree is not clean. Commit or stash changes first.' }
git fetch origin --quiet --tags
$branch = git rev-parse --abbrev-ref HEAD
if ($branch -ne 'main') { throw "Release from main (currently on '$branch')." }
if ((git rev-parse HEAD) -ne (git rev-parse origin/main)) { throw 'Local main differs from origin/main. Push or pull first.' }

$csprojVersion = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($csprojVersion -ne $Version) { throw "csproj Version is $csprojVersion but releasing $Version. Bump the csproj first." }

gh release view $tag *> $null
if ($LASTEXITCODE -eq 0) { throw "Release $tag already exists on GitHub." }
$global:LASTEXITCODE = 0

# Build + test
Invoke-Step 'Build' { dotnet build GitCraft.sln -c Release --nologo }
if (-not $SkipTests) {
    Invoke-Step 'Smoke tests' { dotnet run --project tests/GitCraft.SmokeTests -c Release --no-build }
}

# Publish + zip
$dist = Join-Path $repo 'artifacts/release'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Path $dist | Out-Null
$zips = @()
foreach ($rid in $Rids) {
    $out = Join-Path $repo "publish/$rid"
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    Invoke-Step "Publish $rid" {
        dotnet publish $csproj -c Release -r $rid --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:DebugType=None -p:DebugSymbols=false -p:Version=$Version -o $out
    }
    Copy-Item tools/unblock.ps1 (Join-Path $out 'Unblock-GitCraft.ps1')
    Copy-Item tools/Unblock-GitCraft.cmd $out
    $zip = Join-Path $dist "GitCraft-$tag-$rid.zip"
    Compress-Archive -Path "$out/*" -DestinationPath $zip
    $zips += $zip
    Write-Host ("    {0} ({1:N1} MB)" -f (Split-Path $zip -Leaf), ((Get-Item $zip).Length / 1MB))
}

# Release
$ghArgs = @('release', 'create', $tag) + $zips + @('--title', "GitCraft $tag", '--target', 'main')
if ($Notes) { $ghArgs += @('--notes', $Notes) } else { $ghArgs += '--generate-notes' }
if ($Draft) { $ghArgs += '--draft' }
Invoke-Step "Create GitHub release $tag" { gh @ghArgs }
Write-Host "Done: $(gh release view $tag --json url --jq .url)" -ForegroundColor Green
