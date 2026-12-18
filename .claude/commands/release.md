---
description: Start a GitCraft release - opens the version-bump PR (merging it publishes the release via GitHub Actions)
argument-hint: "[version, e.g. 1.7.0]"
---

Releases are published by GitHub Actions: merging a pull request into `main` runs `.github/workflows/release.yml`, which builds, runs the smoke tests, publishes win-x64 and win-arm64 (with `Unblock-GitCraft.ps1`/`.cmd` in each zip) and creates release `v<Version>` from `src/GitCraft/GitCraft.csproj`. `main` is protected: never commit or push to it directly. Arguments: $ARGUMENTS

1. Determine the target version: the argument if given; otherwise ask the user. Check that `gh release view vX.Y.Z` finds no existing release. If it does, report it and stop.
2. If the current branch is not `main`, has an open PR into `main`, and has changes to ship, bump `<Version>` in `src/GitCraft/GitCraft.csproj` there, commit ("Bump version to X.Y.Z") and push. Otherwise: from an up-to-date `main` with a clean tree, create `release/X.Y.Z`, bump the version, commit, push, and open a PR into `main` titled "Release X.Y.Z".
3. Report the PR URL. Tell the user that merging it publishes the release, and that the "Version bump" and "Build and smoke tests" checks should be green first. Never merge the PR yourself.
4. If the user later reports that the Release workflow failed: show the failing step (`gh run list --workflow release.yml`, `gh run view <id> --log-failed`) and suggest re-running it from the Actions tab. Only as a last resort, with the user's go-ahead, run `pwsh tools/release.ps1` from an up-to-date `main`, which builds and publishes the same release locally.
