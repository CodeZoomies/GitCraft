---
description: Build GitCraft locally and publish a GitHub release (no GitHub Actions)
argument-hint: "[version, e.g. 1.4.0] [--draft]"
---

Publish a GitCraft release from this machine using `tools/release.ps1`. Arguments: $ARGUMENTS

1. Determine the target version: the argument if given, otherwise `<Version>` in `src/GitCraft/GitCraft.csproj`. If the argument differs from the csproj version, bump the csproj `<Version>`, commit ("Bump version to X.Y.Z") and push to `main`. The release script requires a clean tree with local `main` equal to `origin/main`.
2. Check `git status`, that the branch is `main`, and that tag `vX.Y.Z` has no existing GitHub release (`gh release view vX.Y.Z`). If a problem is found, report it instead of working around it.
3. Run `pwsh tools/release.ps1 -Version X.Y.Z` (add `-Draft` if `--draft` was passed; pass `-Notes` only if the user supplied release notes). This builds, runs the smoke tests, publishes win-x64 and win-arm64, bundles `Unblock-GitCraft.ps1`/`.cmd` into each zip, and creates the release with `gh`.
4. Report the release URL and the zip names/sizes. If the script fails, show the failing step's output and do not retry with checks bypassed.
