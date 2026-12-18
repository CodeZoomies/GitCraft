#requires -Version 5.1
<#
    Applies GitHub rulesets that protect this repository:

      "Protect main" (branch ruleset on refs/heads/main)
        - No deletions, no force pushes.
        - Every change lands via a pull request with 1 approving review.
        - The approval must come from a code owner (.github/CODEOWNERS lists
          only the maintainer), so effectively only the maintainer's approval
          counts, and stale approvals are dismissed on new pushes.
        - All review conversations must be resolved.
        - Required status checks (GitHub Actions, integration 15368), and the
          branch must be up to date before merging:
            * "PR source branch"      - PRs into main only from feature/*
            * "Build and smoke tests" - solution builds, smoke suite passes
        - Repository admins are bypass actors in "pull_request" mode only:
          an admin can merge (including their own PRs, which they cannot
          approve themselves) past these rules, but cannot push directly
          to main. Bypasses are recorded in the audit log.

      "Protect release tags" (tag ruleset on refs/tags/v*)
        - Release tags cannot be deleted or force-pushed (admins bypass).

    PREREQUISITES (in order):
      1. .github/CODEOWNERS and .github/workflows/ci.yml are committed to main.
      2. The repository is PUBLIC. Rulesets are unavailable on private
         repositories on the free plan, and this script refuses to run
         while the repo is private.
      3. `gh` is installed and authenticated as a repository admin.

    The script is idempotent: an existing ruleset with the same name is
    updated (PUT replaces the whole ruleset, hence the full payloads below).

    Usage:
        powershell -NoProfile -ExecutionPolicy Bypass -File tools\apply-github-rulesets.ps1 `
            [-Repo CodeZoomies/GitCraft] [-DryRun]
#>
[CmdletBinding()]
param(
    [string]$Repo = 'CodeZoomies/GitCraft',

    # Print the ruleset payloads without calling the write endpoints.
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-GhJson {
    param(
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    $output = & gh @Arguments 2>&1
    if ($LASTEXITCODE -ne 0)
    {
        throw "gh $($Arguments -join ' ') failed:`n$output"
    }

    if ([string]::IsNullOrWhiteSpace($output)) { return $null }
    return ($output | ConvertFrom-Json)
}

# --- Preconditions -----------------------------------------------------------

$repoInfo = Invoke-GhJson @('repo', 'view', $Repo, '--json', 'visibility,viewerPermission')
if ($repoInfo.viewerPermission -ne 'ADMIN')
{
    throw "$Repo - you need ADMIN permission (you have '$($repoInfo.viewerPermission)')."
}

if ($repoInfo.visibility -eq 'PRIVATE' -and -not $DryRun)
{
    throw "$Repo is still private. Rulesets need a public repository on the free plan - make it public first, then re-run."
}

if ($repoInfo.visibility -eq 'PRIVATE')
{
    Write-Warning "$Repo is private; -DryRun only prints the payloads."
}

# --- Payloads ----------------------------------------------------------------

# RepositoryRole actor_id 5 = repository admin.
$adminBypassPullRequest = @(@{
    actor_id    = 5
    actor_type  = 'RepositoryRole'
    bypass_mode = 'pull_request'
})
$adminBypassAlways = @(@{
    actor_id    = 5
    actor_type  = 'RepositoryRole'
    bypass_mode = 'always'
})

$protectMain = [ordered]@{
    name            = 'Protect main'
    target          = 'branch'
    enforcement     = 'active'
    bypass_actors   = $adminBypassPullRequest
    conditions      = @{ ref_name = @{ include = @('refs/heads/main'); exclude = @() } }
    rules           = @(
        @{ type = 'deletion' }
        @{ type = 'non_fast_forward' }
        @{
            type       = 'pull_request'
            parameters = @{
                allowed_merge_methods              = @('merge', 'squash', 'rebase')
                dismiss_stale_reviews_on_push      = $true
                require_code_owner_review          = $true
                require_last_push_approval         = $false
                required_approving_review_count    = 1
                required_review_thread_resolution  = $true
            }
        }
        @{
            type       = 'required_status_checks'
            parameters = @{
                strict_required_status_checks_policy = $true
                required_status_checks               = @(
                    @{ context = 'PR source branch'; integration_id = 15368 }
                    @{ context = 'Build and smoke tests'; integration_id = 15368 }
                )
            }
        }
    )
}

$protectTags = [ordered]@{
    name          = 'Protect release tags'
    target        = 'tag'
    enforcement   = 'active'
    bypass_actors = $adminBypassAlways
    conditions    = @{ ref_name = @{ include = @('refs/tags/v*'); exclude = @() } }
    rules         = @(
        @{ type = 'deletion' }
        @{ type = 'non_fast_forward' }
    )
}

# --- Apply (create or update by name) ----------------------------------------

function Save-Ruleset {
    param(
        [Parameter(Mandatory = $true)]$Ruleset
    )

    $payload = $Ruleset | ConvertTo-Json -Depth 10
    if ($DryRun)
    {
        Write-Host "`n--- $($Ruleset.name) (dry run) ---"
        Write-Host $payload
        return
    }

    $existing = Invoke-GhJson @('api', "repos/$Repo/rulesets")
    $match = @($existing | Where-Object { $_.name -eq $Ruleset.name }) | Select-Object -First 1

    $tempFile = [IO.Path]::GetTempFileName()
    try
    {
        [IO.File]::WriteAllText($tempFile, $payload)
        if ($null -ne $match)
        {
            $saved = Invoke-GhJson @('api', '--method', 'PUT', "repos/$Repo/rulesets/$($match.id)", '--input', $tempFile)
            Write-Host "Updated ruleset '$($Ruleset.name)' (id $($saved.id))."
        }
        else
        {
            $saved = Invoke-GhJson @('api', '--method', 'POST', "repos/$Repo/rulesets", '--input', $tempFile)
            Write-Host "Created ruleset '$($Ruleset.name)' (id $($saved.id))."
        }
    }
    finally
    {
        Remove-Item $tempFile -Force -ErrorAction SilentlyContinue
    }
}

Save-Ruleset $protectMain
Save-Ruleset $protectTags

if (-not $DryRun)
{
    Write-Host "`nActive rulesets on $Repo`:"
    Invoke-GhJson @('api', "repos/$Repo/rulesets") |
        Format-Table name, enforcement, target -AutoSize | Out-String | Write-Host
}
