using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Interfaces;
using MultiAgentDevTeam.Shared.Models;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace MultiAgentDevTeam.Orchestrator.Services;

public interface IOrchestratorService
{
    Task<OrchestratorResponse> RunAsync(OrchestratorRequest request, CancellationToken cancellationToken = default);
    IAsyncEnumerable<string> StreamAsync(OrchestratorRequest request, CancellationToken cancellationToken = default);
}

public class OrchestratorService : IOrchestratorService
{
    private readonly IAgent _pmAgent;
    private readonly IAgent _architectAgent;
    private readonly IAgent _developerAgent;
    private readonly IAgent _reviewerAgent;
    private readonly IAgent _qaAgent;
    private readonly IAgent _securityAgent;
    private readonly IAgent _devOpsAgent;
    private readonly IAgent _docsAgent;
    private readonly IAgent? _verifierAgent;
    private readonly AgentConfiguration _config;
    private readonly ISessionRepository _sessions;
    private readonly IProjectWriter? _projectWriter;
    private readonly IBuildChecker? _buildChecker;
    private readonly ILogger<OrchestratorService> _logger;

    public OrchestratorService(
        IEnumerable<IAgent> agents,
        IOptions<AgentConfiguration> config,
        ISessionRepository sessions,
        ILogger<OrchestratorService> logger,
        IProjectWriter? projectWriter = null,
        IBuildChecker? buildChecker = null)
    {
        var agentList = agents.ToList();
        _pmAgent        = GetAgent(agentList, ArtifactType.Requirements);
        _architectAgent = GetAgent(agentList, ArtifactType.Architecture);
        _developerAgent = GetAgent(agentList, ArtifactType.SourceCode);
        _reviewerAgent  = GetAgent(agentList, ArtifactType.ReviewNotes);
        _qaAgent        = GetAgent(agentList, ArtifactType.TestResults);
        _securityAgent  = GetAgent(agentList, ArtifactType.SecurityReport);
        _devOpsAgent    = GetAgent(agentList, ArtifactType.DeploymentConfig);
        _docsAgent      = GetAgent(agentList, ArtifactType.Documentation);
        // Optional, so a host can run the pipeline without the final acceptance check
        _verifierAgent  = agentList.FirstOrDefault(a => a.OutputType == ArtifactType.VerificationReport);
        _config         = config.Value;
        _sessions       = sessions;
        _projectWriter  = projectWriter;
        _buildChecker   = buildChecker;
        _logger         = logger;
    }

    private static IAgent GetAgent(List<IAgent> agents, ArtifactType type) =>
        agents.FirstOrDefault(a => a.OutputType == type)
        ?? throw new InvalidOperationException($"No agent registered for {type}");

    // ── Full blocking run ──────────────────────────────────────────────────────

    public async Task<OrchestratorResponse> RunAsync(OrchestratorRequest request, CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        // Run pipeline in background, drain progress channel (we don't need it here)
        var pipelineTask = ExecutePipelineAsync(request, channel.Writer, cancellationToken);
        _ = Task.Run(async () =>
        {
            await foreach (var _ in channel.Reader.ReadAllAsync(CancellationToken.None)) { }
        }, CancellationToken.None);

        return await pipelineTask;
    }

    // ── Streaming run (SSE) ────────────────────────────────────────────────────

    public async IAsyncEnumerable<string> StreamAsync(
        OrchestratorRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        var pipelineTask = ExecutePipelineAsync(request, channel.Writer, cancellationToken);

        await foreach (var message in channel.Reader.ReadAllAsync(cancellationToken))
            yield return message;

        // Await to surface any unhandled exception from the pipeline task
        await pipelineTask;
    }

    // ── Core pipeline ──────────────────────────────────────────────────────────

    private async Task<OrchestratorResponse> ExecutePipelineAsync(
        OrchestratorRequest request,
        ChannelWriter<string> progress,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        var store = new ArtifactStore { OriginalRequirement = request.Requirement };
        var log = new List<string>();
        var usage = new List<TokenUsage>();
        var claims = new List<CoverageClaim>();
        List<RequirementItem>? checklist = null;
        var requirements = new List<RequirementResult>();
        var maxLoops = request.MaxReviewLoops > 0 ? request.MaxReviewLoops : _config.MaxReviewLoops;

        _logger.LogInformation("=== Orchestrator starting session {SessionId} ===", store.SessionId);

        OrchestratorResponse response;

        try
        {
            // Lets a UI fetch the saved session (artifacts, requirement results) once the stream ends
            await progress.WriteAsync($"🆔 Session {store.SessionId}", ct);

            // ── Phase 1: Requirements ──────────────────────────────────────────
            if (!ShouldSkip(request, "pm"))
            {
                await RunAgent(usage, _pmAgent, store, log, progress,
                    new AgentRequest { Task = $"Extract complete requirements from this request:\n\n{request.Requirement}" },
                    ct);

                checklist = RequirementTracking.ParseChecklist(store.GetContent(ArtifactType.Requirements));
                await Report(log, progress, checklist is null
                    ? "⚠️ No requirement checklist in the requirements; per-requirement coverage won't be checked"
                    : $"📋 {checklist.Count} requirements to track ({CountByKind(checklist)})", ct);
            }

            // ── Phase 2: Architecture ──────────────────────────────────────────
            if (!ShouldSkip(request, "architect"))
            {
                await RunAgent(usage, _architectAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Design the complete system architecture for the following requirements.",
                        Context = BuildContext(store, ArtifactType.Requirements)
                    }, ct);
            }

            // ── Phase 3: Development + Review feedback loop ────────────────────
            if (!ShouldSkip(request, "developer"))
            {
                string? feedback = null;

                for (int attempt = 1; attempt <= maxLoops; attempt++)
                {
                    _logger.LogInformation("Developer attempt {Attempt}/{Max}", attempt, maxLoops);

                    await RunAgent(usage, _developerAgent, store, log, progress,
                        new AgentRequest
                        {
                            Task = "Implement the complete system based on requirements and architecture.",
                            Context = BuildContext(store, ArtifactType.Requirements, ArtifactType.Architecture),
                            PreviousFeedback = feedback
                        }, ct);

                    var developerClaims = RequirementTracking.ParseCoverage(
                        store.GetContent(ArtifactType.SourceCode), _developerAgent.Name);
                    var missing = checklist is null
                        ? []
                        : RequirementTracking.Uncovered(checklist, developerClaims, RequirementKind.Code);

                    // Missing requirements are cheaper to catch here than after an Opus review
                    if (missing.Count > 0 && attempt < maxLoops)
                    {
                        feedback = CoverageFeedback(missing);
                        await Report(log, progress,
                            $"⚠️ Attempt {attempt} doesn't cover {string.Join(", ", missing.Select(m => m.Id))} — sending back to developer", ct);
                        continue;
                    }
                    if (missing.Count > 0)
                        await Report(log, progress,
                            $"⚠️ Still not covered after {attempt} attempts: {string.Join(", ", missing.Select(m => m.Id))}", ct);

                    if (ShouldSkip(request, "reviewer")) break;

                    await RunAgent(usage, _reviewerAgent, store, log, progress,
                        new AgentRequest
                        {
                            Task = "Review the following source code thoroughly.",
                            Context = BuildContext(store, ArtifactType.SourceCode)
                        }, ct);

                    var reviewContent = store.GetContent(ArtifactType.ReviewNotes);
                    // The reviewer often prefixes its verdict with blank lines
                    if (reviewContent.TrimStart().StartsWith("APPROVED", StringComparison.OrdinalIgnoreCase))
                    {
                        var msg = $"✅ Code approved on attempt {attempt}";
                        log.Add(msg);
                        await progress.WriteAsync(msg, ct);
                        break;
                    }

                    feedback = reviewContent;
                    var rejected = $"⚠️ Code rejected on attempt {attempt} — sending back to developer";
                    log.Add(rejected);
                    await progress.WriteAsync(rejected, ct);

                    if (attempt == maxLoops)
                    {
                        var maxMsg = "⚠️ Max review loops reached — proceeding with last version";
                        log.Add(maxMsg);
                        await progress.WriteAsync(maxMsg, ct);
                    }
                }
            }

            // ── Phase 4: QA + Security in parallel ────────────────────────────
            var parallelTasks = new List<Task>();

            if (!ShouldSkip(request, "qa"))
                parallelTasks.Add(RunAgent(usage, _qaAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Write the tests this code needs, targeting 80%+ coverage.",
                        Context = BuildContext(store, ArtifactType.Requirements, ArtifactType.SourceCode)
                    }, ct));

            if (!ShouldSkip(request, "security"))
                parallelTasks.Add(RunAgent(usage, _securityAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Perform a full security audit of the source code.",
                        Context = BuildContext(store, ArtifactType.SourceCode)
                    }, ct));

            if (parallelTasks.Count > 0)
            {
                var parallelMsg = "⚡ Running QA + Security agents in parallel";
                log.Add(parallelMsg);
                await progress.WriteAsync(parallelMsg, ct);
                await Task.WhenAll(parallelTasks);
            }

            // ── Phase 4b: Build & test in a container ─────────────────────────
            // Real compiler and test output, fed back for fixing before DevOps and Docs describe the code
            BuildCheckResult? build = null;
            // The newest check attempted, which may differ from the result that stands (an earlier failure
            // outlives a revision that couldn't be checked): its inputs and attempt number are the current ones
            BuildCheckResult? latestCheck = null;
            var buildHistory = new List<string>();
            // Once QA has given a test project, every later check of this run must run tests, even if a revision dropped it
            var testsExpected = new StrongBox<bool>();
            if (_buildChecker is not null && !ShouldSkip(request, "build") && store.Has(ArtifactType.SourceCode))
                (build, latestCheck) = await RunBuildCheckAsync(request, store, usage, buildHistory, testsExpected, log, progress, ct);

            // ── Phase 5: DevOps ────────────────────────────────────────────────
            if (!ShouldSkip(request, "devops"))
            {
                await RunAgent(usage, _devOpsAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Create the deployment configuration this project needs.",
                        // CI only needs to know where the tests live, not their full source
                        Context = WithChecklist(checklist,
                            WithTestFileIndex(store, BuildContext(store, ArtifactType.Architecture, ArtifactType.SourceCode)))
                    }, ct);
            }

            // DevOps files are delivered with the project; if they change what was built, the check is out of date
            if (build is { Ran: true } && latestCheck is { InputFingerprint: { } checkedInputs }
                && BuildChecker.Fingerprint(request.Requirement, Contents(store)) != checkedInputs)
            {
                await Report(log, progress, "🔨 DevOps changed build files, so the final project is checked again", ct);
                var recheck = await CheckAsync(request, store, latestCheck.Attempt + 1, testsExpected, log, progress, ct);
                buildHistory.Add(recheck.Summary());
                build = Settle(build, recheck, "The final project, with DevOps's files, couldn't be checked again");
                SaveBuildReport(store, build, buildHistory);
            }

            // ── Phase 6: Documentation ─────────────────────────────────────────
            if (!ShouldSkip(request, "docs"))
            {
                await RunAgent(usage, _docsAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Generate the developer documentation this project needs.",
                        Context = WithChecklist(checklist, BuildContext(store,
                            ArtifactType.Requirements, ArtifactType.Architecture,
                            ArtifactType.SourceCode, ArtifactType.DeploymentConfig))
                    }, ct);
            }

            // Coverage is taken from the final version of each artifact
            foreach (var (type, agent) in new[]
                     {
                         (ArtifactType.SourceCode, _developerAgent),
                         (ArtifactType.TestResults, _qaAgent),
                         (ArtifactType.DeploymentConfig, _devOpsAgent),
                         (ArtifactType.Documentation, _docsAgent)
                     })
                claims.AddRange(RequirementTracking.ParseCoverage(store.GetContent(type), agent.Name));

            // ── Write the project to disk ──────────────────────────────────────
            ProjectWriteResult? output = null;
            if (_projectWriter is not null)
            {
                output = await _projectWriter.WriteAsync(request.Requirement, store.SessionId,
                    store.All.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Content), ct);
                await Report(log, progress, output.Message, ct);
            }

            // ── Phase 7: Acceptance check ──────────────────────────────────────
            List<VerificationEntry>? verification = null;
            if (_verifierAgent is not null && !ShouldSkip(request, "verifier"))
            {
                // Every deliverable, so a requirement met by the docs or the design isn't reported missing
                var context = BuildContext(store,
                    ArtifactType.Requirements, ArtifactType.Architecture, ArtifactType.SourceCode,
                    ArtifactType.TestResults, ArtifactType.SecurityReport,
                    ArtifactType.DeploymentConfig, ArtifactType.Documentation);
                // The original wording, so a requirement the PM dropped can still be caught
                context["OriginalRequest"] = request.Requirement;
                if (claims.Count > 0)
                    context["CoverageClaims"] = string.Join("\n",
                        claims.Select(c => $"- {c.AgentName} / {c.RequirementId}: {c.Evidence}"));
                if (build is not null)
                    context["BuildCheck"] = store.GetContent(ArtifactType.BuildReport);
                if (output is { Written: true })
                    context["ProjectOutput"] = $"The orchestrator wrote these files to {output.Folder}:\n" +
                        string.Join("\n", output.Files.Select(f => $"- {f}"));

                await RunAgent(usage, _verifierAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Check every requirement against the original request and the produced artifacts.",
                        Context = context
                    }, ct);

                verification = RequirementTracking.ParseVerification(store.GetContent(ArtifactType.VerificationReport));
                if (verification is null)
                    await Report(log, progress, "⚠️ The verifier's report had no machine-readable results", ct);
            }

            requirements = RequirementTracking.Evaluate(
                checklist ?? [], claims, verification, _pmAgent.Name, _verifierAgent?.Name ?? "Verifier");
            if (output is { Written: true, RequestedFolder: not null })
                requirements = RequirementTracking.MarkProjectWritten(
                    requirements,
                    (verification ?? []).Where(v => v.Status == RequirementStatus.Passed).Select(v => v.Id).ToList(),
                    output.RequestedFolder, output.Folder!, output.Files.Count);
            requirements = RequirementTracking.ApplyBuildCheck(requirements, build);
            await ReportRequirementsAsync(requirements, log, progress, ct);

            // Last, so the Verifier's report is saved with the other artifacts
            if (_projectWriter is not null && output is { Written: true })
            {
                var saved = await _projectWriter.WriteArtifactsAsync(request.Requirement, output,
                    store.All.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Content), ct);
                if (saved.Message.Length > 0)
                    await Report(log, progress, saved.Message, ct);
            }

            stopwatch.Stop();
            _logger.LogInformation("=== Orchestrator completed session {SessionId} in {Duration}s ===",
                store.SessionId, stopwatch.Elapsed.TotalSeconds);
            await ReportCostAsync(usage, log, progress, ct);

            response = new OrchestratorResponse
            {
                Success = true,
                SessionId = store.SessionId,
                Artifacts = store.All.ToDictionary(kvp => kvp.Key.ToString(), kvp => kvp.Value.Content),
                AgentLog = log,
                TotalDuration = stopwatch.Elapsed,
                Usage = usage,
                Requirements = requirements,
                BuildCheck = build
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Orchestrator failed for session {SessionId}", store.SessionId);
            var kind = ex is AgentFailedException agentEx ? agentEx.Kind : AgentFailureKind.Internal;

            // SSE has already sent 200 by now, so the reason has to travel as a final message
            var failedMsg = $"🛑 Pipeline failed: {PipelineFailure.Describe(kind)}";
            log.Add(failedMsg);
            progress.TryWrite(failedMsg);

            var costMsg = CostSummary(usage);
            if (costMsg is not null)
            {
                log.Add(costMsg);
                progress.TryWrite(costMsg);
            }

            response = new OrchestratorResponse
            {
                Success = false,
                SessionId = store.SessionId,
                ErrorMessage = ex.Message,
                FailureKind = kind,
                AgentLog = log,
                TotalDuration = stopwatch.Elapsed,
                Usage = usage
            };
        }
        finally
        {
            progress.Complete();
        }

        // Persist session regardless of success/failure
        await PersistSessionAsync(store, response);

        return response;
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private async Task RunAgent(
        List<TokenUsage> usage,
        IAgent agent,
        ArtifactStore store,
        List<string> log,
        ChannelWriter<string> progress,
        AgentRequest request,
        CancellationToken ct)
    {
        _logger.LogInformation("[Orchestrator] Dispatching to {Agent}", agent.Name);
        var startMsg = $"🤖 {agent.Name} started";
        log.Add(startMsg);
        await progress.WriteAsync(startMsg, ct);

        var agentResponse = await agent.RunAsync(request, ct);

        // QA and Security run in parallel and share the list
        if (agentResponse.Usage is not null)
            lock (usage) usage.Add(agentResponse.Usage);

        if (!agentResponse.Success)
        {
            var failMsg = $"❌ {agent.Name} failed: {agentResponse.ErrorMessage}";
            log.Add(failMsg);
            await progress.WriteAsync(failMsg, ct);
            throw new AgentFailedException(agent.Name, agentResponse.ErrorMessage ?? "unknown error", agentResponse.FailureKind);
        }

        store.Set(new Artifact
        {
            Type = agent.OutputType,
            Content = agentResponse.Content,
            Author = agent.Name,
            Status = ArtifactStatus.Approved
        });

        var cost = agentResponse.Usage?.EstimatedCostUsd is { } c ? $" (~${c:F4})" : string.Empty;
        var doneMsg = $"✅ {agent.Name} completed in {agentResponse.Duration.TotalSeconds:F1}s{cost}";
        log.Add(doneMsg);
        await progress.WriteAsync(doneMsg, ct);

        if (agentResponse.Truncated)
        {
            var truncatedMsg = $"⚠️ {agent.Name} output hit the token limit and is incomplete";
            log.Add(truncatedMsg);
            await progress.WriteAsync(truncatedMsg, ct);
        }
    }

    /// <summary>
    /// Builds and tests the project; on failure sends the real errors to the Developer (and to QA when
    /// tests are involved) and checks again, up to the fix budget. Saves the outcome as the Build Report.
    /// </summary>
    /// <summary>The build check with its fix rounds: the result that stands, and the newest check attempted.</summary>
    private async Task<(BuildCheckResult Result, BuildCheckResult Latest)> RunBuildCheckAsync(
        OrchestratorRequest request, ArtifactStore store, List<TokenUsage> usage, List<string> history,
        StrongBox<bool> testsExpected, List<string> log, ChannelWriter<string> progress, CancellationToken ct)
    {
        // A request can lower the server's budget but not raise it: each round is a paid Developer call
        var budget = Math.Max(0, _config.BuildCheck.MaxFixAttempts);
        var maxFixes = Math.Clamp(request.MaxBuildFixAttempts ?? budget, 0, budget);
        BuildCheckResult? result = null;
        BuildCheckResult check;

        for (var attempt = 1; ; attempt++)
        {
            check = await CheckAsync(request, store, attempt, testsExpected, log, progress, ct);
            history.Add(check.Summary());
            // A revision that couldn't be checked doesn't wipe out the failure before it
            result = result is null ? check : Settle(result, check, "The revised code couldn't be checked");

            if (check.Status is BuildCheckStatus.Skipped or BuildCheckStatus.Passed) break;
            if (attempt > maxFixes || ShouldSkip(request, "developer"))
            {
                await Report(log, progress, maxFixes == 0
                    ? "⚠️ Build check failed and fixing is turned off — continuing with this version"
                    : $"⚠️ Still failing after {maxFixes} fix round(s) — continuing with the last version", ct);
                break;
            }

            var feedback = result.ToFeedback();
            await Report(log, progress, $"🔧 Fix round {attempt}: sending the build results back to the developer", ct);
            await RunAgent(usage, _developerAgent, store, log, progress,
                new AgentRequest
                {
                    Task = "The code you wrote was compiled and its tests were run for real, and it failed. Fix the causes " +
                           "in the source code. Output the complete implementation again, every file and not only the changed " +
                           "ones, with your Requirement Coverage section. If a failing test is itself wrong, don't bend the " +
                           "code to it: the QA engineer fixes the tests.",
                    Context = BuildContext(store, ArtifactType.Requirements, ArtifactType.Architecture,
                        ArtifactType.SourceCode, ArtifactType.TestResults),
                    PreviousFeedback = feedback
                }, ct);

            if (!ShouldSkip(request, "qa") && store.Has(ArtifactType.TestResults) && InvolvesTests(result, store, request.Requirement))
                await RunAgent(usage, _qaAgent, store, log, progress,
                    new AgentRequest
                    {
                        Task = "Your tests were compiled and run against the code, and the run failed; the developer has just " +
                               "revised the code. Update the tests so they compile and are correct for the current code. Output " +
                               "every test file again, including the test project file, with your Requirement Coverage section. " +
                               "Keep a test that exposes a real bug in the code; never weaken an assertion just to make it pass.",
                        Context = BuildContext(store, ArtifactType.Requirements, ArtifactType.SourceCode, ArtifactType.TestResults),
                        PreviousFeedback = feedback
                    }, ct);
        }

        SaveBuildReport(store, result, history);
        return (result, check);
    }

    private async Task<BuildCheckResult> CheckAsync(
        OrchestratorRequest request, ArtifactStore store, int attempt, StrongBox<bool> testsExpected,
        List<string> log, ChannelWriter<string> progress, CancellationToken ct)
    {
        var result = await _buildChecker!.CheckAsync(request.Requirement, store.SessionId, attempt, Contents(store),
            message => Report(log, progress, message, ct), ct);
        result = HoldToEarlierTests(result, testsExpected);
        await Report(log, progress, result.Summary(), ct);
        return result;
    }

    /// <summary>
    /// A check of a revision that dropped QA's test project can't pass with no tests run: once any check of the
    /// run expected tests, every later one does too. <paramref name="testsExpected"/> carries that across the run.
    /// </summary>
    public static BuildCheckResult HoldToEarlierTests(BuildCheckResult result, StrongBox<bool> testsExpected)
    {
        if (result.TestsExpected) testsExpected.Value = true;
        else if (testsExpected.Value && result.Status == BuildCheckStatus.Passed && result.TestsExecuted == 0)
            return result with
            {
                Status = BuildCheckStatus.TestsFailed,
                TestsExpected = true,
                Reason = "no tests ran: an earlier version had QA's test project, and this one doesn't"
            };
        return result;
    }

    /// <summary>
    /// The result that stands after <paramref name="next"/>: normally the newest. When it couldn't run, an
    /// earlier failure stands (a change nobody could check doesn't clear it), but an earlier pass doesn't:
    /// it was for files that have since changed, so the outcome is Skipped, with a note about the pass.
    /// </summary>
    public static BuildCheckResult Settle(BuildCheckResult last, BuildCheckResult next, string note)
    {
        if (next.Ran || !last.Ran) return next;
        if (last.Status != BuildCheckStatus.Passed)
            return last with
            {
                Reason = string.Join(" ", new[] { last.Reason, $"{note}: {next.Reason}." }.Where(r => !string.IsNullOrEmpty(r)))
            };
        return next with
        {
            Reason = $"{next.Reason}. An earlier version passed (attempt {last.Attempt}), but the current files weren't checked"
        };
    }

    private static void SaveBuildReport(ArtifactStore store, BuildCheckResult result, List<string> history) =>
        store.Set(new Artifact
        {
            Type = ArtifactType.BuildReport,
            Content = result.ToMarkdown(history),
            Author = "Build Check",
            Status = result.Status is BuildCheckStatus.BuildFailed or BuildCheckStatus.TestsFailed
                ? ArtifactStatus.Rejected : ArtifactStatus.Approved
        });

    private static Dictionary<ArtifactType, string> Contents(ArtifactStore store) =>
        store.All.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Content);

    /// <summary>Tests failed, or a compile error is in one of QA's files (paths as the build check staged them).</summary>
    public static bool InvolvesTests(BuildCheckResult result, ArtifactStore store, string requirement)
    {
        if (result.Status == BuildCheckStatus.TestsFailed) return true;
        var testFiles = BuildChecker.StagedFiles(requirement,
                new Dictionary<ArtifactType, string> { [ArtifactType.TestResults] = store.GetContent(ArtifactType.TestResults) })
            .Select(f => f.Path)
            .ToList();
        // "tests/A.cs(3,1): error ..." or "tests/A.csproj : error ...", not "tests/A.cs.bak"
        return result.Errors.Any(e => testFiles.Any(f =>
            e.StartsWith(f, StringComparison.OrdinalIgnoreCase) && e.Length > f.Length && e[f.Length] is '(' or ' ' or ':'));
    }

    private async Task PersistSessionAsync(ArtifactStore store, OrchestratorResponse response)
    {
        try
        {
            var record = new SessionRecord
            {
                SessionId = response.SessionId,
                Requirement = store.OriginalRequirement,
                StartedAt = store.StartedAt,
                CompletedAt = DateTime.UtcNow,
                Success = response.Success,
                Artifacts = response.Artifacts,
                AgentLog = response.AgentLog,
                TotalDuration = response.TotalDuration.ToString(),
                ErrorMessage = response.ErrorMessage,
                Usage = response.Usage,
                EstimatedCostUsd = response.EstimatedCostUsd,
                Requirements = response.Requirements,
                BuildCheck = response.BuildCheck
            };

            await _sessions.SaveAsync(record);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist session {SessionId} — pipeline result is unaffected", response.SessionId);
        }
    }

    private static Dictionary<string, string> BuildContext(ArtifactStore store, params ArtifactType[] types) =>
        types
            .Where(store.Has)
            .ToDictionary(t => t.ToString(), t => store.GetContent(t));

    private async Task ReportCostAsync(List<TokenUsage> usage, List<string> log, ChannelWriter<string> progress, CancellationToken ct)
    {
        var costMsg = CostSummary(usage);
        if (costMsg is null) return;

        _logger.LogInformation("{CostSummary}", costMsg);
        log.Add(costMsg);
        await progress.WriteAsync(costMsg, ct);
    }

    public static string? CostSummary(IReadOnlyCollection<TokenUsage> usage)
    {
        if (usage.Count == 0) return null;

        var total = usage.Sum(u => u.EstimatedCostUsd ?? 0m);
        return $"💰 Estimated API cost: ${total:F4} across {usage.Count} calls " +
               $"({usage.Sum(u => u.InputTokens):N0} input, {usage.Sum(u => u.OutputTokens):N0} output, " +
               $"{usage.Sum(u => u.CacheReadInputTokens):N0} cache-read, " +
               $"{usage.Sum(u => u.CacheCreationInputTokens):N0} cache-write tokens)";
    }

    private static async Task ReportRequirementsAsync(
        List<RequirementResult> results, List<string> log, ChannelWriter<string> progress, CancellationToken ct)
    {
        if (results.Count == 0) return;

        var counts = Enum.GetValues<RequirementStatus>()
            .Select(s => (Status: s, Count: results.Count(r => r.Status == s)))
            .Where(x => x.Count > 0)
            .Select(x => $"{x.Count} {x.Status.ToString().ToLowerInvariant()}");
        await Report(log, progress, $"📋 Requirement check: {string.Join(", ", counts)}", ct);

        foreach (var r in results)
        {
            var evidence = string.IsNullOrWhiteSpace(r.Evidence) ? string.Empty : $" — {r.Evidence}";
            await Report(log, progress,
                $"{RequirementTracking.StatusIcon(r.Status)} {r.Id} [{r.Kind.ToString().ToLowerInvariant()}] {r.Text}{evidence}", ct);
        }

        var failed = results.Count(r => r.Status == RequirementStatus.Failed);
        var manual = results.Where(r => r.Status == RequirementStatus.Manual).Select(r => r.Id).ToList();
        if (failed > 0)
            await Report(log, progress, $"⚠️ Finished with {failed} requirement(s) not met", ct);
        if (manual.Count > 0)
            await Report(log, progress, $"🖐️ Needs a manual step: {string.Join(", ", manual)}", ct);
        if (results.All(r => r.Status == RequirementStatus.Passed))
            await Report(log, progress, "✅ All requirements met", ct);
    }

    private static async Task Report(List<string> log, ChannelWriter<string> progress, string message, CancellationToken ct)
    {
        log.Add(message);
        await progress.WriteAsync(message, ct);
    }

    private static string CountByKind(IEnumerable<RequirementItem> checklist) =>
        string.Join(", ", checklist.GroupBy(i => i.Kind)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}"));

    public static string CoverageFeedback(IEnumerable<RequirementItem> missing) =>
        "Your output doesn't cover these requirements. Implement each one and list it in your " +
        "Requirement Coverage section; keep everything else as it is:\n" +
        string.Join("\n", missing.Select(m =>
            $"- {m.Id}: {m.Text}" + (string.IsNullOrWhiteSpace(m.Criterion) ? string.Empty : $" (acceptance: {m.Criterion})")));

    private static Dictionary<string, string> WithChecklist(List<RequirementItem>? checklist, Dictionary<string, string> context)
    {
        if (checklist is { Count: > 0 })
            context["RequirementChecklist"] = RequirementTracking.ToJson(checklist);
        return context;
    }

    private static readonly Regex FileHeader = new(@"^### File:\s*(.+)$", RegexOptions.Multiline | RegexOptions.Compiled);

    private static Dictionary<string, string> WithTestFileIndex(ArtifactStore store, Dictionary<string, string> context)
    {
        if (!store.Has(ArtifactType.TestResults)) return context;

        var files = FileHeader.Matches(store.GetContent(ArtifactType.TestResults))
            .Select(m => $"- {m.Groups[1].Value.Trim()}")
            .ToList();
        if (files.Count > 0)
            context["TestFiles"] = string.Join("\n", files);
        return context;
    }

    private static bool ShouldSkip(OrchestratorRequest request, string agentKey) =>
        request.SkipAgents.Contains(agentKey, StringComparer.OrdinalIgnoreCase);
}
