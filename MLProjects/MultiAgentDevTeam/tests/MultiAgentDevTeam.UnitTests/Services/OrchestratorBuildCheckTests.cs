using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MultiAgentDevTeam.Orchestrator.Services;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Interfaces;
using MultiAgentDevTeam.Shared.Models;
using Xunit;

namespace MultiAgentDevTeam.UnitTests.Services;

/// <summary>The build-check phase: fix rounds, what each agent is sent, and how results reach the Verifier and the response.</summary>
public class OrchestratorBuildCheckTests
{
    private const string PmOutput = """
        ```requirements-checklist
        [{"id": "FR-1", "text": "Print Hello", "kind": "code"},
         {"id": "FR-2", "text": "Test it", "kind": "test"}]
        ```
        """;

    private const string VerifierOutput = """
        ```verification-results
        [{"id": "FR-1", "status": "passed", "evidence": "Program.cs"}, {"id": "FR-2", "status": "passed", "evidence": "tests"}]
        ```
        """;

    private const string QaOutput = "### File: tests/App.Tests/GreetingTests.cs\n```csharp\n// test\n```\n## Requirement Coverage\n- FR-2: GreetingTests";

    private static readonly BuildCheckResult Passed = new() { Status = BuildCheckStatus.Passed, TestsTotal = 2, TestsPassed = 2, CoveragePercent = 90 };
    private static readonly BuildCheckResult CompileError = new()
    {
        Status = BuildCheckStatus.BuildFailed,
        Errors = ["src/App/Program.cs(1,1): error CS0103: The name 'x' does not exist"]
    };
    private static readonly BuildCheckResult TestCompileError = new()
    {
        Status = BuildCheckStatus.BuildFailed,
        Errors = ["tests/App.Tests/GreetingTests.cs(4,2): error CS0246: The type 'Greeter' could not be found"]
    };
    private static readonly BuildCheckResult TestFailure = new()
    {
        Status = BuildCheckStatus.TestsFailed, TestsTotal = 2, TestsPassed = 1, TestsFailed = 1,
        FailedTests = [new FailedTest("GreetingTests.Prints", "Expected Hello")]
    };

    private readonly Mock<ISessionRepository> _sessions = new();
    private readonly List<AgentRequest> _developer = [];
    private readonly List<AgentRequest> _qa = [];
    private AgentRequest? _verifier;
    private readonly Queue<BuildCheckResult> _checks = new();
    private readonly List<int> _attempts = [];

    private static Mock<IAgent> Agent(ArtifactType type, string name, string content, Action<AgentRequest>? onRun = null)
    {
        var mock = new Mock<IAgent>();
        mock.Setup(a => a.Name).Returns(name);
        mock.Setup(a => a.OutputType).Returns(type);
        mock.Setup(a => a.RunAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentRequest r, CancellationToken _) =>
            {
                onRun?.Invoke(r);
                return AgentResponse.Ok(content, name, TimeSpan.Zero);
            });
        return mock;
    }

    private OrchestratorService Build(int maxFixes = 2, bool withChecker = true)
    {
        var agents = new List<IAgent>
        {
            Agent(ArtifactType.Requirements, "Product Manager", PmOutput).Object,
            Agent(ArtifactType.Architecture, "Architect", "arch").Object,
            Agent(ArtifactType.SourceCode, "Developer", "### File: src/App/Program.cs\n```csharp\n```\n## Requirement Coverage\n- FR-1: Program.cs",
                r => _developer.Add(r)).Object,
            Agent(ArtifactType.ReviewNotes, "Reviewer", "APPROVED").Object,
            Agent(ArtifactType.TestResults, "QA", QaOutput, r => _qa.Add(r)).Object,
            Agent(ArtifactType.SecurityReport, "Security", "ok").Object,
            Agent(ArtifactType.DeploymentConfig, "DevOps", "config").Object,
            Agent(ArtifactType.Documentation, "Docs", "readme").Object,
            Agent(ArtifactType.VerificationReport, "Acceptance Verifier", VerifierOutput, r => _verifier = r).Object
        };

        var checker = new Mock<IBuildChecker>();
        checker.Setup(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<ArtifactType, string>>(), It.IsAny<Func<string, Task>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Guid _, int attempt, IReadOnlyDictionary<ArtifactType, string> _, Func<string, Task>? progress, CancellationToken _) =>
            {
                _attempts.Add(attempt);
                if (progress is not null) await progress("⬇️ progress from the checker");
                var next = _checks.Count > 1 ? _checks.Dequeue() : _checks.Peek();
                return next with { Attempt = attempt };
            });

        var config = new AgentConfiguration { MaxReviewLoops = 3, BuildCheck = new BuildCheckOptions { MaxFixAttempts = maxFixes } };
        return new OrchestratorService(agents, Options.Create(config), _sessions.Object,
            NullLogger<OrchestratorService>.Instance, projectWriter: null, buildChecker: withChecker ? checker.Object : null);
    }

    private static OrchestratorRequest Request(int? maxFixes = null, params string[] skip) =>
        new() { Requirement = "Hello app", MaxBuildFixAttempts = maxFixes, SkipAgents = skip.ToList() };

    [Fact]
    public async Task PassingFirstTime_NeedsNoFixRound()
    {
        _checks.Enqueue(Passed);

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1);
        _developer.Should().HaveCount(1);
        _qa.Should().HaveCount(1);
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.Passed);
        response.AgentLog.Should().Contain("🔨 Build check (attempt 1): build ✅ · tests 2/2 passed · coverage 90.0%")
            .And.Contain("⬇️ progress from the checker");
        response.Artifacts["BuildReport"].Should().Contain("| Status | ✅ Passed |");
        response.Requirements.Should().OnlyContain(r => r.Status == RequirementStatus.Passed);
    }

    [Fact]
    public async Task SourceCompileError_GoesBackToTheDeveloperOnly()
    {
        _checks.Enqueue(CompileError);
        _checks.Enqueue(Passed);

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1, 2);
        _developer.Should().HaveCount(2);
        _qa.Should().HaveCount(1, "the error isn't in a test file");
        var fix = _developer[1];
        fix.Task.Should().Contain("compiled and its tests were run for real");
        fix.PreviousFeedback.Should().Contain("error CS0103");
        fix.Context.Keys.Should().Contain(["Requirements", "Architecture", "SourceCode", "TestResults"]);
        response.AgentLog.Should().Contain("🔧 Fix round 1: sending the build results back to the developer");
        response.Artifacts["BuildReport"].Should().Contain("## History").And.Contain("attempt 1").And.Contain("attempt 2");
        response.BuildCheck!.Attempt.Should().Be(2);
    }

    [Fact]
    public async Task TestCompileError_AlsoGoesToQa()
    {
        _checks.Enqueue(TestCompileError);
        _checks.Enqueue(Passed);

        await Build().RunAsync(Request());

        _qa.Should().HaveCount(2);
        _qa[1].PreviousFeedback.Should().Contain("CS0246");
        _qa[1].Task.Should().Contain("never weaken an assertion");
        _qa[1].Context.Keys.Should().Contain(["SourceCode", "TestResults"]);
    }

    [Fact]
    public async Task FailingTests_GoToTheDeveloperAndQa()
    {
        _checks.Enqueue(TestFailure);
        _checks.Enqueue(Passed);

        await Build().RunAsync(Request());

        _developer.Should().HaveCount(2);
        _qa.Should().HaveCount(2);
        _developer[1].PreviousFeedback.Should().Contain("GreetingTests.Prints");
    }

    [Fact]
    public async Task StillFailing_StopsAtTheFixBudget_AndFailsRequirements()
    {
        _checks.Enqueue(CompileError);

        var response = await Build(maxFixes: 2).RunAsync(Request());

        _attempts.Should().Equal(1, 2, 3);
        _developer.Should().HaveCount(3);
        response.Success.Should().BeTrue("the artifacts were still produced");
        response.AgentLog.Should().Contain("⚠️ Still failing after 2 fix round(s) — continuing with the last version");
        response.Requirements.Should().OnlyContain(r => r.Status == RequirementStatus.Failed);
        response.RequirementsMet.Should().BeFalse();
        response.Artifacts["BuildReport"].Should().Contain("❌ Build failed");
    }

    [Fact]
    public async Task RequestCanTurnFixingOff()
    {
        _checks.Enqueue(CompileError);

        var response = await Build(maxFixes: 2).RunAsync(Request(maxFixes: 0));

        _attempts.Should().Equal(1);
        _developer.Should().HaveCount(1);
        response.AgentLog.Should().Contain("⚠️ Build check failed and fixing is turned off — continuing with this version");
    }

    [Fact]
    public async Task SkippedDeveloper_MeansNoFixRound()
    {
        _checks.Enqueue(CompileError);

        await Build().RunAsync(Request(null, "developer"));

        _attempts.Should().BeEmpty("there's no source code to check");
    }

    [Fact]
    public async Task SkipBuild_SkipsTheCheck()
    {
        _checks.Enqueue(Passed);

        var response = await Build().RunAsync(Request(null, "build"));

        _attempts.Should().BeEmpty();
        response.BuildCheck.Should().BeNull();
        response.Artifacts.Should().NotContainKey("BuildReport");
        _verifier!.Context.Should().NotContainKey("BuildCheck");
    }

    [Fact]
    public async Task NoChecker_LeavesTheBuildCheckOut()
    {
        var response = await Build(withChecker: false).RunAsync(Request());

        response.BuildCheck.Should().BeNull();
        _verifier!.Context.Should().NotContainKey("BuildCheck");
    }

    [Fact]
    public async Task Skipped_IsReportedAndStillGivenToTheVerifier()
    {
        _checks.Enqueue(BuildCheckResult.Skipped("Docker isn't running"));

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1);
        response.AgentLog.Should().Contain("🔨 Build check skipped: Docker isn't running");
        _verifier!.Context["BuildCheck"].Should().Contain("**not** compiled or tested");
        response.Requirements.Should().OnlyContain(r => r.Status == RequirementStatus.Passed);
    }

    [Fact]
    public async Task Verifier_GetsTheBuildReport()
    {
        _checks.Enqueue(TestFailure);

        await Build(maxFixes: 0).RunAsync(Request());

        _verifier!.Context["BuildCheck"].Should().Contain("## Failing tests (1 of 2)").And.Contain("GreetingTests.Prints");
    }

    [Fact]
    public async Task PassingWithNoTests_FailsTestRequirements()
    {
        _checks.Enqueue(new BuildCheckResult { Status = BuildCheckStatus.Passed });

        var response = await Build().RunAsync(Request());

        response.Requirements.Single(r => r.Id == "FR-1").Status.Should().Be(RequirementStatus.Passed);
        response.Requirements.Single(r => r.Id == "FR-2").Status.Should().Be(RequirementStatus.Failed);
    }

    [Fact]
    public async Task SavedSession_CarriesTheBuildCheck()
    {
        _checks.Enqueue(Passed);
        SessionRecord? saved = null;
        _sessions.Setup(s => s.SaveAsync(It.IsAny<SessionRecord>(), It.IsAny<CancellationToken>()))
            .Callback((SessionRecord r, CancellationToken _) => saved = r)
            .Returns(Task.CompletedTask);

        await Build().RunAsync(Request());

        saved!.BuildCheck!.Status.Should().Be(BuildCheckStatus.Passed);
    }
}
