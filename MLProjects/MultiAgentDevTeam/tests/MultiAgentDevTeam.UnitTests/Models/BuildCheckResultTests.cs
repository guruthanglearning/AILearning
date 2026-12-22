using FluentAssertions;
using MultiAgentDevTeam.Shared.Models;
using Xunit;

namespace MultiAgentDevTeam.UnitTests.Models;

public class BuildCheckResultTests
{
    private static readonly BuildCheckResult Compile = new()
    {
        Status = BuildCheckStatus.BuildFailed,
        Attempt = 2,
        Target = "App.sln",
        Errors = ["src/App/Program.cs(3,5): error CS0103: The name 'x' does not exist"]
    };

    private static readonly BuildCheckResult FailingTests = new()
    {
        Status = BuildCheckStatus.TestsFailed,
        TestsTotal = 5, TestsPassed = 4, TestsFailed = 1,
        FailedTests = [new FailedTest("GreetingTests.Prints", "Expected Hello")],
        CoveragePercent = 72.34
    };

    [Fact]
    public void Summary_Skipped() =>
        BuildCheckResult.Skipped("Docker isn't running").Summary().Should().Be("🔨 Build check skipped: Docker isn't running");

    [Fact]
    public void Summary_BuildFailed_CountsErrors() =>
        Compile.Summary().Should().Be("🔨 Build check (attempt 2): ❌ build failed with 1 error(s)");

    [Fact]
    public void Summary_BuildFailedWithoutErrors_GivesTheReason() =>
        new BuildCheckResult { Status = BuildCheckStatus.BuildFailed, Reason = "restore didn't finish" }
            .Summary().Should().EndWith("❌ build failed: restore didn't finish");

    [Fact]
    public void Summary_TestsFailed_ShowsCountsAndCoverage() =>
        FailingTests.Summary().Should().Be("🔨 Build check (attempt 1): build ✅ · ❌ tests 4/5 passed (1 failed) · coverage 72.3%");

    [Fact]
    public void Summary_TestsFailedWithoutResults_GivesTheReason() =>
        new BuildCheckResult { Status = BuildCheckStatus.TestsFailed, Reason = "the tests didn't finish within 600s" }
            .Summary().Should().EndWith("❌ tests: the tests didn't finish within 600s");

    [Fact]
    public void Summary_TestsFailedWithResultsAndReason_ShowsBoth() =>
        (FailingTests with { Reason = "exited with code 1" }).Summary().Should().Contain("(1 failed) — exited with code 1");

    [Fact]
    public void Summary_AllSkipped_SaysSo() =>
        new BuildCheckResult { Status = BuildCheckStatus.Passed, TestsTotal = 3, TestsSkipped = 3 }
            .Summary().Should().EndWith("no tests ran (all 3 skipped)");

    [Fact]
    public void Summary_SomeSkipped_ShowsTheCount() =>
        new BuildCheckResult { Status = BuildCheckStatus.Passed, TestsTotal = 3, TestsPassed = 2, TestsSkipped = 1 }
            .Summary().Should().Contain("tests 2/3 passed (1 skipped)");

    [Fact]
    public void Summary_PassedWithANote_ShowsIt() =>
        new BuildCheckResult { Status = BuildCheckStatus.Passed, TestsTotal = 1, TestsPassed = 1, Reason = "not re-checked" }
            .Summary().Should().EndWith("tests 1/1 passed — not re-checked");

    [Fact]
    public void ToMarkdown_ListsOnlyTheFirstFailures_AndSaysSo() =>
        (FailingTests with { TestsFailed = 30, TestsTotal = 30 }).ToMarkdown().Should().Contain("## Failing tests (30 of 30, first 1 shown)");

    [Fact]
    public void Summary_Passed_WithNoTests() =>
        new BuildCheckResult { Status = BuildCheckStatus.Passed }.Summary().Should().Be("🔨 Build check (attempt 1): build ✅ · no tests ran");

    [Fact]
    public void Summary_ManyErrors_ShowsThatTheListWasCut() =>
        new BuildCheckResult { Status = BuildCheckStatus.BuildFailed, Errors = Enumerable.Repeat("e", BuildCheckResult.MaxListed).ToList() }
            .Summary().Should().Contain($"{BuildCheckResult.MaxListed}+ error(s)");

    [Fact]
    public void ToFeedback_ListsErrorsAndFailingTests()
    {
        var feedback = (Compile with { FailedTests = FailingTests.FailedTests, TestsFailed = 1, TestsTotal = 5 }).ToFeedback();

        feedback.Should().Contain("built and tested in a clean .NET SDK container")
            .And.Contain("- `src/App/Program.cs(3,5): error CS0103")
            .And.Contain("**GreetingTests.Prints**: Expected Hello");
    }

    [Fact]
    public void ToMarkdown_Skipped_SaysItWasNotCompiled() =>
        BuildCheckResult.Skipped("no Docker").ToMarkdown().Should()
            .Contain("**not** compiled or tested: no Docker").And.NotContain("| Status |");

    [Fact]
    public void ToMarkdown_HasTheTableAndHistory()
    {
        var md = FailingTests.ToMarkdown(["first", "second"]);

        md.Should().StartWith("# Build & Test Report")
            .And.Contain("| Status | ❌ Tests failed |")
            .And.Contain("| Tests | 4 passed, 1 failed, 0 skipped of 5 |")
            .And.Contain("| Line coverage | 72.3% |")
            .And.Contain("## Failing tests (1 of 5)")
            .And.Contain("## History\n- first\n- second");
    }

    [Fact]
    public void ToMarkdown_BuildFailed_ShowsTestsNotRun()
    {
        var md = (Compile with { Reason = "dotnet restore failed" }).ToMarkdown(["only one"]);

        md.Should().Contain("| Build | ❌ failed |")
            .And.Contain("| Tests | not run |")
            .And.Contain("| Line coverage | not measured |")
            .And.Contain("| Built | `App.sln` |")
            .And.Contain("Note: dotnet restore failed")
            .And.Contain("| Checks run | 1 |")
            .And.Contain("## History\n- only one");
    }

    [Fact]
    public void ToMarkdown_ChecksRunCountsEveryCheck_AndASkipKeepsTheHistory()
    {
        // An earlier failure (attempt 1) stands after two more checks; a skipped result still lists them all
        (Compile with { Attempt = 1 }).ToMarkdown(["attempt 1", "attempt 2", "attempt 3"]).Should().Contain("| Checks run | 3 |");
        BuildCheckResult.Skipped("the re-check couldn't run").ToMarkdown(["attempt 1: passed", "attempt 2: skipped"]).Should()
            .Contain("**not** compiled or tested").And.Contain("Checks run: 2").And.Contain("## History\n- attempt 1: passed\n- attempt 2: skipped");
    }

    [Fact]
    public void ToMarkdown_PassedWithoutTests() =>
        new BuildCheckResult { Status = BuildCheckStatus.Passed }.ToMarkdown().Should()
            .Contain("| Status | ✅ Passed |").And.Contain("| Tests | none ran |");

    [Fact]
    public void Ran_IsFalseOnlyWhenSkipped()
    {
        BuildCheckResult.Skipped("x").Ran.Should().BeFalse();
        Compile.Ran.Should().BeTrue();
    }

    // ── RequirementTracking.ApplyBuildCheck ─────────────────────────────────────

    private static readonly List<RequirementResult> Results =
    [
        new() { Id = "FR-1", Kind = RequirementKind.Code, Status = RequirementStatus.Passed, Evidence = "Program.cs" },
        new() { Id = "FR-2", Kind = RequirementKind.Test, Status = RequirementStatus.Unverified },
        new() { Id = "FR-3", Kind = RequirementKind.Action, Status = RequirementStatus.Manual },
        new() { Id = "FR-4", Kind = RequirementKind.Code, Status = RequirementStatus.Failed, Evidence = "missing" }
    ];

    [Fact]
    public void ApplyBuildCheck_BuildFailed_FailsCodeAndTestRequirements()
    {
        var applied = RequirementTracking.ApplyBuildCheck(Results, Compile);

        applied.Select(r => r.Status).Should().Equal(
            RequirementStatus.Failed, RequirementStatus.Failed, RequirementStatus.Manual, RequirementStatus.Failed);
        applied[0].Evidence.Should().StartWith("The project doesn't build (1 error(s), first: src/App/Program.cs")
            .And.EndWith("(Was: Program.cs)");
        applied[1].Evidence.Should().NotContain("Was:");
        applied[3].Evidence.Should().Be("missing", "an already failed requirement keeps its own reason");
    }

    [Fact]
    public void ApplyBuildCheck_BuildFailedWithoutErrors_UsesTheReason() =>
        RequirementTracking.ApplyBuildCheck(Results, new BuildCheckResult { Status = BuildCheckStatus.BuildFailed, Reason = "timed out" })[0]
            .Evidence.Should().StartWith("The project doesn't build (timed out)");

    [Fact]
    public void ApplyBuildCheck_NoTestsRan_FailsOnlyTestRequirements()
    {
        var applied = RequirementTracking.ApplyBuildCheck(Results, new BuildCheckResult { Status = BuildCheckStatus.Passed });

        applied[0].Status.Should().Be(RequirementStatus.Passed);
        applied[1].Status.Should().Be(RequirementStatus.Failed);
        applied[1].Evidence.Should().Be("No tests ran when the project was built and tested.");
    }

    [Fact]
    public void ApplyBuildCheck_BuildFailed_AlsoFailsManualCodeVerdicts()
    {
        List<RequirementResult> manual = [new() { Id = "FR-9", Kind = RequirementKind.Code, Status = RequirementStatus.Manual }];

        RequirementTracking.ApplyBuildCheck(manual, Compile)[0].Status.Should().Be(RequirementStatus.Failed);
    }

    [Fact]
    public void ApplyBuildCheck_AllTestsSkipped_FailsTestRequirements() =>
        RequirementTracking.ApplyBuildCheck(Results, new BuildCheckResult { Status = BuildCheckStatus.Passed, TestsTotal = 4, TestsSkipped = 4 })[1]
            .Status.Should().Be(RequirementStatus.Failed);

    [Fact]
    public void ApplyBuildCheck_FailingTests_AreLeftToTheVerifier() =>
        RequirementTracking.ApplyBuildCheck(Results, FailingTests).Should().BeEquivalentTo(Results);

    [Fact]
    public void ApplyBuildCheck_SkippedOrMissing_ChangesNothing()
    {
        RequirementTracking.ApplyBuildCheck(Results, null).Should().BeEquivalentTo(Results);
        RequirementTracking.ApplyBuildCheck(Results, BuildCheckResult.Skipped("off")).Should().BeEquivalentTo(Results);
    }
}
