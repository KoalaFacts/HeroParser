# GitHub Actions Workflows

This directory contains automated CI/CD workflows for HeroParser.

## Workflows Overview

### 🔨 [ci.yml](./ci.yml) - Build and Test

**Triggers:**
- Every push to any branch
- Pull requests to `main` or `develop`
- Version tags (`v*`)
- Merge queue

**What it does:**
1. **Build and Test** (Matrix: Ubuntu/Windows/macOS × .NET 8/9/10/11)
   - Restores dependencies
   - Builds in Release configuration
   - Runs all tests
   - Collects code coverage
   - Publishes a coverage summary to the run's job summary

2. **Code Quality**
   - Verifies no build warnings (TreatWarningsAsErrors=true)
   - Checks code formatting with `dotnet format`

3. **Docs Check** (Node 24, no dependencies)
   - Runs the tests of `.github/scripts/check-docs.ts`, then the checker itself
   - Fails on broken relative links or anchors, `docs/` pages not reachable from the README, repository paths in inline code that do not exist, a `CLAUDE.md` that is more than a pointer to `AGENTS.md`, and `.agents/skills` copies that differ from `.claude/skills`

4. **Docs Snippets Compile** (Node 24 + the `global.json` .NET SDK)
   - Runs the tests of `.github/scripts/check-doc-snippets.ts`, then compiles every ```` ```csharp ```` block of README.md and docs/*.md against `src/HeroParser`, `src/HeroParser.Console` and the source generator; errors point at the Markdown line

5. **Dependency Review**
   - Scans for vulnerable or incompatible dependencies
   - Blocks GPL-licensed dependencies
   - Comments on PRs with findings

**Artifacts:**
- Test results (30 days retention)
- Coverage report: cobertura XML + markdown summary (14 days retention)

---

### 🌐 [deploy-browser-demo.yml](./deploy-browser-demo.yml) - Browser Demo Build and Deploy

**Triggers:**
- Pull requests and `main` pushes touching `npm/**`, `src/HeroParser.Wasm/**`, `src/HeroParser/**`, `src/HeroParser.Generators/**`, the workflow, `global.json`, `Directory.Build.props` or the build-SDK setup action
- Manual `workflow_dispatch`

**What it does:**
- **Pull requests** (`Validate browser demo (no deployment)`): publishes the net10.0 WebAssembly build, installs the npm workspace with `npm ci`, builds the browser demo (includes `vue-tsc -b`), checks `vp fmt --check` and runs `node npm/tests/test-wasm.js`; installs Playwright Chromium and runs the headless smoke test of the built demo (`npm/examples/browser-demo/`) served under `/HeroParser/demo/`. It does not write to GitHub Pages.
- **`main` / manual** (`Build and Deploy Demo`): repeats the build and deploys the built demo to the `gh-pages` branch.

---

### 📦 [publish-nuget.yml](./publish-nuget.yml) - Publish to NuGet

**Triggers:**
- When the **Create Release** workflow completes successfully (from either publishing a GitHub Release on `main` or manual dispatch)
- Manual workflow dispatch with an explicit version (for retries)

**What it does:**
1. Finds the release created by the completed workflow (or uses the requested retry version)
2. Validates version format (semantic versioning)
3. Downloads the three NuGet packages and symbol packages from that GitHub Release
4. Validates package contents and generates package provenance attestation
5. Publishes to NuGet.org and uploads artifacts for record-keeping

**Requirements:**
- GitHub environment: `production`
- NuGet.org Trusted Publishing configured (OIDC - no API keys needed!)

**Usage:**
1. Run **Create Release** from `main` with version `X.Y.Z`
2. After that workflow succeeds, NuGet publishing starts automatically
3. Package available at: https://www.nuget.org/packages/HeroParser

**Manual Republish:**
```bash
# Go to Actions → Publish to NuGet → Run workflow
# Enter the version of the release to republish
```

**Artifacts:**
- NuGet packages (.nupkg and .snupkg) - 90 days retention

---

### 🌐 [publish-npm.yml](./publish-npm.yml) - Publish to npm

**Triggers:**
- When the **Create Release** workflow completes successfully (from either publishing a GitHub Release on `main` or manual dispatch)
- Manual workflow dispatch with an explicit version (for retries)

**What it does:**
1. Determines the target release version from the completed **Create Release** run (or manual input) and verifies the tag commit is on `main`
2. Skips cleanly if that version of `heroparser` is already published on npm
3. Downloads the pre-built `heroparser-<version>.tgz` tarball (containing `index.js`, `index.d.ts`, `README.md`, and the generated WASM `_framework` assets packed by **Create Release**) from the GitHub Release and verifies its contents
4. Publishes `heroparser` to npm with `--provenance --access public`

**Requirements:**
- GitHub environment: `production`
- Either `NPM_TOKEN` secret (required for the initial package publish or token auth) or npm OIDC Trusted Publishing configured for `KoalaFacts/HeroParser` / `publish-npm.yml` / environment `production`

---

### 🚀 [publish-winget.yml](./publish-winget.yml) - Publish to WinGet

**Triggers:**
- When the "Create Release" workflow completes successfully (from either publishing a GitHub Release on `main` or manual dispatch)
- Manual workflow dispatch (for retrying or submitting custom versions)

**What it does:**
1. Determines the target release version (defaults to the latest release or manual input)
2. Validates the version format
3. Installs the official `wingetcreate` CLI tool on a Windows runner
4. Syncs the token owner's `winget-pkgs` fork with `microsoft/winget-pkgs` (best effort), so `wingetcreate` does not fail with "The forked repository could not be synced with the upstream commits"
5. Submits the updated release manifest to the `microsoft/winget-pkgs` repository, automatically opening a pull request

**Requirements:**
- GitHub secret: `WINGET_GITHUB_TOKEN` (Personal Access Token with `public_repo` scope)

**Usage:**
- Automatically triggers upon successful execution of the release workflow.
- Manual trigger: Actions → Publish to WinGet → Run workflow → (Optional) enter specific version

---

### 🚀 [publish-homebrew.yml](./publish-homebrew.yml) - Publish to Homebrew

**Triggers:**
- When the "Create Release" workflow completes successfully (from either publishing a GitHub Release on `main` or manual dispatch)
- Manual workflow dispatch (for retrying or submitting custom versions)

**What it does:**
1. Determines the target release version
2. Downloads the macOS (Intel/ARM) and Linux release tarballs
3. Calculates their SHA-256 checksums
4. Clones the `KoalaFacts/homebrew-heroparser` repository
5. Generates the updated Homebrew formula `Formula/heroparser.rb` and pushes it

**Requirements:**
- GitHub secret: `WINGET_GITHUB_TOKEN` (or default `GITHUB_TOKEN` with write access to the tap repo)

---

### 🚀 [publish-scoop.yml](./publish-scoop.yml) - Publish to Scoop

**Triggers:**
- When the "Create Release" workflow completes successfully (from either publishing a GitHub Release on `main` or manual dispatch)
- Manual workflow dispatch (for retrying or submitting custom versions)

**What it does:**
1. Determines the target release version
2. Downloads the Windows release zip file
3. Calculates its SHA-256 checksum
4. Clones the `KoalaFacts/scoop-heroparser` repository
5. Generates the updated Scoop JSON manifest `bucket/heroparser.json` and pushes it

**Requirements:**
- GitHub secret: `WINGET_GITHUB_TOKEN` (or default `GITHUB_TOKEN` with write access to the scoop bucket repo)

---

### 🚀 [publish-snap.yml](./publish-snap.yml) - Publish to Snap

**Triggers:**
- Manual workflow dispatch with an explicit version (requires `SNAPCRAFT_TOKEN`; not auto-triggered on release)

**What it does:**
1. Determines the target release version
2. Downloads the Linux x64 release tarball and extracts the binary
3. Prepares the build environment by dynamically inserting the version into `snap/snapcraft.yaml`
4. Requires `SNAPCRAFT_TOKEN`; fails explicitly when it is missing
5. Builds the Snap package using `canonical/action-build`
6. Publishes the Snap package to the Snap Store's stable channel using `canonical/action-publish`

**Requirements:**
- GitHub secret: `SNAPCRAFT_TOKEN` (Snap Store login token exported from `snapcraft export-login`, passed as `SNAPCRAFT_STORE_CREDENTIALS`)
- The `heroparser` snap must be registered in the store and the token must have permission to upload and release it. A successful build alone does not make the package installable.

---

### 🏁 [library-comparison.yml](./library-comparison.yml) - Library Comparison

**Triggers:**
- Manual `workflow_dispatch`, with an optional name filter

**What it does:**
- Runs [HeroParser.Comparisons](../../benchmarks/HeroParser.Comparisons/README.md) on Linux, Windows and macOS runners, x64 and ARM64, and puts each report in the job summary
- Not a release requirement: it reports the current standing and fails only when a library reads or writes wrong values

---

### 📊 [benchmarks.yml](./benchmarks.yml) - Performance Benchmarks

**Triggers:**
- Pull requests affecting `src/` or `benchmarks/`
- Pushes to `main` affecting `src/` or `benchmarks/`
- Manual workflow dispatch

**What it does:**
1. Runs BenchmarkDotNet throughput and same-runner A/B comparisons on .NET 10
2. Runs CSV Pipe correctness checks across .NET 8, 9, 10, and 11
3. Uploads benchmark results as artifacts
4. Posts results as PR comment (for PRs)

**Usage:**
- Benchmarks run automatically on relevant PRs
- Manual run: Actions → Performance Benchmarks → Run workflow

**Artifacts:**
- Benchmark results and reports (30 days retention)

### Frozen CSV History Source

[csv-pipe-history.yml](./csv-pipe-history.yml) is a manual (`workflow_dispatch` /
`workflow_call`) diagnostic workflow that fetches and verifies frozen commit
`89c06810e76c4623ebad3cfc89c4bcdef41acd59`, which can fall outside advertised
history after squash merges and branch deletion. Retrieval failures stop
validation without substituting a revision; provenance is uploaded even on
failure. Its `pull_request` trigger was retired after the 30-day artifacts of
runs `36732093817` and `36814110508` expired (the CSV Pipe timing experiment was
retired on 2026-10-25).

---

## Setup Instructions

### 1. Configure NuGet Trusted Publishing (OIDC)

**No long-lived API keys needed!** NuGet.org supports GitHub OIDC authentication.

1. **Go to NuGet.org Package Registration**
   - Visit: https://www.nuget.org/packages/manage/upload
   - Reserve the package ID: `HeroParser`

2. **Set up Trusted Publishing**
   - Package settings → Trusted publishers
   - Add GitHub Actions as a trusted publisher
   - Repository: `KoalaFacts/HeroParser`
   - Workflow: `publish-nuget.yml`
   - Environment: `production`

3. **Add Required Secrets**

Configure these in **Settings → Secrets and variables → Actions**:

| Secret | Description | How to get |
|--------|-------------|------------|
| `NUGET_USERNAME` | Your NuGet.org username | Your NuGet.org account username |

**Note**: The `NuGet/login@v1` action uses your username + GitHub OIDC to get a temporary (1-hour) API key. No long-lived API keys stored!

### 2. Required Environments

Create environment in **Settings → Environments**:

- **Name**: `production`
- **Protection rules**:
  - ✅ Required reviewers (recommended)
  - ✅ Wait timer: 5 minutes (optional safety delay)

**Important**: The environment name must be `production` to match the Trusted Publishing configuration on NuGet.org.

### 3. Branch Protection Rules

Recommended settings for `main` branch:

- ✅ Require status checks before merging
  - Required checks:
    - `Build and Test (ubuntu-latest, net10.0)`
    - `Build and Test (windows-latest, net10.0)`
    - `Build and Test (macos-latest, net10.0)`
    - `Code Quality`
    - `Docs Check`
    - `Docs Snippets Compile`
- ✅ Require pull request reviews (1 approval)
- ✅ Dismiss stale reviews on new commits
- ✅ Require linear history
- ✅ Include administrators

---

## Publishing a New Version

### Step-by-step Release Process

1. Merge release-preparation changes to `main`. Check that the version in `Directory.Build.props`, `npm/packages/heroparser/package.json`, package metadata, and changelog agree. Replace the `Unreleased` changelog date with the actual release date and wait for required CI checks.
2. Either **publish a GitHub Release** (`v<version>`, targeting a commit on `main`) or dispatch **Create Release** from `main` using `<Version>` from `Directory.Build.props` (for example, `3.1.0` when `<Version>3.1.0</Version>`). Both paths validate that the target commit is on `main` and matches the configured `<Version>`, build CLI binaries across 4 RIDs, run Release tests, pack NuGet packages and SBOMs, upload/attach all assets to the `v<version>` GitHub Release, and automatically trigger downstream publishing.
3. Check the automatically triggered downstream workflows (NuGet, npm, WinGet, Homebrew, and Scoop); a successful GitHub Release does not guarantee each external distribution is live (WinGet requires `WINGET_GITHUB_TOKEN` with `public_repo` + `workflow` scopes). Snap publishing (`publish-snap.yml`) is manual-only via `workflow_dispatch` once `SNAPCRAFT_TOKEN` is configured.
4. Announce the release only after the intended distribution channels have succeeded.

A `workflow_dispatch` rerun refuses to replace an existing release or tag. For manual dispatches, release notes are generated from commits and a checked-in footer; review claims against the changelog before release.

---

## Workflow Status Badges

Add to your README.md:

```markdown
[![Build and Test](https://github.com/KoalaFacts/HeroParser/actions/workflows/ci.yml/badge.svg)](https://github.com/KoalaFacts/HeroParser/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/HeroParser.svg)](https://www.nuget.org/packages/HeroParser)
```

---

## Troubleshooting

### CI Workflow Issues

**Build fails on specific OS:**
- Check matrix strategy in `ci.yml`
- Review OS-specific dependencies
- Examine test results artifact

**Tests fail intermittently:**
- Check for race conditions
- Review timeout settings
- Enable verbose logging: `--verbosity detailed`

### NuGet Publishing Issues

**Authentication failed with Trusted Publishing:**
- Verify Trusted Publishing is configured on NuGet.org
- Check repository name matches: `KoalaFacts/HeroParser`
- Verify workflow name matches: `publish-nuget.yml`
- Ensure environment name is: `production`
- Confirm package ID is reserved on NuGet.org

**Package version conflict:**
- NuGet.org doesn't allow republishing same version
- Increment version number
- Use `--skip-duplicate` flag (already configured)

**Missing symbols package:**
- Verify `SymbolPackageFormat=snupkg` in pack command
- Check build artifacts for `.snupkg` file

### Benchmark Issues

**Benchmarks timeout:**
- Increase `timeout-minutes` in workflow
- Reduce benchmark iterations
- Check for infinite loops

**Results not posted to PR:**
- Verify PR has write permissions
- Check benchmark output format
- Review GitHub Actions logs

---

## Maintenance

### Regular Tasks

**Monthly:**
- Review and update GitHub Actions versions (`@v5` → `@v6` etc.)
- Check for deprecated features
- Update .NET SDK versions as new releases come out

**Quarterly:**
- Audit dependencies for vulnerabilities
- Review and update branch protection rules
- Clean up old workflow artifacts

### Updating Workflows

When modifying workflows:

1. **Test on feature branch first**
   ```bash
   git checkout -b test-workflow-changes
   # Edit .github/workflows/*.yml
   git push origin test-workflow-changes
   # Create PR and verify workflows run correctly
   ```

2. **Use workflow dispatch for testing**
   - Manual triggers allow testing without commits
   - Useful for debugging complex workflow logic

3. **Validate YAML syntax**
   ```bash
   # Use yamllint or online validators
   yamllint .github/workflows/*.yml
   ```

---

## Additional Resources

- [GitHub Actions Documentation](https://docs.github.com/en/actions)
- [BenchmarkDotNet Guide](https://benchmarkdotnet.org/articles/guides/index.html)
- [NuGet Publishing Guide](https://learn.microsoft.com/en-us/nuget/nuget-org/publish-a-package)
- [ReportGenerator Documentation](https://reportgenerator.io/)

---

**Questions or Issues?**

Open an issue at: https://github.com/KoalaFacts/HeroParser/issues
