# Multi-Agent Dev Team

An AI-powered software engineering team built in **C# .NET 10**, orchestrated via the **Anthropic Claude API**. Submit a plain-English requirement and receive a complete software package — requirements, architecture, source code, tests, security report, deployment config, and documentation — all produced by a team of specialised AI agents. The generated code is compiled and its tests run in a Docker sandbox, and real compiler and test failures go back to the agents to fix.

---

## Table of Contents

- [Purpose](#purpose)
- [Architecture](#architecture)
- [Agent Roles](#agent-roles)
- [Requirement Tracking](#requirement-tracking)
- [Build & Test Check](#build--test-check)
- [Project Output](#project-output)
- [Orchestration Patterns](#orchestration-patterns)
- [Prerequisites](#prerequisites)
- [Configuration](#configuration)
- [How to Run](#how-to-run)
  - [Local (dotnet run)](#option-1--local-dotnet-run)
  - [Docker](#option-2--docker)
  - [Kubernetes](#option-3--kubernetes-docker-desktop)
- [Debugging](#debugging)
  - [Local debugging (F5, no Docker)](#local-debugging-f5-no-docker)
  - [Visual Studio 2022](#visual-studio-2022)
  - [VS Code](#vs-code)
- [API Reference](#api-reference)
- [Running Tests](#running-tests)
- [Project Structure](#project-structure)
- [Limitations & Guardrails](#limitations--guardrails)

---

## Purpose

This project demonstrates a **multi-agent system** where each AI agent owns one phase of the Software Development Lifecycle (SDLC). A central **Orchestrator** coordinates the agents, passes artifacts between them, and enforces quality gates (review feedback loops, test pass gates).

The Anthropic Claude API natively supports multi-agent orchestration via the tool-use pattern. A central Orchestrator delegates tasks to specialised subagents, each scoped to one engineering discipline. Claude's large context window allows agents to share rich context without losing track across phases.

**Use cases:**
- Rapidly prototype a working codebase from a plain English description
- Learn how multi-agent orchestration patterns work in practice
- Explore how feedback loops and parallel agent execution are implemented

---

## Architecture

```
USER (HTTP POST /api/run)
         │
         ▼
┌────────────────────────────────────────────────────────────────┐
│                      ORCHESTRATOR API                          │
│                   (ASP.NET Core Minimal API)                   │
│                                                                │
│  Phase 1: PM Agent ──────────────────► requirements.md         │
│                │                                               │
│  Phase 2: Architect Agent ───────────► architecture.md         │
│                │                                               │
│  Phase 3: ┌───────────────────────────────────────┐            │
│           │      FEEDBACK LOOP (max 3 rounds)     │            │
│           │  Developer Agent ──► source code      │            │
│           │        ▲                  │           │            │
│           │        │            Reviewer Agent    │            │
│           │   REJECTED                │           │            │
│           │        └──── NO ──── APPROVED?        │            │
│           └─────────────────── YES ──┘            │            │
│                │                                               │
│  Phase 4: ┌───────────┬─────────────┐  (parallel)              │
│           QA Agent  Security Agent                             │
│           └───────────┴─────────────┘                          │
│                │                                               │
│  Phase 4b: Build check (Docker) ─────► build-report.md         │
│           dotnet build + dotnet test; on failure the real      │
│           errors go back to Developer (+ QA), max 2 rounds;    │
│           checked again if DevOps changes build files          │
│                │                                               │
│  Phase 5: DevOps Agent ──────────────► Dockerfile + CI/CD      │
│                │                                               │
│  Phase 6: Docs Agent ────────────────► README + API docs       │
│                │                                               │
│  Phase 7: Verifier Agent ────────────► per-requirement verdict │
│                │                                               │
│           RESPONSE → artifacts + requirement checklist         │
└────────────────────────────────────────────────────────────────┘
```

### Communication Model

```
Agents NEVER talk to each other directly.

Agent A ──X──► Agent B            ← Does NOT happen

Agent A ──► Orchestrator ──► Agent B   ← How it works

Shared Artifact Store (in-memory per request session):
  requirements   ← written by PM Agent
  architecture   ← written by Architect Agent
  source_code    ← written by Developer Agent
  review_notes   ← written by Reviewer Agent
  test_results   ← written by QA Agent
  security_report← written by Security Agent
  build_report   ← written by the Build Check (not an agent)
  deployment     ← written by DevOps Agent
  documentation  ← written by Docs Agent
  verification   ← written by Verifier Agent
```

---

## Agent Roles

| Agent | Phase | Output | Key Behaviour |
|---|---|---|---|
| **Product Manager** | 1 | Requirements doc | Extracts user stories, acceptance criteria, NFRs |
| **Architect** | 2 | Architecture ADR | Tech stack, API schema, DB schema, component diagram |
| **Developer** | 3 | Source code | Writes complete C# .NET 10 implementation |
| **Reviewer** | 3 (loop) | Review notes | Approves or rejects with specific issues; triggers retry |
| **QA Engineer** | 4 (parallel) | Test suite | xUnit unit + integration tests targeting 80%+ coverage |
| **Security Engineer** | 4 (parallel) | Security report | OWASP Top 10 audit, CVE scan, secrets detection |
| **DevOps Engineer** | 5 | Deployment config | Dockerfile, docker-compose, K8s manifests, GitHub Actions |
| **Technical Writer** | 6 | Documentation | README, API reference, architecture doc |
| **Acceptance Verifier** | 7 | Verification report | Checks every requirement against the original request and the artifacts |

---

## Requirement Tracking

Every run checks that each instruction in the request was actually carried out, instead of trusting a single approve/reject verdict.

1. **Checklist.** The PM ends the requirements with a `requirements-checklist` JSON block: one entry per requirement with an id (`FR-1`, `NFR-1`), text, acceptance criterion and kind:
   - `code`: built into the source or config files
   - `test`: needs a test
   - `action`: done outside the generated files, such as writing to a folder, running the app or deploying
   If the request names no platform, the PM adds the team default (C# on .NET 10) as a requirement.
2. **Coverage claims.** Developer, QA, DevOps and Docs end their output with a `## Requirement Coverage` section that maps each id to the file or test that satisfies it, or `N/A` with a reason.
3. **Coverage gate.** If the Developer leaves a `code` requirement unclaimed, the orchestrator sends it straight back with the missing items, before paying for a review. This uses the same retry budget as review rejections.
4. **Verifier.** The Acceptance Verifier (Sonnet) reads the original request word for word, the checklist, the claims, the artifacts and the [build check](#build--test-check) results. It marks each requirement `passed`, `failed` or `manual`, and adds a `MISSED-n` entry for any instruction the checklist dropped. Real build results outrank its reading of the code: a failing test fails the requirement it checks, and a coverage target is judged by the measured coverage.
5. **Build results.** The orchestrator applies the build check itself too, whatever the Verifier says (manual verdicts included): if the project doesn't build, every `code` and `test` requirement is failed, and if no test ran (none found, or all skipped), every `test` requirement is.
6. **Result.** The run log ends with one line per requirement, and the response and saved session carry `requirements` plus `requirementsMet`. Both UIs show the results as a table.

| Status | Meaning |
|---|---|
| ✅ Passed | Claimed by an agent and confirmed by the Verifier |
| ❌ Failed | No agent claimed it, or the Verifier found it missing or wrong |
| 🖐️ Manual | An `action`: generated files can't prove it happened, so you perform and confirm it. Creating the project in the requested folder is the exception: it passes once the files are written (see [Project Output](#project-output)) |
| ❔ Unverified | Claimed, but the Verifier was skipped |

A run with failed requirements still returns `success: true`, because the artifacts were produced; check `requirementsMet` (`false` if any requirement failed, `null` if none were tracked).

---

## Build & Test Check

Reading the code isn't proof that it works, so after QA and Security the orchestrator compiles the generated project and runs its tests for real, in throwaway Docker containers. No agent is involved: it's `dotnet build` and `dotnet test`.

1. **Screen.** Project files with custom MSBuild logic (`<Target>`, `<Exec>`, `<UsingTask>`, `<Import>`, `InitialTargets`, `*.targets`, `*.rsp`) or their own NuGet sources (`NuGet.Config`, `RestoreSources`, ...) aren't built: restore evaluates them while the network is on. Nor are projects that set `NuGetPackageRoot`, `NuGetPackageFolders` or `ExcludeRestorePackageImports`, which would move the restore imports of step 3, or the SDK's import hooks (`DirectoryBuildPropsPath`/`DirectoryBuildTargetsPath`, `CustomBefore*`/`CustomAfter*`, `BaseIntermediateOutputPath`, `MSBuildProjectExtensionsPath`, extension paths, `ImportByWildcard*`, `LanguageTargets`, and any property named `*Targets`, `*Props`, `*TargetsPath` or `*PropsPath`, such as `CodeAnalysisTargets`), which would point imports elsewhere; that name an SDK other than the usual `Microsoft.NET.Sdk` family (`Sdk="..."`, `<Sdk>`, or `msbuild-sdks` in `global.json`, read as parsed JSON), since restore would download and run it; that reference anything but a plain `.csproj` path (restore evaluates every referenced project, whatever it's called); or that aren't valid XML. The SDK and reference checks read the parsed XML, so attribute order, quoting and entities can't hide either. `*.user` files, which MSBuild imports like `.targets`, are refused too. Every staged file that is an MSBuild project (XML with a `<Project>` root, read from the bytes as written, byte-order mark included, with a DTD skipped as MSBuild skips it), whatever its extension, is screened the same way as a `.csproj`, so a hook the list above misses can still only reach screened files. The check reports `Skipped` with the file and the reason. Plain SDK-style projects, the kind the agents write, pass. The screen is a list of known constructs, not proof that a project is harmless; the limits in steps 3 and 4 are what contain it.
2. **Stage.** Every `### File:` block from the Developer and QA goes into a work folder: `%TEMP%\madt-build-<session>-<attempt>-<guid>-<random>` (`$TMPDIR` on Linux/macOS) when the service runs on the host, created straight in the temp folder by the OS, exclusively and under a name nobody can predict (`Directory.CreateTempSubdirectory`, mkdtemp on Linux/macOS), never in a shared parent another user could create first; under a configured root a folder already at that path is refused, `C:\Temp\.madt-build\...` in Docker or Kubernetes. The folder has `src/` (the project, writable), `check/` (the scripts and a generated `BuildCheck.slnx` listing **every** `.csproj`, read-only) `build-out/` (the build log) and `out/` (the test run's log and reports), plus `restore/` and `restore-out/` for step 3. On a Linux or macOS host, the writable folders are opened to every user and `check/` is made readable by every user before a container starts, whatever the service's umask, because the container's root has no capabilities and can't otherwise use folders owned by the service's user; the work folder above them is created owner-only before anything is written into it, so other host users can't reach them at any point. A `BuildCheck:WorkRoot` you set, and `C:\Temp\.madt-build` in Docker/Kubernetes, are used as they are, so they should be folders only the service's user can change. A solution the agents wrote is ignored, so a test project left out of it is still built and run.
3. **Restore** in a container from `mcr.microsoft.com/dotnet/sdk:10.0`, with network access for NuGet. NuGet is given one package source (`--source`, `BuildCheck:PackageSource`, nuget.org by default) in place of any the project names, and packages go into a Docker volume of this check's own (`madt-build-pkgs-<guid>`), never shared with another check and removed afterwards (best effort; see Notes). Packages are downloaded again for every check. Restore works on its own copy of the project (`restore/`, log in `restore-out/`) and never sees `src/` or `out/`, so it can't change the source files that are built or leave test reports behind. What a `--no-restore` build needs from each project's `obj/` is then copied into `src/`: `project.assets.json` and that project's `<name>.csproj.nuget.g.props`/`.targets` imports (no other names, so at most three files per project), as plain files within the per-file and total size limits, never through a link. They came from a container with network access, so each must look exactly like what NuGet writes, or the check is `Skipped` and nothing is copied. Each `.props`/`.targets` is first streamed to count its XML nodes, within the same limit as test reports (step 5), before it's loaded; `project.assets.json` is checked as JSON. The imports may hold only NuGet's own properties, with `NuGetPackageRoot`, `NuGetPackageFolders`, `SourceRoot` and `Pkg*` package paths pinned to the container's package folder (`/root/.nuget/packages/`), and imports of `$(NuGetPackageRoot)` plus a relative path (no `..` segment, and no `%`, since MSBuild would unescape `%2E%2E` to `..`); no property functions (static, instance or registry), indexers or item transforms (every `$(` must be a bare `$(Name)`), checked on the decoded values. Each `.props` file must set `NuGetPackageRoot` before any import, under no condition but NuGet's own two, and a `.targets` file is copied only with its `.props`; since the project files can't set the root (step 1), every import resolves inside the package folder. The assets file must name only that package folder; every library needs a path inside it (or, for a project reference, a `.csproj` inside the project) and, for a package, a hash that is a base64 SHA-512; and every other path in it (outside `logs`), top-level names included, whatever its key, must be relative without `..` or a leading backslash, a package source URL, or under `/src/`, `/root/.nuget/` or `/usr/share/dotnet/`. This doesn't make restore harmless: the packages it downloaded, and the build logic they ship, are still used by step 4, and the pinned source is what bounds them.
4. **Build, then test**, each in its own container with **no network** and the check's packages mounted **read-only**: `dotnet build --no-restore` in one, then, only if it succeeded, `dotnet test --no-build --logger trx --collect:"XPlat Code Coverage"` in the next. Separate containers mean whether the build succeeded is the build container's own exit code, which nothing the project runs later can fake. All three containers run with `--cap-drop ALL`, `no-new-privileges`, 2 CPUs, 2 GB of memory, a process limit and a 10-minute timeout, so generated code never runs on your machine. A cancelled run removes its container (best effort: a failed `docker rm -f` is logged, as for the package volume).
5. **Read the results.** Each container writes to its own output folder (`restore-out/`, `build-out/`, `out/`), and only the test container's is read for test results and coverage, so reports left by code run during restore or the build are never counted. Whether the build and `dotnet test` succeeded comes from each container's exit code, set by its read-only script, so generated code can't turn a failure into a pass by rewriting files. The details: compiler errors (`file(line,col): error CSxxxx`) from `build-out/`, then from `out/` TRX test results (counts, and the failing tests with their messages) and Cobertura coverage, merged line by line across test projects (by each file's full path, source root and filename joined) (measured when the test project references `coverlet.collector`). The tests could in principle alter those reports, so the counts are checked to add up, as the TRX logger writes them: every TRX report must have a `TestRun` root with one `ResultSummary` (the only one anywhere in the file) holding its only counters, with `total`, `executed` and outcome counts that are valid numbers; skipped tests are `total` minus `executed`; every executed test must have exactly one outcome (passed, failed or another failing outcome), and every listed result one of the TRX outcomes; the summary's outcome must be exactly `Completed` when nothing failed and exactly `Failed` otherwise; and the report may not list any outcome (passed, warning, failed, timeout, ...) more often than its own counter for that outcome counts it, nor more skipped tests than it counts. A TRX file that is missing them, contradicts itself, or can't be read at all (broken, oversized, empty, past the limits) fails the run, and none of its counts, test names or coverage are reported, so it can't stand in for tests that ran; so does a folder under `out/tests` that can't be listed or lies deeper than the search goes, since it may hold a report. (Coverage copies in coverlet's `In` folders are skipped as duplicates; a TRX is read wherever it is.) Reports and logs are read within size, count, depth, XML node and nesting-depth (checked while streaming, before a report is loaded) and line limits, never through links (a link anywhere under `out/tests`, or `out/tests` itself a link or a file, counts as an unreadable report, so the run fails), and only when they are non-empty plain files, so a named pipe left in `out/` can't stall the orchestrator. A coverage report that can't be read is left out.
6. **Fix.** On failure, the Developer gets the real errors and failing tests and rewrites the code; when tests are involved (a failing test or a compile error in a test file), QA then updates the tests. Then the project is checked again, up to `MaxFixAttempts` rounds (default 2). After the last round the pipeline carries on with the last version. If a revised version can't be checked (for example the Developer dropped the `.csproj`), the earlier failure stands.
7. **Re-check after DevOps.** DevOps runs after the check. If its files change anything (any file except ones named `Dockerfile` or `.dockerignore`, and `.yml`, `.yaml` and `.md` files under `.github/`, matched in any casing; a project or source file there still counts, and so does renaming a file by case alone), the final file set is checked once more, without a fix round, so the reported result is for the project that's delivered. The excluded files are assumed not to change what the build and tests do: a test that reads the `Dockerfile` itself, say, would not be re-run when only DevOps changed it. If that re-check can't run, an earlier failure stands, but an earlier pass doesn't: the result is `Skipped`, with a note that an earlier version passed. The re-check follows a check that ran; if the first check was skipped (no Docker, custom build logic, or no `.csproj` yet), DevOps's files don't start one, and the result stays `Skipped`.
8. **Report.** The run log gets one line per check, such as `🔨 Build check (attempt 1): build ✅ · tests 12/12 passed · coverage 84.2%`. The `BuildReport` artifact (`artifacts/build-report.md`) has the details of the result that stands (the first 25 errors and failing tests, names and messages cut to 300 characters), the number of checks run, and one summary line per check, a skipped result included. The response and saved session carry that result as `buildCheck`: normally the last check, or the earlier failure when a later check couldn't run (its `reason` says so). The Verifier gets the report.

How it reaches the requirement results: if the project doesn't build, the orchestrator fails every `code` and `test` requirement itself, and if no test ran (none found, or all skipped), every `test` requirement. Which requirement a failing test belongs to is judged by the Verifier.

| Outcome | Meaning |
|---|---|
| `Passed` | Builds, and every test that ran passed. When QA wrote a test project, at least one test must have run, also in a later fix round or re-check whose files no longer have it |
| `BuildFailed` | Restore or compile failed (or timed out, or ran out of memory), so no tests ran |
| `TestsFailed` | Builds, but tests failed, crashed or timed out, or QA's tests were never run (none found, all skipped, or the test container didn't start) |
| `Skipped` | Didn't run: turned off, no `.csproj` in the output, two `.csproj` files in one folder (they'd share one `obj/project.assets.json`), custom MSBuild logic (step 1), or Docker isn't available. The run carries on, and the Verifier is told the code wasn't compiled |

With `skipAgents: ["build"]` there's no check at all: `buildCheck` is `null` and there's no Build Report.

Notes:
- **Docker is needed:** Docker Desktop running for local runs. Docker Compose and Kubernetes mount the host's Docker socket into the orchestrator, which starts the build containers beside itself (see [Docker](#option-2--docker)). The first check pulls the SDK image (about 1.3 GB on disk), which can take a few minutes.
- **Cost:** a check takes about 30 s to a few minutes; each fix round is one more Developer call (Opus), plus a QA call when tests are involved. `MaxFixAttempts` is the most a run can use: a request's `maxBuildFixAttempts` can lower it (`0` only reports) but not raise it.
- **Not re-run after a fix round:** the Reviewer and the Security agent saw the version before the fix.
- **Restore has network access.** It's the one step that does. `PackageSource` is the NuGet source restore uses, not a network allowlist: the container itself can reach the network, and the step 1 screen only catches known MSBuild constructs.
- **No disk quota.** The containers have CPU, memory, process and time limits, but nothing caps how much they write to the work folder or the package volume. Removing the package volume is attempted after every check (a failure is logged), and the work folder is deleted unless `KeepWorkFolders` is on.

| Setting | Default | Purpose |
|---|---|---|
| `BuildCheck:Enabled` | `true` | Turn the check off |
| `BuildCheck:MaxFixAttempts` | `2` | Fix rounds after a failed check, and the most a request may ask for; `0` only reports |
| `BuildCheck:Image` | `mcr.microsoft.com/dotnet/sdk:10.0` | SDK image the project is built in |
| `BuildCheck:TimeoutSeconds` | `600` | Limit for each container (restore, build, test) |
| `BuildCheck:PullTimeoutSeconds` | `1200` | Limit for pulling the image the first time |
| `BuildCheck:Cpus` / `BuildCheck:Memory` | `2` / `2g` | Container limits |
| `BuildCheck:PackageSource` | `https://api.nuget.org/v3/index.json` | The NuGet source restore uses, in place of the project's (not a network allowlist) |
| `BuildCheck:DockerPath` | `docker` | The docker CLI |
| `BuildCheck:WorkRoot` | empty | Where checks are staged, as a host path (a folder only the service's user can change); empty uses the defaults above |
| `BuildCheck:DaemonDrivesPath` | `/run/desktop/mnt/host` | Where the Docker daemon sees the host's drives (used in containers) |
| `BuildCheck:KeepWorkFolders` | `false` | Keep each staged copy, with its logs and reports in `restore-out/`, `build-out/` and `out/`, for debugging |

---

## Project Output

After the Docs phase the orchestrator writes the generated project to disk, so you get a codebase you can open, build and run, not just text.

- **Where:** the first Windows folder path in the request, such as `D:\Temp\MyApp` (quote it if it contains spaces). If the request names none, a new folder under `ProjectOutput:DefaultRoot` (`C:\Temp` by default), named after the request plus the session id, such as `C:\Temp\todo-rest-api-authentication-1a2b3c4d`.
- **What:** every `### File: path` block from the Developer, QA and DevOps output, at its relative path (a later agent wins if two write the same file). The `artifacts/` folder is reserved for the artifact files below.
- **Artifacts:** after the Verifier, every artifact is saved as its own Markdown file in `artifacts/`: `requirements.md`, `architecture.md`, `source-code.md`, `review-notes.md`, `test-results.md`, `security-report.md`, `build-report.md`, `deployment-config.md`, `documentation.md` and `verification-report.md` (empty ones are skipped). They go inside the project folder, so they are saved only when the run wrote project files: a run whose output has no `### File:` blocks, or with `ProjectOutput:Enabled` off, writes no folder and no artifacts.
- **Artifacts page:** `artifacts/index.html` lists the artifacts as collapsed sections. Expanding one renders its `.md` file, collapsing it closes it, and *Expand all* / *Collapse all* toggle them together. Open it straight from disk in Edge; it works offline. A page opened from disk can't read other files, so it carries a copy of each `.md` file made when they were written. Served over http (for example `npx serve artifacts`), it reads the `.md` files themselves. Artifact text is always shown as text, never run as HTML.
- **Never overwrites:** if the folder already has files, the project goes into a new subfolder inside it, and every file is created new, so an existing one is never replaced. File paths that are absolute or use `..` are skipped, and a requested folder that uses `..` is refused.
- **Result:** the run log shows `📁 Wrote N files to <folder>`, and a requirement to create the project in the requested folder passes with that as evidence, provided the Verifier (which is told what was written) passed it and it asks for nothing more. Building, running, opening or deleting stay manual steps.

| Setting | Default | Purpose |
|---|---|---|
| `ProjectOutput:Enabled` | `true` | Turn writing off entirely |
| `ProjectOutput:DefaultRoot` | `C:\Temp` | Parent folder when the request names no location |
| `ProjectOutput:HostDrivesPath` | empty | Set in containers to where the host's drives are mounted |

Docker and Kubernetes reach your Windows drives through Docker Desktop's `/run/desktop/mnt/host`, mounted at `/host` (`HostDrivesPath=/host`), so `D:\Temp\MyApp` is written to `/host/d/Temp/MyApp`. This needs Docker Desktop on Windows.

---

## Orchestration Patterns

### Pattern 1 — Sequential Pipeline
Each agent completes before the next starts. Output of agent N becomes the input of agent N+1.

```
PM → Architect → Developer → Reviewer → QA → DevOps → Security → Docs
```

Best for: greenfield projects with well-defined requirements.

---

### Pattern 2 — Parallel Execution
Agents that don't depend on each other run concurrently (QA and Security in Phase 4).

```
Developer ──► Reviewer ──► [APPROVED]
                                │
                    ┌───────────┴───────────┐
                 QA Agent           Security Agent   ← run in parallel
                    └───────────┬───────────┘
              Build check → DevOps → Docs → Verifier
```

Best for: large tasks where time efficiency matters.

---

### Pattern 3 — Feedback Loop
The Reviewer can reject code and send it back to the Developer, up to `MaxReviewLoops` times.

```
Developer ──► Reviewer ──► [APPROVED] ──► QA
                  │
             [REJECTED]
                  │
            Developer (revision)
```

Best for: production-grade output with strict quality gates. This is the default behaviour in this project.

---

### Pattern 4 — Execution Feedback Loop
The [build check](#build--test-check) compiles the code and runs the tests; real failures go back to the Developer (and QA when tests are involved), up to `MaxFixAttempts` times.

```
QA + Security ──► Build & test (Docker) ──► [PASSED] ──► DevOps
                         │
                     [FAILED]
                         │
          Developer fix (+ QA fix) ──► Build & test again
```

Best for: catching what a reviewer can't see by reading: compile errors, wrong test expectations, runtime failures.

---

## Prerequisites

| Tool | Version | Purpose |
|---|---|---|
| .NET SDK | 10.0+ | Build and run |
| Docker Desktop | Latest | Docker + Kubernetes, and the [build check](#build--test-check) |
| kubectl | Any | Kubernetes CLI |
| Anthropic API Key | — | Claude API access |

Enable Kubernetes in Docker Desktop:
```
Docker Desktop → Settings → Kubernetes → Enable Kubernetes → Apply & Restart
```

---

## Configuration

All configuration is via environment variables or `appsettings.json`.

| Variable | Required | Description |
|---|---|---|
| `ANTHROPIC_API_KEY` | **Yes** | Your Anthropic API key |
| `AgentConfiguration__MaxReviewLoops` | No | Max Developer→Reviewer cycles (default: `3`) |
| `AgentConfiguration__TimeoutSeconds` | No | Timeout for each Anthropic API call, in seconds (default: `1800`; responses are streamed and can be long) |
| `AgentConfiguration__MaxRetries` | No | SDK retries on 429 / 5xx, honouring `retry-after` (default: `4`) |
| `AgentConfiguration__Agents__{Agent}__Model` | No | Override one agent's model, e.g. `AgentConfiguration__Agents__Docs__Model=claude-sonnet-5-5` |
| `AgentConfiguration__Agents__{Agent}__Effort` | No | Override one agent's effort: `low`, `medium`, `high`, `xhigh` or `max` |
| `AgentConfiguration__Agents__{Agent}__MaxTokens` | No | Override one agent's output budget (thinking included) |
| `AgentConfiguration__Agents__{Agent}__CacheContext` | No | Mark the agent's context for prompt caching (`true`/`false`) |
| `AgentConfiguration__BuildCheck__Enabled` | No | Compile and test the generated project in Docker (default: `true`); all `BuildCheck` settings are in [Build & Test Check](#build--test-check) |
| `AgentConfiguration__BuildCheck__MaxFixAttempts` | No | Fix rounds after a failed build check (default: `2`) |

`{Agent}` is one of `PM`, `Architect`, `Developer`, `Reviewer`, `QA`, `Security`, `DevOps`, `Docs`, `Verifier`.

### Models per agent

Each agent runs on the cheapest model that does its job well. Opus is kept for the steps whose mistakes cost a whole review loop.

| Agent | Model | Effort | Max tokens | Why |
|---|---|---|---|---|
| PM | `claude-sonnet-5-5` | medium | 16,000 | Requirements extraction is structured analysis |
| Architect | `claude-opus-5-5` | high | 32,000 | Design decisions shape every later agent |
| Developer | `claude-opus-5-5` | high | 64,000 | Code quality decides how many review loops a run pays for; context is prompt-cached across loops |
| Reviewer | `claude-opus-5-5` | high | 32,000 | The quality gate: a missed bug or a false rejection both cost a loop |
| QA | `claude-sonnet-5-5` | medium | 64,000 | High-volume test writing against existing code |
| Security | `claude-sonnet-5-5` | medium | 32,000 | Checklist-driven audit of reviewed code |
| DevOps | `claude-sonnet-5-5` | low | 32,000 | Dockerfiles and CI workflows are well-trodden templates |
| Docs | `claude-haiku-5-5` | medium | 32,000 | Summarising finished artifacts needs little reasoning |
| Verifier | `claude-sonnet-5-5` | medium | 16,000 | Careful reading against a checklist, not design work; a separate agent so nobody grades their own work |

### Cost controls

- **Usage and cost per run:** every agent call logs its input, output and cache tokens with an estimated cost; the run log ends with `💰 Estimated API cost: ...`, and the totals are saved with the session (`usage`, `estimatedCostUsd`). Prices live in `ModelPricing` and are list prices, so treat the figure as an estimate.
- **Output sized to the request:** every agent is told to scale its output to the request, so a small app gets a few tests and one README instead of an enterprise-sized package.
- **Prompt caching:** the Developer's context (requirements + architecture) is cached, so review-loop re-runs read it at a fraction of the input price. Other agents run once per pipeline, where a cache write (1.25× input) would cost more than it saves.
- **Smaller context:** DevOps receives the list of test files rather than their full source.
- **Refusals:** requests use server-side fallback, so a request one model declines for policy reasons can be completed by a fallback model. If no model completes it, the API returns `422` with title "Model declined the request".

---

## How to Run

### API key setup

The Anthropic API key is never committed. Each person uses their own key, and runs are billed to their own Anthropic account. The deploy scripts find it automatically, in this order:

| # | Source | Typical use |
|---|---|---|
| 1 | `-ApiKey` parameter | One-off override (the script warns that it ends up in your shell history) |
| 2 | `$env:ANTHROPIC_API_KEY` | CI pipelines, or a key set for the current shell |
| 3 | `src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.json` | Your local key, set up once (gitignored) |
| 4 | A masked prompt | Interactive terminals when nothing above is set; offers to save the key to the file in step 3 |

The key is never printed: the script only reports where it came from, e.g. `API key: from appsettings.secrets.json (sk-ant-... (108 chars))`.

**First time after cloning**, pick one:
```powershell
# Option A: a local secrets file (recommended; the scripts then find it every time)
Copy-Item src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.example.json `
          src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.json
# ...then replace REPLACE_WITH_YOUR_ANTHROPIC_API_KEY in the copy with your key

# Option B: just run a deploy script and paste the key when prompted
.\scripts\deploy-docker.ps1
```

**GitHub Actions / CI:** store the key as a repository secret and expose it as `ANTHROPIC_API_KEY` in the job's `env`. The scripts never prompt in a non-interactive run; they fail with a message listing the options above.

**Kubernetes:** `deploy-k8s.ps1` creates the `agent-secrets` Secret from your key (piped to `kubectl` on stdin, so the key never appears on a command line) and restarts the pods so a changed key takes effect. If no key is found but the Secret already exists in the cluster, it is reused.

**React UI packages:** `node_modules` isn't committed. `deploy-local.ps1` runs `npm ci` on first use, and the UI Docker image installs its own packages.

**Every deploy script checks its result** and exits 1 when one of the checks below fails. The Docker and Kubernetes scripts end with `scripts/Assert-Healthy.ps1`, which needs HTTP 200 *and* the expected content (the API's `"status":"healthy"` JSON, the UI's page title), since the UI answers 200 for any path:

| Script | Checks | On failure |
|---|---|---|
| `deploy-local.ps1` | Port 5000 is free first; the API it started answers `/health`; `npm run dev` exits 0 (the UI dev server itself isn't health-checked, and Vite may pick another port if 3000 is taken) | Stops the orchestrator, exits 1 |
| `deploy-docker.ps1` | Image builds; API `localhost:5000/health` and UI `localhost:3000` | Exits 1 |
| `deploy-k8s.ps1` | Current context is `docker-desktop` (`-Down` included), and every kubectl call is pinned to it; each apply and the restart succeed; both rollouts finish; API and UI through the ingress (Host headers, so no hosts-file entries needed) | Exits 1 |

### Option 1 — Local (dotnet run)

```powershell
# From the project root
.\scripts\deploy-local.ps1

# Skip tests for faster startup
.\scripts\deploy-local.ps1 -SkipTests
```

Access:
- Swagger UI: http://localhost:5000
- Health: http://localhost:5000/health

---

### Option 2 — Docker

```powershell
# Build images and start containers
.\scripts\deploy-docker.ps1

# Stop and remove containers
.\scripts\deploy-docker.ps1 -Down
```

Or using docker compose directly: copy `docker/.env.example` to `docker/.env` (gitignored), add your key, then:
```powershell
docker compose -f docker/docker-compose.yml up -d
```

Access:
- UI: http://localhost:3000
- Swagger UI: http://localhost:5000
- Logs: `docker logs -f orchestrator`

Saved sessions live in the `docker_sessions` volume, so they survive rebuilds and `-Down`. To delete them: `docker volume rm docker_sessions`.

For the [build check](#build--test-check), `docker-compose.yml` mounts the host's Docker socket (`/var/run/docker.sock`) and adds the container user to group `0`, which owns the socket. The orchestrator image includes the docker CLI and starts the build containers on the host's Docker, beside itself. That's root-level access to the Docker Desktop VM, acceptable for a local tool. To opt out, remove the mount and `group_add` and set `AgentConfiguration__BuildCheck__Enabled=false`.

---

### Option 3 — Kubernetes (Docker Desktop)

```powershell
# Full deploy (builds image + deploys to K8s)
.\scripts\deploy-k8s.ps1

# Skip image rebuild (use existing image)
.\scripts\deploy-k8s.ps1 -SkipBuild

# Tear everything down
.\scripts\deploy-k8s.ps1 -Down
```

Saved sessions live in the `sessions` PersistentVolumeClaim (`k8s/pvc.yaml`), so they survive pod restarts and redeploys. `-Down` deletes the namespace and the sessions with it.

For the [build check](#build--test-check), `k8s/deployment.yaml` mounts the node's Docker socket (`hostPath: /var/run/docker.sock`) and adds group `0` to the pod (`supplementalGroups`). On Docker Desktop that's the same Docker engine that runs the cluster, so the build containers start beside the pod and see the work folder through `/run/desktop/mnt/host`. This needs Docker Desktop's Kubernetes with the Docker engine as the node. To opt out, remove the `docker-sock` volume and mount and set `AgentConfiguration__BuildCheck__Enabled` to `"false"` in `k8s/configmap.yaml`.

Access, through Docker Desktop's ingress-nginx controller (`k8s/ingress.yaml`):
- UI: http://app.multiagentdevteam.local
- Swagger UI: http://api.multiagentdevteam.local
- Health: http://api.multiagentdevteam.local/health

The hostnames need two lines in `C:\Windows\System32\drivers\etc\hosts` (edit as Administrator), and the ingress-nginx controller installed in the cluster:
```
127.0.0.1   app.multiagentdevteam.local
127.0.0.1   api.multiagentdevteam.local
```
The NodePorts keep working without them: UI http://localhost:30000, Swagger http://localhost:30080.

Useful kubectl commands:
```bash
# Watch pods start up
kubectl get pods -n multi-agent-dev-team -w

# View logs
kubectl logs -f deployment/orchestrator -n multi-agent-dev-team

# Scale replicas
kubectl scale deployment/orchestrator --replicas=2 -n multi-agent-dev-team
```

---

## Debugging

### Local debugging (F5, no Docker)

The quickest way to debug is to run the code straight from Visual Studio. The local debug ports differ from Docker's, so the Docker stack (3000/5000) can keep running alongside:

| What | Local debug | Docker / `deploy-local.ps1` |
|---|---|---|
| Orchestrator API + Swagger | http://localhost:5002 | http://localhost:5000 |
| Blazor UI | https://localhost:59257 | — |
| React UI (`npm run dev:debug`) | http://localhost:3001 | http://localhost:3000 |

1. Set up your API key once (see [API key setup](#api-key-setup)). Every pipeline run calls the real Claude API.
2. Open `MultiAgentDevTeam.slnx` in Visual Studio and pick **Local debug (Orchestrator + Blazor UI)** in the startup-project dropdown (stored in `MultiAgentDevTeam.slnLaunch`).
3. Press **F5**. The Orchestrator starts on 5002 (`Properties/launchSettings.json`), and the Blazor UI calls it through `OrchestratorApi:BaseUrl` in `appsettings.Development.json`.
4. To debug the React UI against the same API instead:
   ```powershell
   cd src/MultiAgentDevTeam.UI
   npm run dev:debug        # http://localhost:3001, proxies /api to http://localhost:5002
   ```
   Set `API_PROXY_TARGET` to point the proxy anywhere else. Debug the React code in Edge DevTools (F12 → Sources); Vite serves source maps.

Useful breakpoints, following one request from the UI down to the agents:

| File | What happens there |
|---|---|
| `BlazorUI/Pages/Home.razor.cs` → `HandleSubmitAsync` | UI submits the requirement and reads the stream |
| `BlazorUI/Services/PipelineClient.cs` → `StreamAsync` | HTTP call to `POST /api/run/stream` |
| `Orchestrator/Program.cs` → `MapPost("/api/run/stream")` | API endpoint |
| `Orchestrator/Services/OrchestratorService.cs` → `StreamAsync` | Pipeline phases, review loop, Verifier |
| `Shared/Agents/BaseAgent.cs` → the `Messages.CreateStreaming` call | Every agent's Claude request and response |
| `Orchestrator/Services/ProjectWriter.cs` → `WriteAsync` | Generated files written to disk |
| `Orchestrator/Services/ProjectWriter.cs` → `WriteArtifactsAsync` | Artifact `.md` files and `artifacts/index.html` written to disk |

If the Blazor UI can't reach the API, its error names the URL it tried, e.g. *Cannot connect to the Orchestrator API at http://localhost:5002. Start MultiAgentDevTeam.Orchestrator and check that http://localhost:5002/health responds.*

Pausing at a breakpoint doesn't pause the clocks around it: a Claude request in flight still times out after `AgentConfiguration:TimeoutSeconds` (1800 s), so resume promptly or raise that value in the Orchestrator's config: `src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.json` keeps it local (gitignored), `appsettings.json` changes it for everyone.

### Attaching to Docker

The application must be running in Docker before attaching a debugger.

> **Note on symbols:** The production `Dockerfile` builds in **Release** mode, which strips debug symbols (PDB files). You will be able to attach and pause execution, but breakpoints on your source lines will not bind. For full source-level debugging, see the [Debug build note](#debug-build-note) below.

---

### Visual Studio 2022

1. Start the application in Docker:
   ```powershell
   .\scripts\deploy-docker.ps1
   ```

2. In Visual Studio, open the solution (`MultiAgentDevTeam.slnx`).

3. Go to **Debug → Attach to Process** (or press `Ctrl+Alt+P`).

4. In the **Connection type** dropdown, select **Docker (Linux Container)**.

5. Click **Find** and select the `orchestrator` container.

6. In the process list, select the `dotnet` process.

7. Ensure **Code type** is set to **Managed (.NET Core)** and click **Attach**.

Visual Studio automatically installs `vsdbg` (the .NET debugger) into the container on the first attach — no manual setup required.

---

### VS Code

**Prerequisites:** Install these extensions:
- [Docker](https://marketplace.visualstudio.com/items?itemName=ms-azuretools.vscode-docker)
- [C# Dev Kit](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csdevkit)

**Steps:**

1. Start the application in Docker:
   ```powershell
   .\scripts\deploy-docker.ps1
   ```

2. Open the **Docker** panel in the VS Code sidebar (whale icon).

3. Expand **Containers** and find the `orchestrator` container.

4. Right-click the container → **Attach Visual Studio Code**.
   A new VS Code window opens connected to the container's file system.

5. In that remote window, open the **Run and Debug** panel (`Ctrl+Shift+D`).

6. Add the following configuration to `.vscode/launch.json` in the project root:

   ```json
   {
     "version": "0.2.0",
     "configurations": [
       {
         "name": "Attach to Docker (orchestrator)",
         "type": "coreclr",
         "request": "attach",
         "processId": "${command:pickProcess}",
         "justMyCode": true
       }
     ]
   }
   ```

7. Press **F5**, select the `dotnet` process from the picker, and the debugger attaches.

---

### Debug Build Note

To enable full source-level breakpoints, build the container in Debug configuration.
Add a `docker/docker-compose.debug.yml` override:

```yaml
services:
  orchestrator:
    build:
      args:
        - BUILD_CONFIGURATION=Debug
    environment:
      - DOTNET_USE_POLLING_FILE_WATCHER=1
    ports:
      - "4024:4024"   # vsdbg remote debugger port
```

Start with the override (the key comes from `docker/.env` or `$env:ANTHROPIC_API_KEY`):
```powershell
docker compose -f docker/docker-compose.yml -f docker/docker-compose.debug.yml up -d
```

Then attach from VS 2022 or VS Code as described above — breakpoints in your source files will now bind correctly.

---

## API Reference

### `GET /health`
Returns service health status.

```bash
curl http://localhost:5000/health
```

Response:
```json
{ "status": "healthy", "timestamp": "2026-03-09T10:00:00Z" }
```

---

### `POST /api/run`
Submit a requirement to the full engineering team pipeline.

```bash
curl -X POST http://localhost:5000/api/run \
  -H "Content-Type: application/json" \
  -d '{
    "requirement": "Build a REST API for a TODO app with JWT authentication using C# .NET 10 and SQL Server",
    "skipAgents": [],
    "maxReviewLoops": 3
  }'
```

Request body:

| Field | Type | Description |
|---|---|---|
| `requirement` | string (required) | Plain English description of what to build |
| `skipAgents` | string[] | Agents to skip: `pm`, `architect`, `developer`, `reviewer`, `qa`, `security`, `devops`, `docs`, `verifier`; `build` skips the [build check](#build--test-check) |
| `maxReviewLoops` | int | Max Developer→Reviewer retry cycles (default: 3) |
| `maxBuildFixAttempts` | int | Fix rounds after a failed build check (default and maximum: `BuildCheck:MaxFixAttempts`, 2); `0` only reports |

Response:
```json
{
  "success": true,
  "sessionId": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
  "artifacts": {
    "Requirements": "# Requirements\n...",
    "Architecture": "# Architecture\n...",
    "SourceCode": "### File: ...",
    "ReviewNotes": "APPROVED\n...",
    "TestResults": "### File: tests/...",
    "SecurityReport": "# Security Report\n...",
    "BuildReport": "# Build & Test Report\n...",
    "DeploymentConfig": "### File: Dockerfile\n...",
    "Documentation": "# README\n...",
    "VerificationReport": "| id | status |\n..."
  },
  "agentLog": [
    "🤖 Product Manager started",
    "✅ Product Manager completed in 8.2s",
    "..."
  ],
  "totalDuration": "00:03:42",
  "requirements": [
    {
      "id": "FR-1",
      "text": "Print Hello, World! to the console",
      "kind": "Code",
      "status": "Passed",
      "coveredBy": ["Software Developer"],
      "evidence": "src/HelloWorld/Program.cs writes the greeting",
      "source": "Product Manager"
    }
  ],
  "requirementsMet": true,
  "buildCheck": {
    "status": "Passed",
    "reason": null,
    "attempt": 2,
    "target": "BuildCheck.slnx",
    "errors": [],
    "testsTotal": 12,
    "testsPassed": 12,
    "testsFailed": 0,
    "testsSkipped": 0,
    "testsExecuted": 12,
    "failedTests": [],
    "coveragePercent": 84.2,
    "duration": "00:00:41.2000000"
  }
}
```

`buildCheck` is the result that stands at the end of the run (`status`: `Passed`, `BuildFailed`, `TestsFailed` or `Skipped`): normally the last check, but a check that couldn't run doesn't replace an earlier result outright: when a fix round's revision can't be checked, the earlier failure stands, and when the re-check after DevOps can't run, an earlier failure stands while an earlier pass becomes `Skipped` with a note (see [Build & Test Check](#build--test-check)). `null` when the check was skipped with `skipAgents: ["build"]` or there was no source code.

---

### `POST /api/run/partial`
Same as `/api/run` but designed for skipping specific agents.

```bash
# Generate only requirements + architecture (skip everything else)
curl -X POST http://localhost:5000/api/run/partial \
  -H "Content-Type: application/json" \
  -d '{
    "requirement": "Build a payment processing service",
    "skipAgents": ["developer", "reviewer", "qa", "security", "devops", "docs"]
  }'
```

---

## Running Tests

```powershell
# Run all tests with coverage
dotnet test --collect:"XPlat Code Coverage" --results-directory TestResults

# Run only unit tests
dotnet test tests/MultiAgentDevTeam.UnitTests --collect:"XPlat Code Coverage"

# Run only integration tests
dotnet test tests/MultiAgentDevTeam.IntegrationTests

# Run with verbose output
dotnet test -v normal

# Also run the build check against real Docker (pulls the .NET SDK image; ~1 min)
$env:MADT_DOCKER_TESTS = "1"; dotnet test tests/MultiAgentDevTeam.IntegrationTests --filter BuildCheckerDockerTests
```

Unit and integration tests never start Docker: the build check is tested through a fake `IProcessRunner`, and the orchestrator through a mocked `IBuildChecker`. `BuildCheckerDockerTests` builds three small generated projects for real (one passing, one with a compile error, one with a failing test). It only runs with `MADT_DOCKER_TESTS=1`; otherwise its tests return at once.

Coverage report is generated in `TestResults/` as Cobertura XML.

---

## Project Structure

```
MultiAgentDevTeam/
├── src/
│   ├── MultiAgentDevTeam.Shared/          # Shared models, interfaces, BaseAgent
│   │   ├── Agents/BaseAgent.cs            # Abstract agent — calls Claude API
│   │   ├── Configuration/AgentConfig.cs   # Configuration model
│   │   ├── Interfaces/IAgent.cs           # Agent contract
│   │   └── Models/                        # Artifact, ArtifactStore, Request/Response, BuildCheckResult
│   │
│   ├── MultiAgentDevTeam.Orchestrator/    # ASP.NET Core API + pipeline
│   │   ├── Services/OrchestratorService.cs# Full pipeline with feedback loops
│   │   ├── Services/ProjectWriter.cs      # Writes the generated project and artifacts/ to disk
│   │   ├── Services/BuildChecker.cs       # Builds and tests the project in Docker, parses the results
│   │   ├── Services/ProcessRunner.cs      # Runs the docker CLI (behind IProcessRunner for tests)
│   │   ├── Services/ArtifactPage.cs       # Builds artifacts/index.html from ArtifactPage.html
│   │   ├── Program.cs                     # DI, routing, Swagger
│   │   └── appsettings.json
│   │
│   └── Agents/
│       ├── MultiAgentDevTeam.PMAgent/     # Product Manager
│       ├── MultiAgentDevTeam.ArchitectAgent/
│       ├── MultiAgentDevTeam.DeveloperAgent/
│       ├── MultiAgentDevTeam.ReviewerAgent/
│       ├── MultiAgentDevTeam.QAAgent/
│       ├── MultiAgentDevTeam.SecurityAgent/
│       ├── MultiAgentDevTeam.DevOpsAgent/
│       ├── MultiAgentDevTeam.DocsAgent/
│       └── MultiAgentDevTeam.VerifierAgent/ # Acceptance Verifier
│
├── tests/
│   ├── MultiAgentDevTeam.UnitTests/       # Artifact, Agent metadata, Orchestrator logic
│   └── MultiAgentDevTeam.IntegrationTests/# API endpoint tests via WebApplicationFactory
│
├── k8s/
│   ├── namespace.yaml
│   ├── secret.yaml.example                # Example only; deploy-k8s.ps1 creates the real Secret
│   ├── configmap.yaml
│   ├── pvc.yaml                           # Volume for saved sessions
│   ├── deployment.yaml                    # Orchestrator deployment
│   ├── service.yaml                       # NodePort (localhost:30080)
│   ├── deployment-ui.yaml                 # UI deployment
│   ├── service-ui.yaml                    # NodePort (localhost:30000)
│   └── ingress.yaml                       # app./api.multiagentdevteam.local via ingress-nginx
│
├── docker/
│   ├── Dockerfile                         # Multi-stage .NET build
│   ├── docker-compose.yml
│   └── .dockerignore
│
├── scripts/
│   ├── deploy-local.ps1                   # dotnet run locally
│   ├── deploy-docker.ps1                  # Docker Compose
│   ├── deploy-k8s.ps1                     # Kubernetes (Docker Desktop)
│   ├── Resolve-AnthropicApiKey.ps1        # Finds the API key for all three scripts
│   └── Assert-Healthy.ps1                 # Post-deploy health checks (Docker and K8s scripts)
│
├── NuGet.Config                           # Packages stored in shared_Environment
├── MultiAgentDevTeam.slnx
├── MultiAgentDevTeam.slnLaunch            # Visual Studio "Local debug" profile (Orchestrator + Blazor UI)
└── README.md
```

---

## Limitations & Guardrails

### Known Limitations

| Limitation | Mitigation |
|------------|------------|
| Agents can hallucinate file paths | `ProjectWriter` skips absolute and `..` paths and never writes into a folder that already has files |
| Generated code may not compile or pass its tests | The [build check](#build--test-check) builds and tests it in a Docker sandbox and sends real failures back for fixing; it doesn't start the app or call its endpoints |
| Context grows large in long sessions | Summarise artifacts before passing to next agent |
| Circular loops if reviewer always rejects | `MaxReviewLoops` cap enforced by Orchestrator |
| Agents may duplicate work | Orchestrator deduplicates artifact keys via `ArtifactStore` |

### Guardrails to Consider When Extending

- **Sandboxed execution** — the build check already builds and tests generated code inside Docker; anything that runs the generated app should do the same, never on the host machine
- **Token budget** — cap each agent's response to avoid runaway API costs
- **Human-in-the-loop** — pause before DevOps agent pushes to real infrastructure
- **Output validation** — parse and validate structured agent outputs before passing downstream
- **Secret scanning** — scan generated files for hardcoded API keys before storing

---

## NuGet Package Cache

All NuGet packages are stored in the shared environment to avoid duplication:
```
D:\Study\AILearning\shared_Environment\.nuget\packages\
```

This is configured in `NuGet.Config` at the solution root.

---

*Last Updated: April 2026*
