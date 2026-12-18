<#
.SYNOPSIS
    Creates a disposable demo repository with a local bare remote for testing GitCraft.
.DESCRIPTION
    Produces:
      <Base>\gitcraft-demo          working repository (currently on main, dirty)
      <Base>\gitcraft-demo-remote.git  bare remote
      <Base>\gitcraft-demo-peer    second clone with an extra commit (for pull tests)
    Default base is %TEMP%\opencode\gitcraft-demo-lab.
#>
param(
    [string]$Base = (Join-Path $env:TEMP 'opencode\gitcraft-demo-lab')
)

$ErrorActionPreference = 'Stop'

function Invoke-Git {
    param([string]$WorkDir, [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
    $ErrorActionPreference = 'Continue'
    $output = & git -C $WorkDir @Rest 2>&1
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "git $($Rest -join ' ') failed in $WorkDir`n$($output | Out-String)"
    }
    return $output
}

if (Test-Path $Base) { Remove-Item -Recurse -Force $Base }
New-Item -ItemType Directory -Path $Base | Out-Null

$seed = Join-Path $Base 'gitcraft-demo'
$remote = Join-Path $Base 'gitcraft-demo-remote.git'
$peer = Join-Path $Base 'gitcraft-demo-peer'

# ---- seed repository -------------------------------------------------------
New-Item -ItemType Directory -Path $seed | Out-Null
Invoke-Git $seed init -b main | Out-Null
Invoke-Git $seed config user.name 'Ada Lovelace' | Out-Null
Invoke-Git $seed config user.email 'ada@example.com' | Out-Null
Invoke-Git $seed config commit.gpgsign false | Out-Null

New-Item -ItemType Directory -Path (Join-Path $seed 'src') | Out-Null
New-Item -ItemType Directory -Path (Join-Path $seed 'docs') | Out-Null

@'
# Aurora Notes

A tiny sample project used to exercise GitCraft: branches, diffs, commits and remotes.

## Running

```sh
node src/app.js
```

## Features

- Markdown notes
- Tiny JavaScript app
- A stylesheet with a calm palette
'@ | Set-Content -Path (Join-Path $seed 'README.md') -Encoding utf8

@'
const notes = [
  { id: 1, title: "Welcome to Aurora", body: "Open a repository in GitCraft to get started." },
  { id: 2, title: "Sync your work", body: "Fetch, pull and push without leaving the app." },
];

function listNotes() {
  for (const note of notes) {
    console.log(`${note.id}. ${note.title}`);
    console.log(`   ${note.body}`);
  }
}

listNotes();
'@ | Set-Content -Path (Join-Path $seed 'src/app.js') -Encoding utf8

@'
:root {
  --bg: #0e1014;
  --surface: #151921;
  --accent: #8b5cf6;
  --text: #e8eaf0;
}

body {
  margin: 0;
  font-family: "Segoe UI Variable Text", "Segoe UI", sans-serif;
  background: var(--bg);
  color: var(--text);
}

.card {
  border: 1px solid #262c38;
  border-radius: 12px;
  padding: 20px;
  background: var(--surface);
}
'@ | Set-Content -Path (Join-Path $seed 'src/styles.css') -Encoding utf8

@'
# Roadmap

- [x] Repository browser
- [x] Commit, push and pull
- [ ] Merge conflict editor
- [ ] Commit graph lanes
'@ | Set-Content -Path (Join-Path $seed 'docs/ROADMAP.md') -Encoding utf8

Invoke-Git $seed add -A | Out-Null
Invoke-Git $seed commit -m 'Initial commit: Aurora notes scaffold' | Out-Null

# A feature branch with a couple of commits.
Invoke-Git $seed checkout -b feature/login | Out-Null
@'
export function createSession(user) {
  return {
    user,
    createdAt: new Date().toISOString(),
    token: `demo-${Math.random().toString(36).slice(2)}`,
  };
}

export function isExpired(session, ttlMs = 60 * 60 * 1000) {
  return Date.now() - new Date(session.createdAt).getTime() > ttlMs;
}
'@ | Set-Content -Path (Join-Path $seed 'src/auth.js') -Encoding utf8
Invoke-Git $seed add -A | Out-Null
Invoke-Git $seed commit -m 'Add session helpers for the login flow' | Out-Null

@'
import { createSession, isExpired } from './auth.js';

const session = createSession('ada');

if (isExpired(session)) {
  console.log('Session expired, please sign in again.');
} else {
  console.log(`Signed in as ${session.user}`);
}
'@ | Set-Content -Path (Join-Path $seed 'src/login.js') -Encoding utf8
Invoke-Git $seed add -A | Out-Null
Invoke-Git $seed commit -m 'Wire up the demo login screen' | Out-Null

# Back to main for one more commit.
Invoke-Git $seed checkout main | Out-Null
@'
# Contributing

1. Create a branch with `git checkout -b feature/my-change`.
2. Open the repository in GitCraft.
3. Stage, review the diff, commit, and push.

Keep pull requests small and focused.
'@ | Set-Content -Path (Join-Path $seed 'docs/CONTRIBUTING.md') -Encoding utf8
Invoke-Git $seed add -A | Out-Null
Invoke-Git $seed commit -m 'Document the contribution workflow' | Out-Null

# ---- bare remote + push ----------------------------------------------------
Invoke-Git $Base init --bare $remote | Out-Null
Invoke-Git $remote symbolic-ref HEAD refs/heads/main | Out-Null
Invoke-Git $seed remote add origin $remote | Out-Null
Invoke-Git $seed push -u origin main | Out-Null
Invoke-Git $seed push -u origin feature/login | Out-Null

# ---- peer clone makes an upstream commit (pull test) ----------------------
Invoke-Git $Base clone $remote $peer | Out-Null
Invoke-Git $peer config user.name 'Grace Hopper' | Out-Null
Invoke-Git $peer config user.email 'grace@example.com' | Out-Null
@'
## Changelog

### 0.2.0
- Added login scaffolding.
- Documented contribution flow.
'@ | Set-Content -Path (Join-Path $peer 'CHANGELOG.md') -Encoding utf8
Invoke-Git $peer add -A | Out-Null
Invoke-Git $peer commit -m 'Add changelog for 0.2.0' | Out-Null
Invoke-Git $peer push | Out-Null

# ---- leave the seed repo dirty on main ------------------------------------
Invoke-Git $seed fetch origin | Out-Null
Set-Content -Path (Join-Path $seed 'README.md') -Encoding utf8 -Value @'
# Aurora Notes

A tiny sample project used to exercise GitCraft: branches, diffs, commits and remotes.

> Now with a line added on main that is waiting to be committed.
'@
Invoke-Git $seed add README.md | Out-Null

@'
body {
  background: radial-gradient(circle at 20% 0%, #1b2030 0%, #0e1014 55%);
}
'@ | Add-Content -Path (Join-Path $seed 'src/styles.css') -Encoding utf8

New-Item -ItemType Directory -Path (Join-Path $seed 'scratch') | Out-Null
@'
Ideas that are not tracked yet:

- A commit graph with lanes
- Keyboard-first staging
- A built-in merge editor
'@ | Set-Content -Path (Join-Path $seed 'scratch/ideas.md') -Encoding utf8

Set-Content -Path (Join-Path $seed 'src/theme.js') -Encoding utf8 -Value @'
export const palette = {
  background: "#0e1014",
  surface: "#151921",
  accent: "#8b5cf6",
};
'@
Invoke-Git $seed add src/theme.js | Out-Null

Write-Host "Demo lab ready:"
Write-Host "  working repo : $seed"
Write-Host "  bare remote  : $remote"
Write-Host "  peer clone   : $peer"
Write-Host ""
Write-Host "Expected state: branch main, 1 staged file, 2 unstaged files, 1 untracked file, 1 commit behind origin/main."
