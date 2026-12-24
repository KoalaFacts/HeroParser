---
name: advance-heroparser
description: How the scheduled task advances HeroParser — goal, gate, work order, scope and project rules. Read with agent-harness/skills/autonomous-dev at the start of every run.
ledger: AGENTS.md#maintenance-ledger
---

# Advance HeroParser

This skill is the repo-specific half of the "HeroParser 推进计划" scheduled task; the run loop is `agent-harness/skills/autonomous-dev`. It was created from the owner's former seed `agent-harness/projects/heroparser.md`, which is retired (owner, 2026-11-25): every owner rule it held is in this file, and the scheduled task's prompt and this file are the project rules. It never relaxes the hard limits in the scheduled task's prompt.

## Goal and metric
- HeroParser: a .NET CSV / Fixed-Width / Excel / JSONL / HTB parser library with a source generator, a console engine, a CLI, a WebAssembly npm package and a browser demo.
- Goal: keep `main` ready to release. Prepare `3.1.0` (performance and fixes since `3.0.0`, plus the `heroparser mcp` command), keep all dependencies current, and keep docs always true, tidy and organised. **Preparation only: the owner starts every release.**
- MCP scope for `3.1.0` (owner, 2026-12-24): a `mcp` command in the CLI with read-only tools (inspect, validate, profile and read local tabular files) plus format conversion that writes new files. Anything beyond that scope is an owner decision.
- Headline metric: ledger items done, plus the local gate's test counts (HeroParser.Tests / Generators.Tests / Console.Tests on net10.0 and net11.0) on the merged commit.
- Real progress: a merged PR that changes working code and tests (a fix with a test that failed on `main` for the intended reason), or a ledger item delivered with its own evidence.

## Setup
- Read AGENTS.md (CLAUDE.md is a pointer to it), CHANGELOG.md, `.github/workflows/README.md`, `verify-heroparser`, and the bodies of the task's last few PRs (the run log).
- SDKs into one scratch folder, first on PATH: `dotnet-install.sh --channel 11.0` (GA since 2026-11-10) and `--channel 10.0`, then `dotnet workload install wasm-tools wasm-tools-net10` (the Wasm project targets net10.0; the solution does not build without it). Add 8.0/9.0 runtimes only when needed.
- Node 24+ and npm 12 (`npm install --prefix <scratch> npm@12`).

## Gate
In order; warnings are errors.
1. `dotnet restore HeroParser.slnx --force-evaluate`
2. `dotnet build HeroParser.slnx -c Release`
3. `dotnet format whitespace --verify-no-changes HeroParser.slnx`
4. HeroParser.Tests, HeroParser.Generators.Tests and HeroParser.Console.Tests on net10.0 and net11.0: `dotnet test --project <proj> -c Release -f <tfm>`
5. AotTests: `dotnet run` on net11.0, plus `dotnet publish -f net11.0 -r linux-x64` and run the native binary; no IL/trim warnings.
6. When `npm/` or `src/HeroParser.Wasm/` changed: Wasm publish, `npm ci --prefix npm --legacy-peer-deps`, demo build, `vue-tsc -b`, `vp fmt --check`, `node npm/tests/test-wasm.js`, and a Playwright smoke test of the demo under `/HeroParser/demo/`.
7. Docs: `node .github/scripts/check-docs.ts` and `node .github/scripts/check-doc-snippets.ts`.

## Ledger
The "Maintenance ledger" section of AGENTS.md (no separate ledger file exists; do not create one). Statuses: `todo`, `in progress (PR #n)`, `done (PR #n)`, `waiting (on what)`, `blocked (owner decision: #<issue>)` — the last only for the reserved decisions of autonomous-dev §0.1 (money, release/publish/deploy, security defaults, data deletion, breaking a published API, unclear licences, product scope); every other choice is decided in the PR with a "Decision" section. Update it in every PR. The dated run log lives in PR bodies; user-visible changes go in CHANGELOG `[Unreleased]` (Added / Changed / Fixed / Build and CI / Dependencies / Notes).

## Work order
Done and kept only as ledger history: **L1**-**L4** (.NET 11 GA readiness, docs example compile, history job retirement), the **L5** analyzer sweep, and the `v2.10.0` and `v3.0.0` releases (**R1**-**R2**). Do not reopen them; a new analyzer finding is a new `fix/` PR. C# examples in README.md and docs/*.md must keep compiling; never delete an example to pass.

- **R3** `3.1.0` preparation, in this order, one PR at a time: the `heroparser mcp` command within the scope above (tests first, documented in `docs/cli.md`, exercised for real as `verify-heroparser` describes), then the release PR (version, release notes, docs). Both are being done in sessions the owner started, so a scheduled run does not begin either one or open a competing PR; it works on L6 or L7 unless the owner hands R3 over. The release notes must state which .NET SDKs were tested with `[GenerateBinder]` (10.0.403 and 11.0.100 work, 10.0.116 does not). CI on `main` must be fully green before the release, with every macOS job actually run rather than cancelled. The owner starts Create Release; afterwards check that the published packages install.
- **L6** Dependency upkeep between PRs: `dotnet list HeroParser.slnx package --outdated` (also `--include-prerelease`) and `npm outdated --workspaces --include-workspace-root` in `npm/`. Port breaking majors in `deps/` PRs preserving behaviour; shipped packages' runtime dependencies stay stable. The versions held back, each with its reason, are in the ledger's L6 row; check the reason still holds before raising one.
- **L7** Docs accuracy audit (README.md, docs/*.md, the npm package README, browser demo text, AGENTS.md, `.github/workflows/README.md` against the code), one area per PR. The demo must keep working under `/HeroParser/demo/`.
- When the list is exhausted: the most valuable correctness, safety or ease-of-use gap, with the reason in the PR.

## Authority
- Branch prefixes `feat/`, `perf/`, `deps/`, `fix/`, `docs/`, and `release/` for the release PR only; squash merge pinned to the head SHA.
- One open PR at a time (owner, 2026-12-22): open the next only after the previous one is merged or closed.
- First line of every PR body: "Opened by the HeroParser scheduled task."
- Also allowed: green Dependabot patch/minor PRs with no findings, merged between PRs, unless the ledger holds that version back.
- Merging: the main ruleset reports `current_user_can_bypass: always` for the task's token (ledger M1); merge when every merge condition holds. Every other open PR and stray branch (owner, Codex, Dependabot, other sessions) is handled only through the open-PR triage (autonomous-dev §3 step 0, the owner's standing instruction in the scheduled task): merge when ready, continue on its own branch when unfinished, close a PR when superseded; delete only the head branches of merged or closed PRs; never overwrite others' commits, and leave anything pushed by someone else in the last 90 minutes.
- Merging `main` deploys the browser demo (GitHub Pages); nothing else.

## Project rules
- **No release:** never dispatch or re-run Create Release or any Publish workflow (NuGet, WinGet, Homebrew, Scoop, Snap); never publish the npm package. Change `<Version>` in Directory.Build.props and run `npm run sync-version` only in the release PR of R3, never anywhere else.
- Codex reviews only when a PR is opened and the account is at its usage limit; do not wait for a new Codex review after a push. When Codex has not reviewed or reports it cannot, an independent review agent reviews the diff. No open blocking/high/security finding; every thread (including the owner's account) fixed or answered.
- Never claim performance without AGENTS.md's same-runner A/B.

## Docs scope
- AGENTS.md is the source of agent guidance; CLAUDE.md is a pointer that imports it, enforced by `check-docs.ts`. `.agents/skills/` and `.claude/skills/` are identical copies, also enforced.
- `docs/perf/` notes are benchmark evidence and stay where they are (at most a one-line status note at the top); superseded non-evidence notes are folded into their owning page and deleted; no archive folder.
- `3.0.0` is the latest release; unreleased changes go under CHANGELOG `[Unreleased]` without naming a future version (the release PR renames the section).

## Report extras
- `3.1.0` status: what is merged, what is left before the release PR.
- The SDK CI used, dependency changes and what is held back.
