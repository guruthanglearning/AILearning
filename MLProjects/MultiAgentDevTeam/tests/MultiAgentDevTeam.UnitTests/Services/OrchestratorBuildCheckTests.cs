using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System.Runtime.CompilerServices;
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
    private string _devOps = "config";
    private bool _fingerprints;
    // Each Developer run outputs different code, as a real revision would
    private bool _reviseCode;
    private int _developerRuns;

    private static Mock<IAgent> Agent(ArtifactType type, string name, string content, Action<AgentRequest>? onRun = null) =>
        Agent(type, name, () => content, onRun);

    private static Mock<IAgent> Agent(ArtifactType type, string name, Func<string> content, Action<AgentRequest>? onRun = null)
    {
        var mock = new Mock<IAgent>();
        mock.Setup(a => a.Name).Returns(name);
        mock.Setup(a => a.OutputType).Returns(type);
        mock.Setup(a => a.RunAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentRequest r, CancellationToken _) =>
            {
                onRun?.Invoke(r);
                return AgentResponse.Ok(content(), name, TimeSpan.Zero);
            });
        return mock;
    }

    private OrchestratorService Build(int maxFixes = 2, bool withChecker = true)
    {
        var agents = new List<IAgent>
        {
            Agent(ArtifactType.Requirements, "Product Manager", PmOutput).Object,
            Agent(ArtifactType.Architecture, "Architect", "arch").Object,
            Agent(ArtifactType.SourceCode, "Developer",
                () => $"### File: src/App/Program.cs\n```csharp\n{(_reviseCode ? $"// revision {++_developerRuns}" : "")}\n```\n## Requirement Coverage\n- FR-1: Program.cs",
                r => _developer.Add(r)).Object,
            Agent(ArtifactType.ReviewNotes, "Reviewer", "APPROVED").Object,
            Agent(ArtifactType.TestResults, "QA", QaOutput, r => _qa.Add(r)).Object,
            Agent(ArtifactType.SecurityReport, "Security", "ok").Object,
            Agent(ArtifactType.DeploymentConfig, "DevOps", _devOps).Object,
            Agent(ArtifactType.Documentation, "Docs", "readme").Object,
            Agent(ArtifactType.VerificationReport, "Acceptance Verifier", VerifierOutput, r => _verifier = r).Object
        };

        var checker = new Mock<IBuildChecker>();
        checker.Setup(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyDictionary<ArtifactType, string>>(), It.IsAny<Func<string, Task>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string requirement, Guid _, int attempt, IReadOnlyDictionary<ArtifactType, string> artifacts, Func<string, Task>? progress, CancellationToken _) =>
            {
                _attempts.Add(attempt);
                if (progress is not null) await progress("⬇️ progress from the checker");
                var next = _checks.Count > 1 ? _checks.Dequeue() : _checks.Peek();
                return next with
                {
                    Attempt = attempt,
                    InputFingerprint = _fingerprints ? BuildChecker.Fingerprint(requirement, artifacts) : null
                };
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
    public async Task RequestCantRaiseTheServersBudget()
    {
        _checks.Enqueue(CompileError);

        await Build(maxFixes: 1).RunAsync(Request(maxFixes: 50));

        _attempts.Should().Equal(1, 2);
    }

    [Fact]
    public async Task RevisionThatCantBeChecked_KeepsTheEarlierFailure()
    {
        _checks.Enqueue(CompileError);
        _checks.Enqueue(BuildCheckResult.Skipped("the generated code has no .csproj project file to build"));

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1, 2);
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.BuildFailed);
        response.BuildCheck.Reason.Should().Contain("The revised code couldn't be checked: the generated code has no .csproj");
        response.Requirements.Should().OnlyContain(r => r.Status == RequirementStatus.Failed);
    }

    [Fact]
    public async Task DevOpsChangingBuildFiles_ChecksTheFinalProjectAgain()
    {
        _fingerprints = true;
        _devOps = "### File: Directory.Build.props\n```xml\n<Project><PropertyGroup><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>\n```\n";
        _checks.Enqueue(Passed);
        _checks.Enqueue(CompileError);

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1, 2);
        _developer.Should().HaveCount(1, "the re-check only reports; there's no fix round after DevOps");
        response.AgentLog.Should().Contain("🔨 DevOps changed build files, so the final project is checked again");
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.BuildFailed);
        response.Artifacts["BuildReport"].Should().Contain("## History");
    }

    [Fact]
    public async Task DevOpsAddingOnlyDeploymentFiles_NeedsNoRecheck()
    {
        _fingerprints = true;
        _devOps = "### File: Dockerfile\n```\nFROM mcr.microsoft.com/dotnet/aspnet:10.0\n```\n";
        _checks.Enqueue(Passed);

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1);
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.Passed);
    }

    [Fact]
    public async Task RecheckThatCantRun_DropsTheEarlierPass()
    {
        _fingerprints = true;
        _devOps = "### File: NuGet.Config\n```xml\n<configuration />\n```\n";
        _checks.Enqueue(Passed);
        _checks.Enqueue(BuildCheckResult.Skipped("NuGet.Config sets its own NuGet sources"));

        var response = await Build().RunAsync(Request());

        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.Skipped, "the pass was for files DevOps has since changed");
        response.BuildCheck.Reason.Should().Contain("NuGet.Config sets its own NuGet sources")
            .And.Contain("An earlier version passed (attempt 1), but the current files weren't checked");
        response.Artifacts["BuildReport"].Should().Contain("**not** compiled or tested");
        _verifier!.Context["BuildCheck"].Should().Contain("**not** compiled or tested");
    }

    [Fact]
    public async Task RevisionThatCantBeChecked_NeedsNoRecheckWhenDevOpsChangesNothingBuilt()
    {
        _fingerprints = true;
        _reviseCode = true;
        _devOps = "### File: Dockerfile\n```\nFROM mcr.microsoft.com/dotnet/aspnet:10.0\n```\n";
        _checks.Enqueue(CompileError);
        _checks.Enqueue(BuildCheckResult.Skipped("Docker went away"));

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal([1, 2], "the revised code was the last thing checked, and DevOps didn't change it");
        response.AgentLog.Should().NotContain("🔨 DevOps changed build files, so the final project is checked again");
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.BuildFailed, "an earlier failure outlives an unchecked revision");
    }

    [Fact]
    public async Task RecheckAfterAnUncheckedRevision_TakesTheNextAttemptNumber()
    {
        _fingerprints = true;
        _reviseCode = true;
        _devOps = "### File: Directory.Build.props\n```xml\n<Project />\n```\n";
        _checks.Enqueue(CompileError);
        _checks.Enqueue(BuildCheckResult.Skipped("Docker went away"));
        _checks.Enqueue(Passed);

        var response = await Build().RunAsync(Request());

        _attempts.Should().Equal(1, 2, 3);
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.Passed);
    }

    [Fact]
    public void Settle_KeepsTheNewestResultThatRan()
    {
        OrchestratorService.Settle(CompileError, Passed, "n").Should().Be(Passed);
        OrchestratorService.Settle(BuildCheckResult.Skipped("a"), BuildCheckResult.Skipped("b"), "n").Reason.Should().Be("b");
    }

    [Fact]
    public void Settle_KeepsAFailureWithItsOwnFingerprint()
    {
        var failed = CompileError with { InputFingerprint = "checked" };

        var settled = OrchestratorService.Settle(failed, BuildCheckResult.Skipped("no Docker") with { InputFingerprint = "unchecked" }, "Revised");

        settled.Status.Should().Be(BuildCheckStatus.BuildFailed);
        settled.InputFingerprint.Should().Be("checked");
        settled.Reason.Should().Be("Revised: no Docker.");
    }

    [Theory]
    [InlineData(@"D:\Temp\App\tests\App.Tests\GreetingTests.cs", "tests/App.Tests/GreetingTests.cs(4,2): error CS0246: x", true)]
    [InlineData("tests/App.Tests/GreetingTests.cs", "tests/App.Tests/GreetingTests.csx(4,2): error CS0246: x", false)]
    [InlineData("tests/App.Tests/App.Tests.csproj", "tests/App.Tests/App.Tests.csproj : error NU1101: x", true)]
    [InlineData("tests/App.Tests/GreetingTests.cs", "src/App/Program.cs(1,1): error CS0103: x", false)]
    public void InvolvesTests_MatchesQaFilesAsStaged(string qaPath, string error, bool expected)
    {
        var store = new ArtifactStore();
        store.Set(new Artifact { Type = ArtifactType.TestResults, Content = $"### File: {qaPath}\n```csharp\n// t\n```\n" });
        var result = new BuildCheckResult { Status = BuildCheckStatus.BuildFailed, Errors = [error] };

        OrchestratorService.InvolvesTests(result, store, @"Build it in D:\Temp\App").Should().Be(expected);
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
    public async Task ARevisionThatDropsTheTestProject_CantPassWithoutTests()
    {
        // QA's tests fail; the next version has no test project and so runs no tests
        _checks.Enqueue(TestFailure with { TestsExpected = true });
        _checks.Enqueue(new BuildCheckResult { Status = BuildCheckStatus.Passed });

        var response = await Build().RunAsync(Request(maxFixes: 1));

        _attempts.Should().Equal(1, 2);
        response.BuildCheck!.Status.Should().Be(BuildCheckStatus.TestsFailed);
        response.BuildCheck.Reason.Should().Contain("an earlier version had QA's test project");
        response.Requirements.Should().Contain(r => r.Kind == RequirementKind.Test && r.Status == RequirementStatus.Failed);
    }

    [Fact]
    public void HoldToEarlierTests_OnlyChangesAPassWithNoTestsAfterTestsWereExpected()
    {
        var expected = new StrongBox<bool>();
        var noTests = new BuildCheckResult { Status = BuildCheckStatus.Passed };

        OrchestratorService.HoldToEarlierTests(noTests, expected).Should().Be(noTests, "nothing expected tests yet");
        OrchestratorService.HoldToEarlierTests(Passed with { TestsExpected = true }, expected).Status.Should().Be(BuildCheckStatus.Passed);
        expected.Value.Should().BeTrue();
        OrchestratorService.HoldToEarlierTests(Passed, expected).Status.Should().Be(BuildCheckStatus.Passed, "tests ran");
        OrchestratorService.HoldToEarlierTests(CompileError, expected).Should().Be(CompileError);
        OrchestratorService.HoldToEarlierTests(noTests, expected).Status.Should().Be(BuildCheckStatus.TestsFailed);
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
