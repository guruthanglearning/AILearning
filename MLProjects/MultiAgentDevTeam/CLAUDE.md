# CLAUDE.md — MultiAgentDevTeam Project Instructions

## Permission Grant

Claude Code is granted **full autonomous permission** to work on this project — **no prompts required** for any action within the project folder (`D:\Study\AILearning\MLProjects\MultiAgentDevTeam\`).

### Allowed without asking (within project folder)

- Read, create, edit, and delete any file inside the project directory
- Run all `dotnet` commands: `build`, `test`, `run`, `tool`, `add`, `restore`, `publish`
- Run `reportgenerator` and open coverage reports (`start coverage-report*`)
- Run `git status`, `git diff`, `git log`, `git add`, `git commit`, `git branch`, `git checkout`, `git stash`
- Run PowerShell (`powershell` / `pwsh`) scripts including those in `/scripts`
- Run `mkdir`, `cp`, `mv`, `ls`, `cat`, `sleep` shell commands within the project
- Run Docker and Kubernetes commands for local deployment
- Run `npm`, `node` commands for frontend tooling
- Fix build warnings, errors, and failing tests without asking
- Refactor, implement, and improve code as directed
- Write to `C:\Users\gurut\.claude\` (memory and settings files)

### Always ask before (regardless of location)

- `git push` to any remote
- `git reset --hard` or any force-destructive git operation
- `rm -rf` or permanent file deletion
- Any action that **writes, modifies, or deletes files outside** `D:\Study\AILearning\MLProjects\MultiAgentDevTeam\` (except `C:\Users\gurut\.claude\`)
- Sending messages, posting to external services, or modifying shared infrastructure
- Any action affecting other users or shared systems

---

## Pull Request & Code Review Workflow

Follows the workspace-wide policy in the root `D:\Study\AILearning\CLAUDE.md` (Pull Request & Code Review Workflow section), which holds all the code review rules; they are not repeated here. It starts once `git push` is authorized (per the rule above).

---

## Project Overview

**MultiAgentDevTeam** is a C# .NET 10 multi-agent AI system that takes plain-English software requirements and produces a complete software package using 9 specialized AI agents powered by the Anthropic Claude API.

**Solution file:** `MultiAgentDevTeam.slnx`

### Agent Pipeline

```
Phase 1: PM Agent           → Requirements doc
Phase 2: Architect Agent    → Architecture doc
Phase 3: Developer Agent    → Source code
         Reviewer Agent     → APPROVED / REJECTED (feedback loop, max 3x)
Phase 4: QA Agent           → Test suite         } parallel
         Security Agent     → Security report    }
Phase 4b: Build check       → Build report (Docker: dotnet build + test; failures → Developer/QA fix rounds)
Phase 5: DevOps Agent       → Deployment config
Phase 6: Docs Agent         → Documentation
Phase 7: Verifier Agent     → Per-requirement verdicts (passed / failed / manual)
```

Requirement tracking (`Shared/Models/RequirementTracking.cs`): the PM ends its output with a `requirements-checklist` JSON block; Developer/QA/DevOps/Docs end theirs with a `## Requirement Coverage` section (`ReportsRequirementCoverage` in `BaseAgent`); the orchestrator sends unclaimed `code` requirements back to the Developer before review, then combines claims with the Verifier's `verification-results` block into `OrchestratorResponse.Requirements`.

Build check (`Orchestrator/Services/BuildChecker.cs`, model `Shared/Models/BuildCheck.cs`, options `AgentConfiguration:BuildCheck`): after QA + Security, `OrchestratorService.RunBuildCheckAsync` calls `BuildChecker`, which refuses projects with custom MSBuild logic or NuGet sources (`FindCustomBuildLogic` → `Skipped`), stages the `### File:` blocks (via `ProjectWriter.CollectFiles`/`WriteFilesAsync`) in a work folder with `src/` (rw), `check/` (scripts + a generated `BuildCheck.slnx` of every `.csproj`, read-only) and `out/`, then runs `docker run --mount ...` three times through `IProcessRunner` (`ProcessRunner.cs`): restore with network on its own copy (`restore/` + `restore-out/`; `CopyRestoreOutputs` then copies only `project.assets.json` and `*.nuget.g.props/.targets` into `src/`, each allowlisted by `AssetsProblem`/`NuGetImportProblem`, a `.props` setting an unconditional `NuGetPackageRoot` before its imports and every `.targets` paired with its `.props`, else `Skipped`; `FindCustomBuildLogic` also refuses projects setting `NuGetPackageRoot`/`NuGetPackageFolders`/`ExcludeRestorePackageImports`), pinned to `BuildCheck:PackageSource` via `--source`, into a per-check `madt-build-pkgs-<guid>` volume removed afterwards; then build (`build.sh`), and only if it exited 0, test (`test.sh`, `--logger trx --collect:"XPlat Code Coverage"`), each in its own container with `--network none` and that volume read-only. Pass/fail comes from each container's script exit code (build: 0 / 3; test: 0 / 4), so code run by the build can't fake its success; logs, TRX and Cobertura in `out/` add detail (size/count/depth/line-limited, no links, TRX counters required and checked as the logger writes them (one `ResultSummary` holding the only `Counters`; skipped = total − executed; summary outcome exactly `Completed` when nothing failed, `Failed` otherwise; failing, passing and skipped results checked against their own report; an unreadable TRX is inconsistent), coverage merged per line). Failures go back to the Developer (and QA when tests are involved) for `MaxFixAttempts` rounds (default 2, also the cap for a request's `maxBuildFixAttempts`; `skipAgents: ["build"]` skips it); a revision that can't be checked keeps the earlier failure, but not an earlier pass (`Settle` → Skipped). If DevOps then changes any file but `Dockerfile`/`.dockerignore`/`.github/**/*.{yml,yaml,md}` (`BuildChecker.Fingerprint`), the final file set is checked once more (only after a check that ran, not after a skipped one). The result is the `BuildReport` artifact, `OrchestratorResponse.BuildCheck`, a `BuildCheck` context entry for the Verifier, and `RequirementTracking.ApplyBuildCheck`, which fails code/test requirements (manual verdicts included) when the build fails and test requirements when no test executed. In Docker/K8s the orchestrator mounts the host's Docker socket (group 0); the work folder is `C:\Temp\.madt-build` reached as `/host/c/...` by the pod and `/run/desktop/mnt/host/c/...` by the daemon. Tests never start Docker (fake `IProcessRunner`, mocked `IBuildChecker`) except the opt-in `BuildCheckerDockerTests` (`MADT_DOCKER_TESTS=1`).

Project output (`Orchestrator/Services/ProjectWriter.cs`): after the Docs phase the orchestrator writes every `### File:` block from SourceCode/TestResults/DeploymentConfig to the first Windows path in the request, or a new folder under `ProjectOutput:DefaultRoot` (`C:\Temp`). It never writes into a non-empty folder (uses a subfolder instead) and skips absolute/`..` paths. In Docker/K8s, `ProjectOutput:HostDrivesPath=/host` maps `D:\x` to `/host/d/x` via Docker Desktop's `/run/desktop/mnt/host` mount. An action requirement the Verifier passed that names exactly the requested folder, and asks for nothing more such as building or running, is then marked passed (`RequirementTracking.MarkProjectWritten`). Last, after the Verifier and only if the project was written, `WriteArtifactsAsync` saves each artifact as `artifacts/<kebab-name>.md` plus `artifacts/index.html` (`Services/ArtifactPage.cs` + the embedded `ArtifactPage.html` template: collapsible sections, offline markdown renderer, artifact copies embedded as escaped JSON; E2E-tested in Edge by `ArtifactPageE2ETests`).

### Key Directories

```
src/
  MultiAgentDevTeam.Orchestrator/   - ASP.NET Core API host + pipeline orchestration
  MultiAgentDevTeam.Shared/         - Shared models, interfaces, base agent, config
  MultiAgentDevTeam.BlazorUI/       - Blazor Server frontend (in the .slnx) — see "Frontends" below
  MultiAgentDevTeam.UI/             - React + Vite + TS frontend (NOT in the .slnx, separate npm project) — see "Frontends" below
  Agents/
    MultiAgentDevTeam.PMAgent/
    MultiAgentDevTeam.ArchitectAgent/
    MultiAgentDevTeam.DeveloperAgent/
    MultiAgentDevTeam.ReviewerAgent/
    MultiAgentDevTeam.QAAgent/
    MultiAgentDevTeam.SecurityAgent/
    MultiAgentDevTeam.DevOpsAgent/
    MultiAgentDevTeam.DocsAgent/
    MultiAgentDevTeam.VerifierAgent/
tests/
  MultiAgentDevTeam.UnitTests/
  MultiAgentDevTeam.IntegrationTests/
  MultiAgentDevTeam.BlazorUI.UnitTests/
  MultiAgentDevTeam.BlazorUI.E2ETests/
docker/
k8s/
scripts/
```

### Frontends (two parallel UIs — neither is documented in README.md)

Two separate frontends exist, both consuming the same Orchestrator API:
- **`MultiAgentDevTeam.BlazorUI`** — Blazor Server (net10.0), part of the `.slnx`. Pages: `Home`, `Sessions`, `SessionDetail`; talks to the API via `Services/PipelineClient.cs` and `Services/SessionApiClient.cs`.
- **`MultiAgentDevTeam.UI`** — React 18 + Vite + TypeScript, a standalone npm project (own `package.json`, **not** referenced by `MultiAgentDevTeam.slnx`). Components: `PipelineForm`, `ArtifactViewer`, `ProgressLog`, `SessionsList`. Commands: `npm run dev` / `npm run build` / `npm run test` (Vitest) / `npm run test:e2e` (Playwright, config in `playwright.config.ts`).

The Orchestrator also exposes two endpoints that support these UIs but aren't in README's API Reference: `POST /api/run/stream` (SSE progress events, backed by `IOrchestratorService.StreamAsync`) and `GET /api/sessions` / `GET /api/sessions/{sessionId}` (backed by `ISessionRepository` / `FileSessionRepository.cs`, which persists past runs so the UIs can list/reload them).

---

## Technology Stack

- **Language/Framework:** C# .NET 10 (ASP.NET Core minimal APIs)
- **LLM Provider:** Anthropic Claude API via the official `Anthropic` C# SDK (streaming, beta Messages endpoint for server-side fallback)
- **Models:** set per agent in each agent's `DefaultSettings` (Opus 5.5 for Architect/Developer/Reviewer, Sonnet 5.5 for PM/QA/Security/DevOps, Haiku 5.5 for Docs, Sonnet 5.5 for Verifier); override with `AgentConfiguration:Agents:{Agent}:Model|Effort|MaxTokens|CacheContext`
- **Test Framework:** xUnit + Moq + FluentAssertions (.NET); Vitest + Playwright (React UI)
- **Frontends:** Blazor Server (`MultiAgentDevTeam.BlazorUI`, in the `.slnx`) and React 18 + Vite + TypeScript (`MultiAgentDevTeam.UI`, separate npm project) — see "Frontends" above
- **Containerization:** Docker + Docker Compose
- **Orchestration:** Kubernetes (Docker Desktop)
- **NuGet Cache:** `D:\Study\AILearning\shared_Environment\.nuget\packages\`

---

## API Key Configuration

The Anthropic API key is stored in:
```
src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.json
```
This file is **gitignored** and must never be committed.

Structure:
```json
{
  "AgentConfiguration": {
    "AnthropicApiKey": "sk-ant-..."
  }
}
```

Alternatively, set as environment variable:
```powershell
$env:ANTHROPIC_API_KEY = "sk-ant-..."
```

---

## Coding Conventions

- Follow SOLID principles throughout
- C# nullable reference types enabled — handle nulls explicitly
- Use `async/await` for all I/O operations
- Logging via `ILogger<T>` — use structured logging (no string interpolation in log calls)
- All agents inherit from `BaseAgent` in `MultiAgentDevTeam.Shared`
- New agents must implement `IAgent` interface
- Keep system prompts detailed and role-specific

---

## Windows Smart App Control (SAC) — Pre-Flight Check

**Smart App Control (SAC)** is a Windows 11 security feature that blocks newly compiled DLLs that are not signed by Microsoft. It breaks `dotnet test` and `dotnet run` on any new project or after a clean build.

### How Claude must handle this

**Before every `dotnet build`, `dotnet test`, or `dotnet run`:**

1. **Check if SAC is active:**
```powershell
powershell -Command "(Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy').VerifiedAndReputablePolicyState"
```
- Returns `1` → SAC is **ON** (enforcement mode) — run the unblock step below
- Returns `0` or `2` → SAC is **OFF** or evaluation mode — proceed normally

2. **If SAC is ON — unblock after every build:**
```powershell
pwsh scripts/unblock-dlls.ps1
```
Or inline:
```powershell
powershell -Command "Get-ChildItem 'D:\Study\AILearning\MLProjects\MultiAgentDevTeam' -Recurse -File -Include '*.dll','*.exe' | Unblock-File"
```

3. **Then run the build/test command as normal.**

### Recommended permanent fix (one-time, requires restart)

SAC is not designed for developer machines. Turn it off permanently:

```
Windows Security → App & browser control → Smart App Control settings → Off → Restart PC
```

After restart, run the unblock script once to clear any residual blocks:
```powershell
pwsh scripts/unblock-dlls.ps1
```

### Claude's automated workflow rule

> **MANDATORY:** If any `dotnet` command fails with `Application Control policy has blocked this file` or error code `0x800711C7`, Claude must immediately run `pwsh scripts/unblock-dlls.ps1` and retry the command — no need to ask the user.

---

## Build & Test Commands

```bash
# Build entire solution
dotnet build MultiAgentDevTeam.slnx

# Run all tests
dotnet test MultiAgentDevTeam.slnx

# Run only unit tests
dotnet test tests/MultiAgentDevTeam.UnitTests/

# Run only integration tests
dotnet test tests/MultiAgentDevTeam.IntegrationTests/

# Run only Blazor UI unit / E2E tests
dotnet test tests/MultiAgentDevTeam.BlazorUI.UnitTests/
dotnet test tests/MultiAgentDevTeam.BlazorUI.E2ETests/

# Run the API locally (launch profile: http://localhost:5002, so it can run beside Docker on 5000)
dotnet run --project src/MultiAgentDevTeam.Orchestrator/

# Run the Blazor UI locally (appsettings.Development.json points it at the API on 5002)
dotnet run --project src/MultiAgentDevTeam.BlazorUI/
```

Local debugging: Visual Studio's shared startup profile **Local debug (Orchestrator + Blazor UI)** lives in `MultiAgentDevTeam.slnLaunch`; the React UI's `npm run dev:debug` serves on 3001 and proxies `/api` to 5002 (`API_PROXY_TARGET` overrides). Docker, K8s and `scripts/deploy-local.ps1` keep 5000 — they set the URL explicitly. See README → Debugging.

The React UI (`src/MultiAgentDevTeam.UI/`) is a separate npm project, not part of `dotnet build`/`dotnet test` at all — see "Frontends" above for its own commands.

---

## Test Results & Coverage Report

**No permission required** for any of the commands in this section — run them directly.

### Run tests + collect coverage + open report in browser (all-in-one)

```bash
dotnet test MultiAgentDevTeam.slnx --collect:"XPlat Code Coverage" && \
reportgenerator -reports:"tests/**/TestResults/**/coverage.cobertura.xml" -targetdir:"coverage-report" -reporttypes:Html && \
start coverage-report/index.html
```

### Step-by-step breakdown

```bash
# 1. Run unit tests with coverage
dotnet test tests/MultiAgentDevTeam.UnitTests/ --collect:"XPlat Code Coverage"

# 2. Run integration tests with coverage
dotnet test tests/MultiAgentDevTeam.IntegrationTests/ --collect:"XPlat Code Coverage"

# 3. Run all tests with coverage (combined)
dotnet test MultiAgentDevTeam.slnx --collect:"XPlat Code Coverage"

# 4. Generate HTML report from all coverage files
reportgenerator -reports:"tests/**/TestResults/**/coverage.cobertura.xml" -targetdir:"coverage-report" -reporttypes:Html

# 5. Open report in default browser (Windows)
start coverage-report/index.html
```

### Prerequisites

ReportGenerator must be installed (one-time):
```bash
dotnet tool install -g dotnet-reportgenerator-globaltool
```

### Coverage output location

```
coverage-report/index.html   ← open this in browser for visual report
tests/
  MultiAgentDevTeam.UnitTests/TestResults/**/coverage.cobertura.xml
  MultiAgentDevTeam.IntegrationTests/TestResults/**/coverage.cobertura.xml
```

---

## Opening the UI and API

When asked to open the UI, the API, or "the app in Edge", open **only** the Kubernetes hostnames, both in one Edge launch:
- UI: `http://app.multiagentdevteam.local`
- API (Swagger): `http://api.multiagentdevteam.local`

Don't open the localhost ports (Docker `:3000`/`:5000`, K8s NodePorts `:30000`/`:30080`) for this.

```bash
"/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe" http://app.multiagentdevteam.local http://api.multiagentdevteam.local &
```

The hostnames go through Docker Desktop's ingress-nginx (localhost:80) via `k8s/ingress.yaml` and need hosts-file entries for both names pointing at `127.0.0.1` (admin required). Before opening, check the deployment is up (`kubectl --context docker-desktop get pods -n multi-agent-dev-team`, `curl http://api.multiagentdevteam.local/health`). If not, run `powershell -NoProfile -File scripts/deploy-k8s.ps1` (`pwsh` isn't installed on this machine). It refuses any context but `docker-desktop` (the images use `imagePullPolicy: Never`, so they exist only there) and exits 1 unless both rollouts finish and the API and UI answer through the ingress. Every deploy script exits 1 when its deployment isn't working (the Docker and K8s ones via `scripts/Assert-Healthy.ps1`, which checks content as well as HTTP 200); see the README's table for exactly what each checks.

## Workflow Rules for Claude

1. **Always build before committing** — run `dotnet build` and confirm 0 errors
2. **Run tests after any logic change** — confirm all tests pass before marking done
3. **Fix warnings too** — treat NU1510 and similar warnings as tasks to clean up
4. **Minimal changes** — only change what is needed for the task; no scope creep
5. **No secrets in code** — API keys go in `appsettings.secrets.json` only
6. **Commit message style:** short imperative sentence, e.g. `Add streaming support to orchestrator`
7. **Never skip test hooks or commit with --no-verify**
8. **Keep CLAUDE.md updated** if project structure changes significantly

## Code Coverage Rule — MANDATORY

**Every code change or addition MUST maintain a minimum of 80% line coverage across the solution.**

- Run coverage after every change: `dotnet test MultiAgentDevTeam.slnx --collect:"XPlat Code Coverage"`
- If coverage drops below 80%, write the missing tests before considering the task done
- New classes must have unit tests added in the same task — never defer test writing
- New API endpoints must have integration tests added in `MultiAgentDevTeam.IntegrationTests`
- New services/repositories must have unit tests added in `MultiAgentDevTeam.UnitTests`
- Logic in `BaseAgent`, `ArtifactStore`, and shared models must be tested without real API calls
- Use `Moq` for dependencies, `WebApplicationFactory` for API-level integration tests
- Agents that call Claude API must be tested via mocks — never make real API calls in tests

---

## Known Issues / Next Steps

Verified against current code (2026-09) — several items below were already done and are no longer accurate as open TODOs:

- [x] ~~Add streaming/progress responses for long-running pipeline~~ — done: `POST /api/run/stream` (SSE) via `IOrchestratorService.StreamAsync`
- [x] ~~Add rate limiting middleware~~ — done: `AddRateLimiter`/`UseRateLimiter` in `Program.cs`, applied to the pipeline endpoints via `.RequireRateLimiting("pipeline")`
- [x] ~~Add persistent artifact storage~~ — partially done: sessions are now persisted via `FileSessionRepository` (JSON files, not in-memory-only), retrievable via `GET /api/sessions`/`GET /api/sessions/{id}`; this is file-based, not a database, if that distinction still matters
- [ ] NU1510 is gone, but a full `dotnet build` now emits different warnings on `tests/MultiAgentDevTeam.BlazorUI.UnitTests/`: NU1603 (bunit 1.36.5 requested, 1.37.7 resolved) and NU1902 (AngleSharp 1.1.2 has a known moderate-severity advisory) — don't assume the old NU1510 note still applies
- [x] ~~Support custom model selection per agent~~ — done: `AgentModelSettings` defaults per agent, `AgentConfiguration:Agents` overrides
- [ ] Support multi-language code generation (currently C# .NET 10 only)
