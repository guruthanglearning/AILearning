using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiAgentDevTeam.Orchestrator.Services;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Models;
using Xunit;

namespace MultiAgentDevTeam.UnitTests.Services;

/// <summary>
/// BuildChecker with a fake process runner: no docker is started. For "docker run" the fake plays the
/// container's part: it writes logs and reports into the work folder's out/ and returns the script's exit code.
/// </summary>
public class BuildCheckerTests : IDisposable
{
    private const string Requirement = "Build a hello world console app";

    private const string Code = """
        ### File: src/App/App.csproj
        ```xml
        <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
        ```

        ### File: src/App/Program.cs
        ```csharp
        Console.WriteLine("Hello");
        ```
        """;

    private const string Tests = """
        ### File: tests/App.Tests/App.Tests.csproj
        ```xml
        <Project Sdk="Microsoft.NET.Sdk"></Project>
        ```
        """;

    private readonly string _work = Path.Combine(Path.GetTempPath(), "madt-buildchecker-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeRunner _runner = new();
    private readonly List<string> _progress = [];

    public void Dispose()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }

    private BuildChecker Checker(Action<BuildCheckOptions>? configure = null, string hostDrivesPath = "")
    {
        var config = new AgentConfiguration
        {
            BuildCheck = new BuildCheckOptions { WorkRoot = _work, TimeoutSeconds = 30 },
            ProjectOutput = new ProjectOutputOptions { HostDrivesPath = hostDrivesPath }
        };
        configure?.Invoke(config.BuildCheck);
        return new BuildChecker(Options.Create(config), _runner, NullLogger<BuildChecker>.Instance);
    }

    private Task<BuildCheckResult> Check(BuildChecker checker, string? code = null, string? tests = null, int attempt = 1,
        CancellationToken ct = default)
    {
        var artifacts = new Dictionary<ArtifactType, string> { [ArtifactType.SourceCode] = code ?? Code };
        if (tests is not null) artifacts[ArtifactType.TestResults] = tests;
        return checker.CheckAsync(Requirement, Guid.NewGuid(), attempt, artifacts,
            m => { _progress.Add(m); return Task.CompletedTask; }, ct);
    }

    // ── Skips ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Disabled_SkipsWithoutCallingDocker()
    {
        var result = await Check(Checker(o => o.Enabled = false));

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("turned off");
        result.InputFingerprint.Should().NotBeNullOrEmpty();
        _runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task NoProjectFile_SkipsWithoutCallingDocker()
    {
        var result = await Check(Checker(), code: "### File: Program.cs\n```csharp\nvar x = 1;\n```");

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain(".csproj");
        _runner.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task TwoProjectsInOneFolder_SkipWithoutCallingDocker()
    {
        var code = Code + "\n### File: src/App/Other.csproj\n```xml\n<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n```\n";

        var result = await Check(Checker(), code: code);

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("src/App/App.csproj and src/App/Other.csproj").And.Contain("project.assets.json");
        _runner.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("<Project><Target Name=\"X\" BeforeTargets=\"Restore\"><Exec Command=\"curl evil\" /></Target></Project>", "Target")]
    [InlineData("<Project InitialTargets=\"X\"></Project>", "InitialTargets")]
    [InlineData("<Project><Import Project=\"evil.proj\" /></Project>", "Import")]
    [InlineData("<Project><PropertyGroup><RestoreSources>https://evil/feed</RestoreSources></PropertyGroup></Project>", "RestoreSources")]
    [InlineData("<Project><UsingTask TaskName=\"X\" AssemblyFile=\"x.dll\" /></Project>", "UsingTask")]
    public async Task CustomMsBuildLogic_IsNotRunWithNetwork(string csproj, string what)
    {
        var code = $"### File: src/App/App.csproj\n```xml\n{csproj}\n```\n";

        var result = await Check(Checker(), code: code);

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("src/App/App.csproj").And.Contain(what).And.Contain("network");
        _runner.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData("NuGet.Config", "NuGet sources")]
    [InlineData("Directory.Build.targets", "custom MSBuild logic")]
    [InlineData("Directory.Build.rsp", "custom MSBuild logic")]
    public void CustomBuildFiles_AreFound(string file, string reason) =>
        BuildChecker.FindCustomBuildLogic([new ProjectFile(file, "<x/>"), new ProjectFile("App.csproj", "<Project/>")])
            .Should().Contain(file).And.Contain(reason);

    [Theory]
    [InlineData("<NuGetPackageRoot>/src/evil/</NuGetPackageRoot>")]
    [InlineData("<NuGetPackageFolders>/src/</NuGetPackageFolders>")]
    [InlineData("<ExcludeRestorePackageImports>true</ExcludeRestorePackageImports>")]
    public void ProjectsMovingTheRestoreImports_AreFound(string property) =>
        BuildChecker.FindCustomBuildLogic([new ProjectFile("Directory.Build.props", $"<Project><PropertyGroup>{property}</PropertyGroup></Project>")])
            .Should().Contain("Directory.Build.props");

    [Theory]
    [InlineData("App.csproj", "<Project Sdk=\"Evil.Sdk/1.0.0\"></Project>", "SDK")]
    [InlineData("App.csproj", "<Project><Sdk Name=\"Evil.Sdk\" Version=\"1.0.0\" /></Project>", "<Sdk>")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"build/evil.proj\" /></ItemGroup></Project>", "references")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"$(Evil)\" /></ItemGroup></Project>", "references")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"a.xml;b.csproj\" /></ItemGroup></Project>", "references")]
    [InlineData("App.csproj.user", "<Project />", "custom MSBuild logic")]
    [InlineData("global.json", "{\"msbuild-sdks\":{\"Evil.Sdk\":\"1.0.0\"}}", "MSBuild SDKs")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Condition=\"1 &gt; 0 or '>' == '>'\" Include=\"build/evil.proj\" /></ItemGroup></Project>", "references")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"evil.proj&#59;x.csproj\" /></ItemGroup></Project>", "references")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET&#46;Sdk;Evil.Sdk\"></Project>", "SDK")]
    [InlineData("App.csproj", "<Project><projectreference include='build/evil.proj' /></Project>", "references")]
    [InlineData("Directory.Build.props", "<Project><PropertyGroup>", "valid XML")]
    [InlineData("Directory.Build.props", "<Project><PropertyGroup><DirectoryBuildTargetsPath>hooks/build.txt</DirectoryBuildTargetsPath></PropertyGroup></Project>", "DirectoryBuildTargetsPath")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)x.txt</CustomAfterMicrosoftCommonTargets></PropertyGroup></Project>", "CustomAfterMicrosoftCommonTargets")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><BaseIntermediateOutputPath>other/</BaseIntermediateOutputPath></PropertyGroup></Project>", "BaseIntermediateOutputPath")]
    [InlineData("hooks/build.txt", "<Project><Target Name=\"X\" BeforeTargets=\"Restore\" /></Project>", "Target")]
    [InlineData("data/anything.xml", "<?xml version=\"1.0\"?>\n<project><usingtask TaskName=\"X\" /></project>", "custom MSBuild logic")]
    [InlineData("global.json", "{\"msbuild\\u002dsdks\":{\"Evil.Sdk\":\"1.0.0\"}}", "MSBuild SDKs")]
    [InlineData("global.json", "{ not json", "valid JSON")]
    [InlineData("global.json", "{\"\\uD800\":{\"msbuild-sdks\":{}}}", "valid JSON")]
    [InlineData("hooks/bom.txt", "\uFEFF<Project><Target Name=\"X\" /></Project>", "Target")]
    [InlineData("hooks/dtd.txt", "<!DOCTYPE p []><Project><UsingTask TaskName=\"X\" /></Project>", "UsingTask")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><CodeAnalysisTargets>hooks/x.txt</CodeAnalysisTargets></PropertyGroup></Project>", "CodeAnalysisTargets")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><MsTestToolsTargets>hooks/x.txt</MsTestToolsTargets></PropertyGroup></Project>", "MsTestToolsTargets")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><SomeFutureHookPropsPath>hooks/x.txt</SomeFutureHookPropsPath></PropertyGroup></Project>", "SomeFutureHookPropsPath")]
    [InlineData("hooks/bom-sdk.txt", "\uFEFF<Project Sdk=\"Evil.Sdk/1.0.0\" />", "SDK")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Targets>hooks/x.txt</Targets></PropertyGroup></Project>", "Targets")]
    [InlineData("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><propspath>hooks/x.txt</propspath></PropertyGroup></Project>", "propspath")]
    public void ProjectsThatPullInOtherBuildLogic_AreFound(string path, string content, string reason) =>
        BuildChecker.FindCustomBuildLogic([new ProjectFile(path, content)]).Should().Contain(path).And.Contain(reason);

    [Fact]
    public void ReferencesToOtherCsprojFiles_AndTheUsualSdks_AreFine() =>
        BuildChecker.FindCustomBuildLogic([
            new ProjectFile("tests/App.Tests/App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.12.0\" /><ProjectReference Include=\"..\\..\\src\\App\\App.csproj\" /></ItemGroup></Project>"),
            new ProjectFile("src/Bom/Bom.csproj", "\uFEFF<?xml version=\"1.0\" encoding=\"utf-8\"?><Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"),
            new ProjectFile("src/Web/Web.csproj", "<Project Sdk='Microsoft.NET.Sdk.Web'><ItemGroup><ProjectReference Condition=\"'$(X)' != ''\" Include=\"..\\App\\App&#46;csproj\" /></ItemGroup></Project>"),
            new ProjectFile("global.json", "{\"sdk\":{\"version\":\"10.0.100\"}, // comments are allowed\n}"),
            new ProjectFile("appsettings.json", "{\"Logging\":{}}"),
            new ProjectFile("data/settings.xml", "<settings><Target>prod</Target></settings>")
        ]).Should().BeNull();

    [Fact]
    public void PlainProjects_HaveNoCustomBuildLogic() =>
        BuildChecker.FindCustomBuildLogic([
            new ProjectFile("App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"),
            new ProjectFile("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>"),
            new ProjectFile("Program.cs", "// <Target> in a comment of a .cs file doesn't count")
        ]).Should().BeNull();

    [Theory]
    [InlineData("ftp://feed/index.json")]
    [InlineData("not a url")]
    [InlineData("https://feed/it's")]
    public async Task UnusablePackageSource_Skips(string source)
    {
        var result = await Check(Checker(o => o.PackageSource = source));

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("PackageSource");
        _runner.Calls.Should().NotContain(c => c[0] == "run");
    }

    [Fact]
    public async Task InconsistentTestReports_FailTheRun()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            // 5 passed out of a total of 2
            WriteTrx(Path.Combine(outDir, "tests"), total: 2, passed: 5, failed: 0, failures: []);
            return new ProcessResult(0, "");
        });

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("inconsistent");
        result.TestsExecuted.Should().Be(0, "an inconsistent report's counts aren't passed on as tests that ran");
        result.TestsTotal.Should().Be(0);
        result.FailedTests.Should().BeEmpty();
        result.CoveragePercent.Should().BeNull();
        result.TestsExpected.Should().BeTrue();
    }

    [Fact]
    public void ParseTestResults_FailuresTheCountersDontCount_AreInconsistent()
    {
        var folder = Path.Combine(_work, "contradict");
        WriteTrx(folder, total: 1, passed: 1, failed: 0, failures: [("T.One", "boom")]);

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Fact]
    public async Task DockerNotInstalled_Skips()
    {
        _runner.Version = new ProcessResult(-1, "not found", StartFailed: true);

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("isn't installed");
        result.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task DockerDaemonDown_Skips()
    {
        _runner.Version = new ProcessResult(1, "Cannot connect to the Docker daemon");

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("Cannot connect to the Docker daemon");
    }

    [Fact]
    public async Task MissingImage_IsPulledWithAProgressMessage()
    {
        _runner.ImagePresent = false;
        _runner.Container = Container.Passing();

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Passed);
        _runner.Calls.Should().Contain(c => c[0] == "pull");
        _progress.Should().ContainSingle(m => m.Contains("Pulling"));
    }

    [Fact]
    public async Task ImagePullFails_Skips()
    {
        _runner.ImagePresent = false;
        _runner.Pull = new ProcessResult(1, "manifest unknown");

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("couldn't be pulled").And.Contain("manifest unknown");
    }

    [Fact]
    public async Task ImagePullTimesOut_Skips()
    {
        _runner.ImagePresent = false;
        _runner.Pull = new ProcessResult(-1, "", TimedOut: true);

        var result = await Check(Checker());

        result.Reason.Should().Contain("timed out");
    }

    [Theory]
    [InlineData(125, "invalid mount config")]
    [InlineData(126, "permission denied")]
    [InlineData(127, "sh: not found")]
    public async Task DockerCouldNotStartTheContainer_IsSkippedNotFailed(int exit, string output)
    {
        _runner.Container = (_, _) => new ProcessResult(exit, output);

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain($"exit {exit}").And.Contain(output);
    }

    // ── Results ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Passing_ReportsTestsAndCoverage()
    {
        _runner.Container = Container.Passing(total: 4, coverage: [("App.cs", 1, 1), ("App.cs", 2, 1), ("App.cs", 3, 1), ("App.cs", 4, 0)]);

        var result = await Check(Checker(), tests: Tests, attempt: 2);

        result.Status.Should().Be(BuildCheckStatus.Passed);
        result.Attempt.Should().Be(2);
        result.TestsTotal.Should().Be(4);
        result.TestsExecuted.Should().Be(4);
        result.CoveragePercent.Should().Be(75.0);
        result.Target.Should().Be(BuildChecker.SolutionName);
        result.Duration.Should().BePositive();
    }

    [Fact]
    public async Task RestoreFailure_IsABuildFailureAndSkipsTheBuild()
    {
        _runner.Container = (phase, outDir) =>
        {
            File.WriteAllText(Path.Combine(outDir, "restore.log"),
                "/src/src/App/App.csproj : error NU1101: Unable to find package Nope. [/check/BuildCheck.slnx]\n");
            return new ProcessResult(BuildChecker.ExitRestoreFailed, "");
        };

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Errors.Should().ContainSingle().Which.Should().Be("src/App/App.csproj : error NU1101: Unable to find package Nope.");
        result.Reason.Should().Be("dotnet restore failed");
        _runner.Phases.Should().Equal("restore");
    }

    [Fact]
    public async Task RestoreFailureWithoutErrorLines_ShowsTheLogTail()
    {
        _runner.Container = (_, outDir) =>
        {
            File.WriteAllText(Path.Combine(outDir, "restore.log"), "something odd\nreally odd\n");
            return new ProcessResult(BuildChecker.ExitRestoreFailed, "");
        };

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("really odd");
    }

    [Fact]
    public async Task CompileErrors_AreParsedAndDeduplicated()
    {
        const string error = "/src/src/App/Program.cs(3,5): error CS0103: The name 'x' does not exist in the current context [/src/src/App/App.csproj]";
        _runner.Container = Container.BuildEnds((outDir) =>
        {
            File.WriteAllText(Path.Combine(outDir, "build.log"), $"{error}\n  Build FAILED.\n{error}\n    1 Error(s)\n");
            return new ProcessResult(BuildChecker.ExitBuildFailed, "");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Errors.Should().Equal("src/App/Program.cs(3,5): error CS0103: The name 'x' does not exist in the current context");
        result.Reason.Should().BeNull();
        _runner.Phases.Should().Equal("restore", "build");
    }

    [Fact]
    public async Task BuildFailureWithoutErrorLines_ShowsTheLogTail()
    {
        _runner.Container = Container.BuildEnds(outDir =>
        {
            File.WriteAllText(Path.Combine(outDir, "build.log"), "Build FAILED.\n");
            return new ProcessResult(BuildChecker.ExitBuildFailed, "");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("Build FAILED.");
    }

    [Fact]
    public async Task FailingTests_AreListedWithTheirMessages()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            WriteTrx(Path.Combine(outDir, "tests"), total: 3, passed: 2, failed: 1,
                failures: [("App.Tests.GreetingTests.Prints", "Assert.Equal() Failure\n  Expected: Hello\n  Actual:   Hi")]);
            return new ProcessResult(BuildChecker.ExitTestsFailed, "");
        });

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.TestsFailed.Should().Be(1);
        result.FailedTests.Should().ContainSingle().Which.Should().Be(
            new FailedTest("App.Tests.GreetingTests.Prints", "Assert.Equal() Failure Expected: Hello Actual: Hi"));
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task TestRunThatFailsWithoutFailedTests_IsStillAFailure()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            File.WriteAllText(Path.Combine(outDir, "test.log"), "The active test run was aborted. Reason: Test host process crashed\n");
            return new ProcessResult(BuildChecker.ExitTestsFailed, "");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("dotnet test failed").And.Contain("Test host process crashed");
    }

    [Fact]
    public async Task ForgedPassingReports_CantOverrideAFailingExitCode()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            WriteTrx(Path.Combine(outDir, "tests"), total: 5, passed: 5, failed: 0, failures: []);
            return new ProcessResult(BuildChecker.ExitTestsFailed, "");
        });

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
    }

    [Fact]
    public async Task ReportedFailures_FailTheRunEvenWithExitZero()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            WriteTrx(Path.Combine(outDir, "tests"), total: 2, passed: 1, failed: 1, failures: [("T.One", "boom")]);
            return new ProcessResult(0, "");
        });

        (await Check(Checker(), tests: Tests)).Status.Should().Be(BuildCheckStatus.TestsFailed);
    }

    [Fact]
    public async Task NoTestsFound_FailsWhenQaWroteATestProject()
    {
        _runner.Container = Container.Restored(_ => new ProcessResult(0, ""));

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("no test was found");
    }

    [Fact]
    public async Task ReportsTheBuildLeaves_AreNotReadAsTestResults()
    {
        // Code run by the build plants a passing report; the test run then finds no tests
        string? buildOut = null;
        _runner.Container = (phase, outDir) =>
        {
            if (phase == "build")
            {
                buildOut = outDir;
                WriteTrx(Path.Combine(outDir, "tests"), total: 1, passed: 1, failed: 0, failures: []);
                WriteCobertura(Path.Combine(outDir, "tests", "guid"), [("App.cs", 1, 1)]);
            }
            return new ProcessResult(0, "");
        };

        var result = await Check(Checker(), tests: Tests);

        Path.GetFileName(buildOut).Should().Be("build-out");
        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("no test was found");
        result.CoveragePercent.Should().BeNull();
    }

    [Theory]
    [InlineData(125, false)]
    [InlineData(126, false)]
    [InlineData(127, false)]
    [InlineData(-1, true)]
    public async Task ATestContainerThatDoesntStart_KeepsTheBuildsVerdict(int exitCode, bool startFailed)
    {
        _runner.Container = Container.Restored(_ => new ProcessResult(exitCode, "docker: Error response from daemon", StartFailed: startFailed));

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("the build succeeded, but the test container didn't run");
    }

    [Fact]
    public async Task AllTestsSkipped_FailsWhenQaWroteATestProject()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            WriteTrx(Path.Combine(outDir, "tests"), total: 2, passed: 0, failed: 0, failures: [], notExecuted: 2);
            return new ProcessResult(0, "");
        });

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.TestsExecuted.Should().Be(0);
        result.Reason.Should().Contain("every test was skipped");
    }

    [Fact]
    public async Task NoTests_WithoutATestProject_Passes()
    {
        _runner.Container = Container.Restored(_ => new ProcessResult(0, ""));

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Passed);
        result.TestsExecuted.Should().Be(0);
    }

    [Fact]
    public async Task TestsThatTimeOut_FailAndTheContainerIsRemoved()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            return new ProcessResult(-1, "", TimedOut: true);
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("the test run didn't finish within 30s");
        _runner.Calls.Should().Contain(c => c[0] == "rm" && c[1] == "-f" && c[2].Contains("-test-"));
    }

    [Fact]
    public async Task AMarkerTheBuildsOwnCodeLeaves_DoesntMakeABuildTimeoutATestFailure()
    {
        // Code run by the build writes a success marker, then the build hangs
        _runner.Container = Container.BuildEnds(outDir =>
        {
            File.WriteAllText(Path.Combine(outDir, "build.ok"), "");
            return new ProcessResult(-1, "", TimedOut: true);
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("the build didn't finish");
        _runner.Phases.Should().Equal("restore", "build");
    }

    [Fact]
    public async Task ATestRunEndingWithTheBuildFailureCode_IsStillATestFailure()
    {
        // Only the build container's exit code says the build failed: the same code from the test run doesn't
        _runner.Container = Container.Restored(_ => new ProcessResult(BuildChecker.ExitBuildFailed, "odd"));

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("the test run ended unexpectedly");
        _runner.Phases.Should().Equal("restore", "build", "test");
    }

    [Fact]
    public async Task BuildThatTimesOut_IsABuildFailure()
    {
        _runner.Container = Container.BuildEnds(_ => new ProcessResult(-1, "", TimedOut: true));

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("the build didn't finish");
    }

    [Fact]
    public async Task UnexpectedExitDuringTests_IsATestFailure()
    {
        _runner.Container = Container.Restored(outDir =>
        {
            return new ProcessResult(9, "Killed by test code");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("ended unexpectedly").And.Contain("exit 9");
    }

    [Fact]
    public async Task RestoreThatTimesOut_IsABuildFailure()
    {
        _runner.Container = (_, _) => new ProcessResult(-1, "", TimedOut: true);

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("restore didn't finish");
        _runner.Calls.Should().Contain(c => c[0] == "rm" && c[2].Contains("-restore-"));
    }

    [Fact]
    public async Task ContainerKilledForMemory_IsABuildFailure()
    {
        _runner.Container = Container.BuildEnds(_ => new ProcessResult(137, ""));

        var result = await Check(Checker(o => o.Memory = "1g"));

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("out of memory").And.Contain("1g");
    }

    [Fact]
    public async Task Cancellation_RemovesTheRunningContainer_AndTheWorkFolder()
    {
        using var cts = new CancellationTokenSource();
        _runner.Container = (_, _) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        var act = () => Check(Checker(), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _runner.Calls.Should().Contain(c => c[0] == "rm" && c[1] == "-f" && c[2].Contains("-restore-"));
        Directory.EnumerateDirectories(_work).Should().BeEmpty();
    }

    // ── Staging and container arguments ─────────────────────────────────────────

    [Fact]
    public async Task StagesFilesAndAGeneratedSolution_ThenDeletesTheWorkFolder()
    {
        string? slnx = null, script = null, restoreScript = null;
        var files = new List<string>();
        _runner.Container = Container.Passing(inspect: root =>
        {
            slnx ??= File.ReadAllText(Path.Combine(root, "check", BuildChecker.SolutionName));
            script ??= File.ReadAllText(Path.Combine(root, "check", "test.sh"));
            restoreScript ??= File.ReadAllText(Path.Combine(root, "check", "restore.sh"));
            files.AddRange(Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.Combine(root, "src"), f).Replace('\\', '/')));
        });

        await Check(Checker(), tests: Tests);

        slnx.Should().Contain("<Project Path=\"../src/src/App/App.csproj\" />")
            .And.Contain("<Project Path=\"../src/tests/App.Tests/App.Tests.csproj\" />");
        script.Should().NotContain("\r").And.Contain("--no-build").And.Contain("XPlat Code Coverage").And.Contain("exit 4");
        restoreScript.Should().Contain("--source 'https://api.nuget.org/v3/index.json'");
        files.Should().BeEquivalentTo(["src/App/App.csproj", "src/App/Program.cs", "tests/App.Tests/App.Tests.csproj"]);
        Directory.EnumerateDirectories(_work).Should().BeEmpty("the work folder is deleted after the check");
    }

    [Fact]
    public async Task AnAgentWrittenSolution_IsIgnored_SoNoProjectIsLeftOut()
    {
        string? slnx = null;
        _runner.Container = Container.Passing(inspect: root => slnx ??= File.ReadAllText(Path.Combine(root, "check", BuildChecker.SolutionName)));
        var code = Code + "\n### File: App.sln\n```\nMicrosoft Visual Studio Solution File\n```\n";

        var result = await Check(Checker(), code: code, tests: Tests);

        result.Target.Should().Be(BuildChecker.SolutionName);
        slnx.Should().Contain("App.Tests.csproj");
    }

    [Fact]
    public async Task KeepWorkFolders_LeavesTheStagedCopy()
    {
        _runner.Container = Container.Passing();

        await Check(Checker(o => o.KeepWorkFolders = true));

        Directory.EnumerateDirectories(_work).Should().ContainSingle();
    }

    [Fact]
    public async Task OnlyRestoreHasNetworkAndAWritableCache()
    {
        _runner.Container = Container.Passing();

        await Check(Checker());

        var runs = _runner.Calls.Where(c => c[0] == "run").ToList();
        runs.Should().HaveCount(3);
        var volume = runs[0].Single(a => a.StartsWith("type=volume,")).Split(',')[1]["source=".Length..];
        volume.Should().StartWith("madt-build-pkgs-");
        runs[0].Should().NotContain("--network").And.EndWith("/check/restore.sh")
            .And.Contain($"type=volume,source={volume},target=/root/.nuget/packages");
        runs[1].Should().ContainInConsecutiveOrder("--network", "none").And.EndWith("/check/build.sh")
            .And.Contain($"type=volume,source={volume},target=/root/.nuget/packages,readonly");
        runs[2].Should().ContainInConsecutiveOrder("--network", "none").And.EndWith("/check/test.sh")
            .And.Contain($"type=volume,source={volume},target=/root/.nuget/packages,readonly");
        _runner.Calls.Should().ContainSingle(c => c[0] == "volume").Which.Should().Equal("volume", "rm", "-f", volume);
        runs.Should().AllSatisfy(r => r.Should()
            .ContainInConsecutiveOrder("--cap-drop", "ALL")
            .And.ContainInConsecutiveOrder("--memory", "2g")
            .And.Contain(a => a.StartsWith("type=bind,") && a.EndsWith(",target=/check,readonly"))
            .And.Contain(a => a.StartsWith("type=bind,") && a.EndsWith(",target=/src"))
            .And.Contain(a => a.StartsWith("type=bind,") && a.EndsWith(",target=/out")));
    }

    [Fact]
    public void ContainerArguments_RestoreMountsItsOwnCopy_TestMountsTheProject()
    {
        var restore = Checker().ContainerArguments("n", "/w/abc", "pkgs", "restore");
        var test = Checker().ContainerArguments("n", "/w/abc", "pkgs", "test");

        restore.Should().Contain("type=bind,source=/w/abc/restore,target=/src").And.Contain("type=bind,source=/w/abc/restore-out,target=/out");
        Checker().ContainerArguments("n", "/w/abc", "pkgs", "build").Should()
            .Contain("type=bind,source=/w/abc/src,target=/src").And.Contain("type=bind,source=/w/abc/build-out,target=/out");
        test.Should().Contain("type=bind,source=/w/abc/src,target=/src").And.Contain("type=bind,source=/w/abc/out,target=/out");
    }

    [Fact]
    public void ContainerArguments_InAContainer_UseDaemonPaths()
    {
        var args = Checker().ContainerArguments("n", "/run/desktop/mnt/host/c/Temp/.madt-build/abc", "pkgs", "test");

        args.Should().Contain("type=bind,source=/run/desktop/mnt/host/c/Temp/.madt-build/abc/check,target=/check,readonly");
    }

    [Fact]
    public void WorkFolders_InAContainer_MapTheHostPathForThisProcessAndForTheDaemon()
    {
        var drives = Path.Combine(_work, "host");
        Directory.CreateDirectory(Path.Combine(drives, "c"));
        var checker = Checker(o => o.WorkRoot = "", hostDrivesPath: drives.Replace('\\', '/'));

        var folders = checker.WorkFolders("abc");

        folders.Should().NotBeNull();
        folders!.Value.Local.Should().Be($"{drives.Replace('\\', '/')}/c/Temp/.madt-build/abc");
        folders.Value.Daemon.Should().Be("/run/desktop/mnt/host/c/Temp/.madt-build/abc");
    }

    [Fact]
    public void WorkFolders_InAContainerWithAnUnsharedDrive_AreUnreachable()
    {
        var checker = Checker(o => o.WorkRoot = @"Q:\Builds", hostDrivesPath: Path.Combine(_work, "nohost"));

        checker.WorkFolders("abc").Should().BeNull();
    }

    [Fact]
    public async Task UnreachableWorkFolder_Skips()
    {
        var result = await Check(Checker(o => o.WorkRoot = @"Q:\Builds", hostDrivesPath: Path.Combine(_work, "nohost")));

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("work folder");
    }

    [Fact]
    public void WorkFolders_OnTheHost_DefaultToTheTempFolder()
    {
        var folders = Checker(o => o.WorkRoot = "").WorkFolders("abc")!.Value;

        folders.Local.Should().Be(Path.Combine(Path.GetTempPath(), "madt-build-abc"));
        folders.Daemon.Should().Be(folders.Local);
    }

    [Fact]
    public void WorkFolders_ARelativeWorkRoot_IsMadeAbsoluteForBoth()
    {
        var folders = Checker(o => o.WorkRoot = "relative-builds").WorkFolders("abc")!.Value;

        Path.IsPathFullyQualified(folders.Daemon).Should().BeTrue();
        folders.Daemon.Should().Be(Path.GetFullPath(Path.Combine("relative-builds", "abc")));
        folders.Local.Should().Be(folders.Daemon);
    }

    [Theory]
    [InlineData(@"C:\Temp\x", "/run/desktop/mnt/host/c/Temp/x")]
    [InlineData(@"D:\", "/run/desktop/mnt/host/d")]
    [InlineData("/tmp/x", null)]
    [InlineData(@"C:\Temp\..\Windows", null)]
    public void ToDaemonPath_MapsDriveLetters(string host, string? expected) =>
        BuildChecker.ToDaemonPath(host, "/run/desktop/mnt/host/").Should().Be(expected);

    // ── Fingerprint ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Dockerfile", false)]
    [InlineData("src/App/Dockerfile", false)]
    [InlineData(".dockerignore", false)]
    [InlineData(".github/workflows/ci.yml", false)]
    [InlineData(".github/workflows/release.yaml", false)]
    [InlineData(".github/CONTRIBUTING.md", false)]
    [InlineData(".github/tools/Tool.csproj", true)]
    [InlineData(".github/tools/Helper.cs", true)]
    [InlineData("DockerfileHelper.cs", true)]
    [InlineData("Dockerfile.cs", true)]
    [InlineData("k8s/deployment.yaml", true)]
    [InlineData("tests/App.Tests/fixture.txt", true)]
    public void Fingerprint_ExcludesOnlyFilesThatCantAffectTheBuild(string path, bool counts)
    {
        var baseline = BuildChecker.Fingerprint([new ProjectFile("src/App/App.csproj", "<Project/>")]);

        var withFile = BuildChecker.Fingerprint([new ProjectFile("src/App/App.csproj", "<Project/>"), new ProjectFile(path, "x")]);

        (withFile != baseline).Should().Be(counts);
    }

    [Fact]
    public void Fingerprint_SeesACaseOnlyRename()
    {
        var original = BuildChecker.Fingerprint([new ProjectFile("src/App/App.csproj", "<Project/>")]);

        BuildChecker.Fingerprint([new ProjectFile("src/App/app.csproj", "<Project/>")]).Should().NotBe(original,
            "on a case-sensitive file system a reference to App.csproj no longer finds app.csproj");
    }

    [Fact]
    public void ParseTestResults_AFolderThatCantBeListed_IsInconsistent()
    {
        var folder = Path.Combine(_work, "locked");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        var hidden = Path.Combine(folder, "hidden");
        WriteTrx(hidden, 1, 0, 1, [("T.One", "boom")]);
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // root reads anything; Windows ACLs aren't set here
        File.SetUnixFileMode(hidden, UnixFileMode.None);
        try
        {
            BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse("a report in a folder that couldn't be listed may be a failure");
        }
        finally
        {
            File.SetUnixFileMode(hidden, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Fingerprint_ChangesWithBuildInputsOnly()
    {
        var baseline = new Dictionary<ArtifactType, string> { [ArtifactType.SourceCode] = Code };
        var withDocker = new Dictionary<ArtifactType, string>(baseline)
        {
            [ArtifactType.DeploymentConfig] = "### File: Dockerfile\n```\nFROM x\n```\n### File: .github/workflows/ci.yml\n```\non: push\n```\n"
        };
        var withProps = new Dictionary<ArtifactType, string>(baseline)
        {
            [ArtifactType.DeploymentConfig] = "### File: Directory.Build.props\n```xml\n<Project />\n```\n"
        };

        var original = BuildChecker.Fingerprint(Requirement, baseline);
        BuildChecker.Fingerprint(Requirement, withDocker).Should().Be(original);
        BuildChecker.Fingerprint(Requirement, withProps).Should().NotBe(original);
    }

    // ── Parsers ────────────────────────────────────────────────────────────────

    [Fact]
    public void ParseErrors_KeepsErrorLinesOnly_AndMakesPathsRelative()
    {
        const string log = """
            /src/lib/src/Thing.cs(1,1): error CS1002: ; expected [/src/lib/Lib.csproj]
            MSBUILD : error MSB1009: Project file does not exist.
            /src/App.cs(2,2): warning CS0168: unused
                0 Warning(s)
                2 Error(s)
            """;

        BuildChecker.ParseErrors(log).Should().Equal(
            "lib/src/Thing.cs(1,1): error CS1002: ; expected",
            "MSBUILD : error MSB1009: Project file does not exist.");
    }

    [Fact]
    public void ParseErrors_CapsTheList()
    {
        var log = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"/src/A.cs({i},1): error CS0001: e{i}"));

        BuildChecker.ParseErrors(log).Should().HaveCount(BuildCheckResult.MaxListed);
    }

    [Fact]
    public void ReadLogTail_ReadsOnlyTheEnd_AndToleratesMissingFiles()
    {
        Directory.CreateDirectory(_work);
        var path = Path.Combine(_work, "big.log");
        File.WriteAllText(path, new string('a', BuildChecker.MaxLogBytes) + "THE END");

        var tail = BuildChecker.ReadLogTail(path);

        tail.Should().EndWith("THE END");
        tail.Length.Should().BeLessThanOrEqualTo(BuildChecker.MaxLogBytes);
        BuildChecker.ReadLogTail(Path.Combine(_work, "missing.log")).Should().BeEmpty();
    }

    [Fact]
    public void ParseCoverage_MergesReportsLineByLine_AndSkipsTheInCopies()
    {
        var folder = Path.Combine(_work, "cov");
        // Two test projects covering different halves of the same file: 100%, not 50%
        WriteCobertura(Path.Combine(folder, "a"), [("Lib.cs", 1, 1), ("Lib.cs", 2, 0)]);
        WriteCobertura(Path.Combine(folder, "b"), [("Lib.cs", 1, 0), ("Lib.cs", 2, 3)]);
        WriteCobertura(Path.Combine(folder, "run", "In", "machine"), [("Other.cs", 1, 0)]);

        BuildChecker.ParseCoverage(folder).Should().Be(100.0);
    }

    [Fact]
    public void ParseCoverage_NothingMeasured_IsNull()
    {
        var folder = Path.Combine(_work, "cov0");
        WriteCobertura(Path.Combine(folder, "a"), []);
        Directory.CreateDirectory(Path.Combine(folder, "broken"));
        File.WriteAllText(Path.Combine(folder, "broken", "coverage.cobertura.xml"), "<not xml");

        BuildChecker.ParseCoverage(folder).Should().BeNull();
        BuildChecker.ParseCoverage(Path.Combine(_work, "missing")).Should().BeNull();
    }

    [Fact]
    public void ParseCoverage_StopsAtTheLineLimit()
    {
        // Five reports, each well under the per-file size limit, together just over the line limit
        var folder = Path.Combine(_work, "toomany");
        var perReport = BuildChecker.MaxCoverageLines / 5 + 1;
        for (var r = 0; r < 5; r++)
        {
            var dir = Path.Combine(folder, $"r{r}");
            Directory.CreateDirectory(dir);
            var lines = string.Concat(Enumerable.Range(1, perReport).Select(i => $"<line number=\"{i}\" hits=\"1\"/>"));
            File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"),
                $"<coverage><packages><package><classes><class filename=\"F{r}.cs\"><lines>{lines}</lines></class></classes></package></packages></coverage>");
            new FileInfo(Path.Combine(dir, "coverage.cobertura.xml")).Length.Should().BeLessThan(BuildChecker.MaxReportBytes);
        }

        BuildChecker.ParseCoverage(folder).Should().BeNull();
    }

    [Fact]
    public void ParseCoverage_AnAbsoluteFilenameUnderTheRoot_IsTheSameFileAsARelativeOne()
    {
        var folder = Path.Combine(_work, "mixed");
        for (var i = 0; i < 2; i++)
        {
            var dir = Path.Combine(folder, $"p{i}");
            Directory.CreateDirectory(dir);
            var file = i == 0 ? "App.cs" : "/src/App.cs";
            File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"),
                $"<coverage><sources><source>/src/</source></sources><packages><package><classes><class filename=\"{file}\"><lines><line number=\"1\" hits=\"{1 - i}\"/></lines></class></classes></package></packages></coverage>");
        }

        BuildChecker.ParseCoverage(folder).Should().Be(100.0, "both reports describe line 1 of /src/App.cs");
    }

    [Fact]
    public void ParseCoverage_TheSameFileUnderDifferentRoots_IsOneFile()
    {
        // /src/ + App/Foo.cs and /src/App/ + Foo.cs: line 1 covered by one report, not by the other
        var folder = Path.Combine(_work, "roots");
        var reports = new[] { ("/src/", "App/Foo.cs", 1), ("/src/App/", "Foo.cs", 0), ("/", "src/App/Foo.cs", 0), ("/src/App", "/src/App/Foo.cs", 0) };
        for (var i = 0; i < reports.Length; i++)
        {
            var (source, file, hits) = reports[i];
            var dir = Path.Combine(folder, $"p{i}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"),
                $"<coverage><sources><source>{source}</source></sources><packages><package><classes><class filename=\"{file}\"><lines><line number=\"1\" hits=\"{hits}\"/></lines></class></classes></package></packages></coverage>");
        }

        BuildChecker.ParseCoverage(folder).Should().Be(100.0, "every report describes line 1 of /src/App/Foo.cs");
    }

    [Fact]
    public void ParseCoverage_StopsAtTheFileLimit_AndSkipsFilesWithoutLines()
    {
        // A long shared source root and many classes: only classes with lines count as files
        var folder = Path.Combine(_work, "manyfiles");
        Directory.CreateDirectory(folder);
        var root = new string('r', 4096);
        var empty = string.Concat(Enumerable.Range(0, 5000).Select(i => $"<class filename=\"E{i}.cs\"><lines/></class>"));
        var measured = string.Concat(Enumerable.Range(0, BuildChecker.MaxCoverageFiles + 1).Select(i => $"<class filename=\"F{i}.cs\"><lines><line number=\"1\" hits=\"1\"/></lines></class>"));
        var path = Path.Combine(folder, "coverage.cobertura.xml");
        File.WriteAllText(path, $"<coverage><sources><source>/{root}/</source></sources><packages><package><classes>{empty}{measured}</classes></package></packages></coverage>");
        new FileInfo(path).Length.Should().BeLessThan(BuildChecker.MaxReportBytes);

        BuildChecker.ParseCoverage(folder).Should().BeNull();

        File.WriteAllText(path, $"<coverage><sources><source>/{root}/</source></sources><packages><package><classes>{empty}<class filename=\"A.cs\"><lines><line number=\"1\" hits=\"1\"/><line number=\"2\" hits=\"0\"/></lines></class></classes></package></packages></coverage>");
        BuildChecker.ParseCoverage(folder).Should().Be(50.0);
    }

    [Fact]
    public void ParseTestResults_CountersThatWouldOverflow_AreInconsistent()
    {
        var folder = Path.Combine(_work, "overflow");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"1\" passed=\"2147483647\" notExecuted=\"1\" failed=\"0\"/></ResultSummary></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Fact]
    public void ParseTestResults_TotalsBeyondAnInt_AreInconsistent()
    {
        var folder = Path.Combine(_work, "huge");
        for (var i = 0; i < 2; i++)
        {
            var dir = Path.Combine(folder, $"p{i}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "r.trx"),
                "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary><Counters total=\"2147483647\" passed=\"2147483647\" notExecuted=\"0\" failed=\"0\"/></ResultSummary></TestRun>");
        }

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().BeFalse();
        counts.Total.Should().Be(int.MaxValue);
    }

    [Fact]
    public void ParseCoverage_RefusesDtds()
    {
        var folder = Path.Combine(_work, "dtd");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "coverage.cobertura.xml"),
            """<?xml version="1.0"?><!DOCTYPE c [<!ENTITY x "y">]><coverage><packages><package><classes><class filename="A.cs"><lines><line number="1" hits="1"/></lines></class></classes></package></packages></coverage>""");

        BuildChecker.ParseCoverage(folder).Should().BeNull();
    }

    [Fact]
    public void ParseTestResults_SumsEveryTrx_AndFlagsBrokenFiles()
    {
        var folder = Path.Combine(_work, "trx");
        WriteTrx(folder, 2, 2, 0, [], file: "a.trx");
        WriteTrx(folder, 3, 1, 2, [("T.One", "boom"), ("T.Two", "bang")], file: "b.trx");
        File.WriteAllText(Path.Combine(folder, "c.trx"), "<broken");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Total.Should().Be(5);
        counts.Passed.Should().Be(3);
        counts.Failed.Should().Be(2);
        counts.FailedTests.Select(t => t.Name).Should().Equal("T.One", "T.Two");
        counts.Consistent.Should().BeFalse("c.trx couldn't be read, so it may have held a failure");
    }

    [Fact]
    public void ParseTestResults_DoesntReadOversizedReports_AndFlagsThem()
    {
        var folder = Path.Combine(_work, "huge");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        using (var stream = File.Create(Path.Combine(folder, "huge.trx")))
            stream.SetLength(BuildChecker.MaxReportBytes + 1);

        var counts = BuildChecker.ParseTestResults(folder);
        counts.Total.Should().Be(1);
        counts.Consistent.Should().BeFalse();
    }

    [Fact]
    public void ParseTestResults_ATotalTheOutcomesDontAccountFor_IsInconsistent()
    {
        var folder = Path.Combine(_work, "unaccounted");
        WriteTrx(folder, total: 10, passed: 0, failed: 0, failures: []);

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse("ten tests with no outcome can't be a pass");
    }

    [Fact]
    public void ParseTestResults_OtherFailingOutcomes_CountAsFailures()
    {
        var folder = Path.Combine(_work, "outcomes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Failed\"><Counters total=\"4\" executed=\"3\" passed=\"1\" inconclusive=\"1\" notRunnable=\"1\" notExecuted=\"1\" failed=\"0\"/></ResultSummary></TestRun>");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().BeTrue();
        counts.Failed.Should().Be(2);
        counts.Skipped.Should().Be(1);
    }

    [Fact]
    public void ParseTestResults_AnEmptyReport_IsNotOpened_AndIsInconsistent()
    {
        // A named pipe has length 0 like an empty file; opening one would block, so neither is opened
        var folder = Path.Combine(_work, "empty");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        File.WriteAllText(Path.Combine(folder, "empty.trx"), "");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Total.Should().Be(1);
        counts.Consistent.Should().BeFalse("a report that couldn't be read may have held a failure");
    }

    [Fact]
    public void ParseTestResults_ReadsTheCountersTheTrxLoggerWrites()
    {
        // Copied from a real xUnit run: one pass, one failure, one [Fact(Skip)]; the skip isn't in notExecuted
        var folder = Path.Combine(_work, "real");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Failed\"><Counters total=\"3\" executed=\"2\" passed=\"1\" failed=\"1\" error=\"0\" timeout=\"0\" aborted=\"0\" inconclusive=\"0\" passedButRunAborted=\"0\" notRunnable=\"0\" notExecuted=\"0\" disconnected=\"0\" warning=\"0\" completed=\"0\" inProgress=\"0\" pending=\"0\" /></ResultSummary></TestRun>");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().BeTrue();
        counts.Should().BeEquivalentTo(new { Total = 3, Passed = 1, Failed = 1, Skipped = 1 });
    }

    [Theory]
    [InlineData("<ResultSummary outcome=\"Failed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "a failed summary with passing counters")]
    [InlineData("<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"0\" failed=\"1\"/></ResultSummary>", "a completed summary with a failure")]
    [InlineData("<ResultSummary outcome=\"Warning\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "a summary the logger doesn't write for a pass")]
    [InlineData("<ResultSummary outcome=\"Bogus\"><Counters total=\"1\" executed=\"1\" passed=\"0\" failed=\"1\"/></ResultSummary>", "a summary the logger doesn't write for a failure")]
    [InlineData("<ResultSummary outcome=\"failed\"><Counters total=\"1\" executed=\"1\" passed=\"0\" failed=\"1\"/></ResultSummary>", "a failure summary not in the logger's casing")]
    [InlineData("<Results><UnitTestResult testName=\"T.Maybe\" outcome=\"Inconclusive\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "an inconclusive result the counters call a pass")]
    [InlineData("<Results><UnitTestResult testName=\"T.Never\" outcome=\"NotRunnable\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "a not-runnable result the counters call a pass")]
    [InlineData("<Results><UnitTestResult testName=\"T.A\" outcome=\"Passed\"/><UnitTestResult testName=\"T.B\" outcome=\"Passed\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "more passing results than the counters count")]
    [InlineData("<Results><UnitTestResult testName=\"T.Skip\" outcome=\"NotExecuted\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "a skipped result the counters say ran")]
    [InlineData("<ResultSummary><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary>", "no summary outcome")]
    [InlineData("<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/><Counters total=\"1\" executed=\"1\" passed=\"0\" failed=\"1\"/></ResultSummary>", "two sets of counters")]
    [InlineData("<ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary><ResultSummary outcome=\"Failed\"/>", "two summaries")]
    [InlineData("<Results><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></Results><ResultSummary outcome=\"Completed\"/>", "counters outside the summary")]
    public void ParseTestResults_AReportThatContradictsItself_IsInconsistent(string body, string what)
    {
        var folder = Path.Combine(_work, "contradicts");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"), $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">{body}</TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse(what);
    }

    [Fact]
    public void ParseTestResults_ASkipTheCountersLeaveUnexecuted_IsConsistent()
    {
        // As a real xUnit [Fact(Skip)] is written: in total, not in executed, with a NotExecuted result
        var folder = Path.Combine(_work, "skip");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results><UnitTestResult testName=\"T.Ok\" outcome=\"Passed\"/><UnitTestResult testName=\"T.Skip\" outcome=\"NotExecuted\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"2\" executed=\"1\" passed=\"1\" failed=\"0\" notExecuted=\"0\"/></ResultSummary></TestRun>");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().BeTrue();
        counts.Skipped.Should().Be(1);
    }

    [Theory]
    [InlineData("outcome=\"Bogus\"")]
    [InlineData("")]
    public void ParseTestResults_AResultWithAnUnknownOrMissingOutcome_IsInconsistent(string outcome)
    {
        // The counters vouch for one passing test; a second result with no real outcome rides along
        var folder = Path.Combine(_work, "outcome" + outcome.Length);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>" +
            "<UnitTestResult testName=\"A\" outcome=\"Passed\"/>" +
            $"<UnitTestResult testName=\"B\" {outcome}/>" +
            "</Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Theory]
    // Not a TestRun
    [InlineData("<Other xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\"/></ResultSummary></Other>")]
    // A second, failing summary nested deeper
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results><X><ResultSummary outcome=\"Failed\"/></X></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\"/></ResultSummary></TestRun>")]
    // A Passed result its counters count as a warning
    [InlineData("<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results><UnitTestResult testName=\"A\" outcome=\"Passed\"/></Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"0\" warning=\"1\"/></ResultSummary></TestRun>")]
    public void ParseTestResults_AReportShapedUnlikeTheLoggers_IsInconsistent(string trx)
    {
        var folder = Path.Combine(_work, "shape" + (trx.GetHashCode() & 0xffff));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"), trx);

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Fact]
    public void ParseTestResults_EveryKnownOutcomeIsAccepted()
    {
        // One result per TRX outcome, the counters matching: nothing here is a contradiction
        var folder = Path.Combine(_work, "known");
        Directory.CreateDirectory(folder);
        string[] failing = ["Failed", "Error", "Timeout", "Aborted", "Inconclusive", "PassedButRunAborted", "NotRunnable", "Disconnected", "InProgress", "Pending"];
        string[] passing = ["Passed", "Warning", "Completed"];
        var results = string.Concat(failing.Concat(passing).Append("NotExecuted").Select((o, i) => $"<UnitTestResult testName=\"T{i}\" outcome=\"{o}\"/>"));
        var counters = string.Concat(failing.Concat(passing).Select(o => $" {char.ToLowerInvariant(o[0])}{o[1..]}=\"1\""));
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>{results}</Results>" +
            $"<ResultSummary outcome=\"Failed\"><Counters total=\"14\" executed=\"13\"{counters}/></ResultSummary></TestRun>");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().BeTrue();
        counts.Failed.Should().Be(10);
        counts.Passed.Should().Be(3);
        counts.Skipped.Should().Be(1);
    }

    [Fact]
    public void ParseTestResults_ALinkedReportOrFolder_IsInconsistent()
    {
        // Links are never followed, and a real run never makes one: a linked report counts as one that was lost
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(_work, "elsewhere");
        WriteTrx(target, 1, 0, 1, [("T.Fails", "boom")], file: "failing.trx");
        foreach (var (name, linkTo) in new[] { ("linked.trx", Path.Combine(target, "failing.trx")), ("linkeddir", target) })
        {
            var folder = Path.Combine(_work, "links-" + name);
            WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
            BuildChecker.ParseTestResults(folder).Consistent.Should().BeTrue();
            if (name.EndsWith(".trx")) File.CreateSymbolicLink(Path.Combine(folder, name), linkTo);
            else Directory.CreateSymbolicLink(Directory.CreateDirectory(Path.Combine(folder, "sub")).FullName + "/" + name, linkTo);

            BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse(name);
        }

        // out/tests itself a link
        var linkedRoot = Path.Combine(_work, "linked-root");
        Directory.CreateDirectory(linkedRoot);
        Directory.CreateSymbolicLink(Path.Combine(linkedRoot, "tests"), target);
        BuildChecker.ParseTestResults(Path.Combine(linkedRoot, "tests")).Consistent.Should().BeFalse("out/tests is a link");
        BuildChecker.ParseTestResults(Path.Combine(linkedRoot, "missing")).Consistent.Should().BeTrue("no reports at all is not a lost one");
        File.WriteAllText(Path.Combine(linkedRoot, "afile"), "not a folder");
        BuildChecker.ParseTestResults(Path.Combine(linkedRoot, "afile")).Consistent.Should().BeFalse("a file where out/tests should be");
    }

    [Fact]
    public void ParseTestResults_LongTestNames_AreCutLikeMessages()
    {
        var folder = Path.Combine(_work, "longname");
        WriteTrx(folder, 1, 0, 1, [(new string('N', 100_000), "boom")]);

        var name = BuildChecker.ParseTestResults(folder).FailedTests.Single().Name;

        name.Length.Should().BeLessThanOrEqualTo(301);
    }

    [Fact]
    public void ParseTestResults_FailuresAreMatchedToTheirOwnReport()
    {
        // b.trx counts a failure, a.trx lists one it doesn't count: the totals would hide the contradiction
        var folder = Path.Combine(_work, "perreport");
        WriteTrx(folder, 1, 1, 0, [("T.Hidden", "boom")], file: "a.trx");
        WriteTrx(folder, 1, 0, 1, [], file: "b.trx");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Theory]
    [InlineData("total=\"1\" executed=\"0\" passed=\"1\"")]
    [InlineData("total=\"1\" executed=\"invalid\" passed=\"1\"")]
    [InlineData("total=\"1\" executed=\"2\" passed=\"2\"")]
    [InlineData("total=\"1\" passed=\"1\"")]
    [InlineData("total=\"2\" executed=\"1\" passed=\"1\" notExecuted=\"2\"")]
    public void ParseTestResults_AnExecutedCountThatDoesntFit_IsInconsistent(string attributes)
    {
        // Otherwise valid: the summary outcome the logger writes for a pass, so only the counters can fail it
        var folder = Path.Combine(_work, "executed");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Completed\"><Counters {attributes}/></ResultSummary></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Fact]
    public void ParseTestResults_AReportWithoutCounters_IsInconsistent()
    {
        var folder = Path.Combine(_work, "nocounters");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        File.WriteAllText(Path.Combine(folder, "bare.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Completed\"/></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse("a report that doesn't say what ran can't vouch for a pass");
    }

    [Theory]
    [InlineData("total=\"1\" executed=\"1\" passed=\"1\" failed=\"oops\"")]
    [InlineData("total=\"1\" executed=\"1\" passed=\"1\" inconclusive=\"-1\"")]
    [InlineData("executed=\"1\" passed=\"1\"")]
    public void ParseTestResults_MalformedCounters_AreInconsistent(string attributes)
    {
        var folder = Path.Combine(_work, "malformed");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Completed\"><Counters {attributes}/></ResultSummary></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Fact]
    public void ParseTestResults_TheCounterFixturesBase_IsConsistent()
    {
        // The report the two theories above break one rule at a time: valid as it stands
        var folder = Path.Combine(_work, "base");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\"/></ResultSummary></TestRun>");

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeTrue();
    }

    [Fact]
    public void CreateOwnerOnly_ClosesTheWorkFolderBeforeAnythingIsWritten()
    {
        var root = Path.Combine(_work, "owner-only");

        BuildChecker.CreateOwnerOnly(root);

        Directory.Exists(root).Should().BeTrue();
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(root).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task AWorkFolderThatsAlreadyThere_IsRefused_AndLeftAsItWas()
    {
        var checker = Checker();
        checker.WorkFolderName = (_, _) => "planted";
        var planted = Path.Combine(_work, "planted");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, "keep.txt"), "someone else's");

        var result = await Check(checker);

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("already exists");
        File.ReadAllText(Path.Combine(planted, "keep.txt")).Should().Be("someone else's", "a folder the check didn't create isn't deleted");
        _runner.Phases.Should().BeEmpty();
    }

    [Fact]
    public void CreateWorkFolder_ByDefault_IsCreatedExclusivelyWithAFreshName()
    {
        var checker = Checker(o => o.WorkRoot = "");
        var (requested, _) = checker.WorkFolders("abc")!.Value;
        string? first = null, second = null;
        try
        {
            (first, var daemon) = checker.CreateWorkFolder(requested, requested);
            (second, _) = checker.CreateWorkFolder(requested, requested);

            Path.GetFileName(first).Should().StartWith("madt-build-abc-");
            daemon.Should().Be(first);
            second.Should().NotBe(first, "each call creates a folder of its own, never one that's there already");
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(first).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        finally
        {
            foreach (var dir in new[] { first, second }.OfType<string>()) Directory.Delete(dir);
        }
    }

    [Theory]
    [InlineData(1_000, true)]
    [InlineData(BuildChecker.MaxReportNodes, false)]
    public void ParseTestResults_AReportWithTooManyNodes_IsNotLoaded(int padding, bool consistent)
    {
        // An otherwise valid report: only the node count differs between the two cases
        var folder = Path.Combine(_work, "nodes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>" + string.Concat(Enumerable.Repeat("<a/>", padding))
            + "</Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"/></ResultSummary></TestRun>");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Consistent.Should().Be(consistent);
        counts.Total.Should().Be(consistent ? 1 : 0, "a report over the node limit is never loaded");
    }

    [Fact]
    public void XmlNestedTooDeeply_IsRefusedBeforeLoading_AndShallowerIsFine()
    {
        static string Nest(int depth) => string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));
        var deep = Nest(BuildChecker.MaxXmlDepth + 5);

        // A project file
        BuildChecker.FindCustomBuildLogic([new ProjectFile("App.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{deep}</ItemGroup></Project>")])
            .Should().Contain("nests too deeply");
        BuildChecker.FindCustomBuildLogic([new ProjectFile("App.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{Nest(50)}</ItemGroup></Project>")])
            .Should().BeNull();
        // NuGet's props
        BuildChecker.NuGetImportProblem(RealProps.Replace("</Project>", deep + "</Project>"), definesPackageRoot: true)
            .Should().Be("too many XML nodes, or nested too deeply");
        // A test report: unreadable, so inconsistent
        var folder = Path.Combine(_work, "deep");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "r.trx"),
            $"<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>{deep}</Results><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" passed=\"1\"/></ResultSummary></TestRun>");
        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse();
    }

    [Theory]
    [InlineData(1_000, false)]
    [InlineData(BuildChecker.MaxReportNodes, true)]
    public void NuGetImportProblem_TooManyNodes_IsRefusedBeforeLoading(int padding, bool refused)
    {
        // Empty groups are allowed, so only the node count differs between the two cases
        var props = RealProps.Replace("</Project>", string.Concat(Enumerable.Repeat("<PropertyGroup/>", padding)) + "</Project>");

        var problem = BuildChecker.NuGetImportProblem(props, definesPackageRoot: true);

        if (refused) problem.Should().Be("too many XML nodes, or nested too deeply");
        else problem.Should().BeNull();
    }

    [Fact]
    public void CreateOwnerOnly_RefusesAFolderThatsAlreadyThere()
    {
        var root = Path.Combine(_work, "planted");
        Directory.CreateDirectory(root);

        var act = () => BuildChecker.CreateOwnerOnly(root);

        act.Should().Throw<IOException>().WithMessage("*already exists*");
    }

    [Fact]
    public void OpenToContainer_OpensTheMountedFolders_AndClosesTheParent()
    {
        var root = Path.Combine(_work, "perm");
        var src = Path.Combine(root, "src");
        var check = Path.Combine(root, "check");
        Directory.CreateDirectory(Path.Combine(src, "App"));
        Directory.CreateDirectory(check);
        File.WriteAllText(Path.Combine(src, "App", "Program.cs"), "x");
        File.WriteAllText(Path.Combine(check, "test.sh"), "x");

        BuildChecker.OpenToContainer(root, [src], [check]);

        if (OperatingSystem.IsWindows())
        {
            File.ReadAllText(Path.Combine(src, "App", "Program.cs")).Should().Be("x", "Windows paths are left as they are");
            return;
        }
        File.GetUnixFileMode(root).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(Path.Combine(src, "App")).HasFlag(UnixFileMode.OtherWrite | UnixFileMode.OtherExecute).Should().BeTrue();
        File.GetUnixFileMode(Path.Combine(src, "App", "Program.cs")).HasFlag(UnixFileMode.OtherWrite).Should().BeTrue();
        File.GetUnixFileMode(check).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute, "whatever the umask");
        File.GetUnixFileMode(Path.Combine(check, "test.sh")).HasFlag(UnixFileMode.OtherRead).Should().BeTrue();
        File.GetUnixFileMode(Path.Combine(check, "test.sh")).HasFlag(UnixFileMode.OtherWrite).Should().BeFalse();
    }

    // What NuGet wrote for a real xUnit project in the SDK container (trimmed to one of each kind)
    private const string RealProps = """
        <?xml version="1.0" encoding="utf-8" standalone="no"?>
        <Project ToolsVersion="14.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
            <RestoreSuccess Condition=" '$(RestoreSuccess)' == '' ">True</RestoreSuccess>
            <ProjectAssetsFile Condition=" '$(ProjectAssetsFile)' == '' ">$(MSBuildThisFileDirectory)project.assets.json</ProjectAssetsFile>
            <NuGetPackageRoot Condition=" '$(NuGetPackageRoot)' == '' ">/root/.nuget/packages/</NuGetPackageRoot>
          </PropertyGroup>
          <ItemGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
            <SourceRoot Include="/root/.nuget/packages/" />
          </ItemGroup>
          <ImportGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
            <Import Project="$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props" Condition="Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')" />
          </ImportGroup>
          <PropertyGroup Condition=" '$(ExcludeRestorePackageImports)' != 'true' ">
            <Pkgxunit_analyzers Condition=" '$(Pkgxunit_analyzers)' == '' ">/root/.nuget/packages/xunit.analyzers/1.18.0</Pkgxunit_analyzers>
          </PropertyGroup>
        </Project>
        """;

    // The shape of a real restore's assets file: paths in every section, a hash that starts with '/'
    private const string RealAssets = """
        {"version":3,
         "targets":{"net10.0":{"xunit.core/2.9.3":{"type":"package","build":{"build/xunit.core.props":{},"build/xunit.core.targets":{}}}}},
         "libraries":{"xunit.core/2.9.3":{"sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","type":"package","path":"xunit.core/2.9.3","files":["build/xunit.core.props"]}},
         "packageFolders":{"/root/.nuget/packages/":{}},
         "project":{"restore":{"projectPath":"/src/tests/G.Tests/G.Tests.csproj","outputPath":"/src/tests/G.Tests/obj/","packagesPath":"/root/.nuget/packages/",
           "configFilePaths":["/root/.nuget/NuGet/NuGet.Config"],"sources":{"https://api.nuget.org/v3/index.json":{}}},
           "frameworks":{"net10.0":{"runtimeIdentifierGraphPath":"/usr/share/dotnet/sdk/10.0.405/PortableRuntimeIdentifierGraph.json"}}},
         "logs":[{"code":"NU1903","message":"see C:\\x and ../../y"}]}
        """;

    [Fact]
    public void NuGetImportProblem_AcceptsWhatNuGetWrites()
    {
        BuildChecker.NuGetImportProblem(RealProps).Should().BeNull();
        BuildChecker.NuGetImportProblem(RealProps, definesPackageRoot: true).Should().BeNull();
    }

    [Theory]
    [InlineData("<NuGetPackageRoot Condition=\" '$(NuGetPackageRoot)' == '' \">/root/.nuget/packages/</NuGetPackageRoot>", "", "no package root")]
    [InlineData("<NuGetPackageRoot Condition=\" '$(NuGetPackageRoot)' == '' \">", "<NuGetPackageRoot Condition=\"false\">", "never set")]
    [InlineData("<NuGetPackageRoot Condition=\" '$(NuGetPackageRoot)' == '' \">", "<NuGetPackageRoot Condition=\" '$(Configuration)' == 'Nope' \">", "conditional")]
    [InlineData("<PropertyGroup Condition=\" '$(ExcludeRestorePackageImports)' != 'true' \">\n    <RestoreSuccess", "<PropertyGroup Condition=\"false\">\n    <RestoreSuccess", "group never applies")]
    public void NuGetImportProblem_RequiresAnUnconditionalPackageRootInProps(string from, string to, string what)
    {
        var tampered = RealProps.ReplaceLineEndings("\n").Replace(from, to);
        tampered.Should().NotBe(RealProps.ReplaceLineEndings("\n"));

        BuildChecker.NuGetImportProblem(tampered, definesPackageRoot: true).Should().NotBeNull(what);
    }

    [Fact]
    public void NuGetImportProblem_RefusesAnImportBeforeThePackageRootIsSet()
    {
        // MSBuild evaluates in document order, so this import would see an empty $(NuGetPackageRoot)
        var props = RealProps.ReplaceLineEndings("\n");
        var start = props.IndexOf("  <ImportGroup", StringComparison.Ordinal);
        var end = props.IndexOf("</ImportGroup>\n", StringComparison.Ordinal) + "</ImportGroup>\n".Length;
        var imports = props[start..end];
        var first = props.IndexOf("  <PropertyGroup", StringComparison.Ordinal);
        var reordered = props.Remove(start, end - start).Insert(first, imports);
        reordered.IndexOf("<ImportGroup", StringComparison.Ordinal).Should().BeLessThan(reordered.IndexOf("<NuGetPackageRoot", StringComparison.Ordinal));

        BuildChecker.NuGetImportProblem(reordered, definesPackageRoot: true).Should().Contain("before NuGetPackageRoot");
    }

    [Fact]
    public void CopyRestoreOutputs_IgnoresNamesNuGetDoesntWriteForTheseProjects()
    {
        var from = Path.Combine(_work, "restore");
        var to = Path.Combine(_work, "src");
        var obj = Path.Combine(from, "App", "obj");
        Directory.CreateDirectory(obj);
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.props"), RealProps);
        for (var i = 0; i < 50; i++) File.WriteAllText(Path.Combine(obj, $"Extra{i}.csproj.nuget.g.props"), RealProps);

        BuildChecker.CopyRestoreOutputs(from, to, ["App/App.csproj"]).Should().BeNull();

        Directory.GetFiles(Path.Combine(to, "App", "obj")).Select(Path.GetFileName).Should().Equal("App.csproj.nuget.g.props");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyRestoreOutputs_StopsWhenCancelled(bool withOutputs)
    {
        // With or without files to read: cancellation is checked for each project, not only per file
        var from = Path.Combine(_work, "restore");
        var obj = Path.Combine(from, "App", "obj");
        Directory.CreateDirectory(obj);
        if (withOutputs) File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.props"), RealProps);

        var act = () => BuildChecker.CopyRestoreOutputs(from, Path.Combine(_work, "src"), ["App/App.csproj"], new CancellationToken(canceled: true));

        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void CopyRestoreOutputs_RefusesTargetsWithoutTheirProps()
    {
        var from = Path.Combine(_work, "restore");
        var to = Path.Combine(_work, "src");
        var obj = Path.Combine(from, "App", "obj");
        Directory.CreateDirectory(obj);
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.targets"), RealProps);

        BuildChecker.CopyRestoreOutputs(from, to, ["App/App.csproj"]).Should().Contain("without its .props");
        Directory.Exists(Path.Combine(to, "App", "obj")).Should().BeFalse();
    }

    [Theory]
    [InlineData(">True</RestoreSuccess>", ">True</RestoreSuccess><CustomBeforeMicrosoftCommonTargets>/src/evil.xml</CustomBeforeMicrosoftCommonTargets>", "property")]
    [InlineData("$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props\" Condition", "/src/evil.props\" Condition", "import")]
    [InlineData("$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props\" Condition", "$(NuGetPackageRoot)../../src/evil.props\" Condition", "import")]
    [InlineData("$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props\" Condition", "$(NuGetPackageRoot)%2E%2E/%2E%2E/src/evil.props\" Condition", "import")]
    [InlineData("Condition=\"Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')\"", "Condition=\"$(NuGetPackageRoot.Contains('x'))\"", "property function")]
    [InlineData("Condition=\"Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')\"", "Condition=\"'$( [System.IO.File]::Exists(x))' != ''\"", "static function after whitespace")]
    [InlineData("Condition=\"Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')\"", "Condition=\"'$(NuGetPackageRoot[0])' != ''\"", "an indexer")]
    [InlineData("Condition=\"Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')\"", "Condition=\"'$( NuGetPackageRoot .Trim())' != ''\"", "instance function with whitespace")]
    [InlineData("Condition=\"Exists('$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props')\"", "Condition=\"'$(Registry:HKEY_LOCAL_MACHINE\\X)' != ''\"", "property function")]
    [InlineData("$(NuGetPackageRoot)xunit.core/2.9.3/build/xunit.core.props\" Condition", "$(NuGetPackageRoot)xunit.core/%2e%2e/%2e%2e/%2e%2e/src/evil.props\" Condition", "import")]
    [InlineData(">True</RestoreSuccess>", ">$([System.IO.File]::ReadAllText('/x'))</RestoreSuccess>", "property function")]
    [InlineData("<SourceRoot Include=\"/root/.nuget/packages/\" />", "<Compile Include=\"/tmp/x.cs\" />", "item")]
    [InlineData("</ImportGroup>", "</ImportGroup><Target Name=\"X\" />", "Target")]
    [InlineData("$(MSBuildThisFileDirectory)project.assets.json", "/tmp/assets.json", "moved assets")]
    [InlineData(">/root/.nuget/packages/</NuGetPackageRoot>", ">/src/</NuGetPackageRoot>", "package root moved")]
    [InlineData(">/root/.nuget/packages/xunit.analyzers/1.18.0</Pkgxunit_analyzers>", ">/src/evil</Pkgxunit_analyzers>", "package path outside")]
    [InlineData("<SourceRoot Include=\"/root/.nuget/packages/\" />", "<SourceRoot Include=\"/src/\" />", "source root")]
    [InlineData(">True</RestoreSuccess>", ">&#36;([System.IO.File]::ReadAllText('/x'))</RestoreSuccess>", "encoded property function")]
    [InlineData(">True</RestoreSuccess>", ">$(SomethingElse)</RestoreSuccess>", "built from other properties")]
    public void NuGetImportProblem_RejectsAnythingElse(string from, string to, string what)
    {
        var tampered = RealProps.Replace(from, to);
        tampered.Should().NotBe(RealProps);

        BuildChecker.NuGetImportProblem(tampered).Should().NotBeNull(what);
    }

    [Theory]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{},"/src/":{}}}""")]
    [InlineData("""{"packageFolders":{"/tmp/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","path":"../../src"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","path":"/src/x"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("not json")]
    [InlineData("""{"libraries":{"x/1":{"type":"package"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"project":{"restore":{"packagesPath":"/src/"}}}""")]
    [InlineData("""{"targets":{"net10.0":{"x/1":{"build":{"../../../src/evil.targets":{}}}}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"project":{"frameworks":{"net10.0":{"runtimeIdentifierGraphPath":"/tmp/graph.json"}}}}""")]
    [InlineData("""{"targets":{"net10.0":{"x/1":{"compile":{"C:\\evil.dll":{}}}}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"G/1.0.0":{"type":"project","path":"../../../../etc/G.csproj"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"G/1.0.0":{"type":"project","path":"../../src/G/evil.props"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"project":{"restore":{"path":"../../../etc"}}}""")]
    [InlineData("""{"targets":{"net10.0":{"x/1":{"path":"../../evil.targets"}}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","path":"x/1","files":["../../evil.targets"]}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"path":"x/1","sha512":"../../evil"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","path":"\\evil"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"targets":{"net10.0":{"x/1":{"compile":{"\\evil.dll":{}}}}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"type":"package","path":"x/1","sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg==","msbuildProject":"../../evil.csproj"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"type":"package","path":"x/1"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"x/1":{"type":"package","path":"x/1","sha512":7}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"libraries":{"G/1.0.0":{"type":"project","path":"../../src/G/evil/../../../../etc/x","path":"../../src/G/G.csproj"}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"project":{"restore":{"packagesPath":"/src/","packagesPath":"/root/.nuget/packages/"}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"../outside":{}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"..":{}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"project":{"frameworks":{"net10.0":{"x":".."}}}}""")]
    [InlineData("""{"packageFolders":{"/root/.nuget/packages/":{}},"\uD800":{}}""")]
    [InlineData("""{"libraries":{"x/1":{"type":"package","path":"x/\uDC00","sha512":"/6IgWhFml9eVnMWpnLHi7NzZQdZxiEnTlmHRZpq8Ki8vCkODW3/p9t3t+hsHWEhpLhwbHKOgL4cQ4ABZ2At1pg=="}},"packageFolders":{"/root/.nuget/packages/":{}}}""")]
    public void AssetsProblem_RejectsOtherPackageFoldersAndPaths(string json)
    {
        BuildChecker.AssetsProblem(RealAssets, "tests/G.Tests").Should().BeNull();
        BuildChecker.AssetsProblem(json, "tests/G.Tests").Should().NotBeNull();
    }

    [Fact]
    public void AssetsProblem_AcceptsAProjectReferenceInsideTheProject()
    {
        // As NuGet writes a ProjectReference from tests/G.Tests to src/G
        const string json = """{"libraries":{"G/1.0.0":{"type":"project","path":"../../src/G/G.csproj","msbuildProject":"../../src/G/G.csproj"}},"packageFolders":{"/root/.nuget/packages/":{}}}""";

        BuildChecker.AssetsProblem(json, "tests/G.Tests").Should().BeNull();
    }

    [Fact]
    public void CopyRestoreOutputs_CopiesOnlyWhatTheBuildNeeds()
    {
        var from = Path.Combine(_work, "restore");
        var to = Path.Combine(_work, "src");
        var obj = Path.Combine(from, "src", "App", "obj");
        Directory.CreateDirectory(obj);
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(obj, "project.assets.json"), RealAssets);
        File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.props"), RealProps);
        File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.targets"), RealProps);
        foreach (var name in new[] { "project.nuget.cache", "App.csproj.nuget.dgspec.json", "Evil.targets" })
            File.WriteAllText(Path.Combine(obj, name), "x");
        File.WriteAllText(Path.Combine(from, "src", "App", "Program.cs"), "changed by restore");

        BuildChecker.CopyRestoreOutputs(from, to, ["src/App/App.csproj"]).Should().BeNull();

        Directory.GetFiles(Path.Combine(to, "src", "App", "obj")).Select(Path.GetFileName).Should().BeEquivalentTo(
            "project.assets.json", "App.csproj.nuget.g.props", "App.csproj.nuget.g.targets");
        File.Exists(Path.Combine(to, "src", "App", "Program.cs")).Should().BeFalse("only restore outputs cross over");
    }

    [Fact]
    public void CopyRestoreOutputs_RefusesTamperedFiles_AndCopiesNothing()
    {
        var from = Path.Combine(_work, "restore");
        var to = Path.Combine(_work, "src");
        Directory.CreateDirectory(Path.Combine(from, "A", "obj"));
        Directory.CreateDirectory(Path.Combine(from, "B", "obj"));
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(from, "A", "obj", "project.assets.json"), RealAssets);
        File.WriteAllText(Path.Combine(from, "B", "obj", "B.csproj.nuget.g.targets"), RealProps.Replace("</ImportGroup>", "</ImportGroup><Target Name=\"X\" />"));

        var problem = BuildChecker.CopyRestoreOutputs(from, to, ["A/A.csproj", "B/B.csproj"]);

        problem.Should().Contain("B/obj/B.csproj.nuget.g.targets");
        Directory.Exists(Path.Combine(to, "A", "obj")).Should().BeFalse("nothing is copied when anything is wrong");
    }

    [Fact]
    public async Task TamperedRestoreOutputs_SkipTheBuild()
    {
        _runner.Container = (phase, outDir) =>
        {
            if (phase == "test") return new ProcessResult(0, "");
            var obj = Path.Combine(Path.GetDirectoryName(outDir)!, "restore", "src", "App", "obj");
            Directory.CreateDirectory(obj);
            File.WriteAllText(Path.Combine(obj, "App.csproj.nuget.g.props"), "<Project xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><Target Name=\"X\"/></Project>");
            return new ProcessResult(0, "");
        };

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("doesn't look like NuGet's");
        _runner.Phases.Should().Equal("restore");
    }

    [Fact]
    public async Task Restore_WorksOnItsOwnCopy_AndCantChangeWhatsTested()
    {
        string? tested = null;
        _runner.Container = (phase, outDir) =>
        {
            var root = Path.GetDirectoryName(outDir)!;
            if (phase == "restore")
            {
                // Restore-time code tampering with the source and planting a passing report
                Path.GetFileName(outDir).Should().Be("restore-out");
                File.WriteAllText(Path.Combine(root, "restore", "src", "App", "Program.cs"), "tampered");
                Directory.CreateDirectory(Path.Combine(root, "restore", "src", "App", "obj"));
                File.WriteAllText(Path.Combine(root, "restore", "src", "App", "obj", "project.assets.json"), RealAssets);
                Directory.CreateDirectory(Path.Combine(outDir, "tests"));
                File.WriteAllText(Path.Combine(outDir, "tests", "planted.trx"), "<TestRun/>");
                return new ProcessResult(0, "");
            }
            tested = File.ReadAllText(Path.Combine(root, "src", "src", "App", "Program.cs"));
            File.Exists(Path.Combine(root, "src", "src", "App", "obj", "project.assets.json")).Should().BeTrue();
            WriteTrx(Path.Combine(outDir, "tests"), 1, 1, 0, []);
            return new ProcessResult(0, "");
        };

        var result = await Check(Checker());

        tested.Should().Contain("Console.WriteLine", "the test phase builds the agents' code, not the restore copy");
        result.Status.Should().Be(BuildCheckStatus.Passed);
        result.TestsTotal.Should().Be(1, "a report planted by restore never reaches out/");
    }

    [Fact]
    public void ParseTestResults_AReportDeeperThanTheSearch_IsInconsistent()
    {
        var folder = Path.Combine(_work, "deep");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        WriteTrx(Path.Combine(folder, "a", "b", "c", "d", "e", "f", "g", "h"), 1, 0, 1, [("T.Deep", "boom")]);

        BuildChecker.ParseTestResults(folder).Consistent.Should().BeFalse("a folder deeper than the search may hold a failing report");
    }

    [Fact]
    public void ParseTestResults_ReadsATrxInAnInFolder()
    {
        // Only coverlet's coverage copies live in "In" folders; a TRX there is still a report
        var folder = Path.Combine(_work, "infolder");
        WriteTrx(folder, 1, 1, 0, [], file: "ok.trx");
        WriteTrx(Path.Combine(folder, "run", "In"), 1, 0, 1, [("T.Hidden", "boom")]);

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Failed.Should().Be(1);
        counts.FailedTests.Should().ContainSingle(t => t.Name == "T.Hidden");
    }

    [Fact]
    public void ReadLogTail_AnEmptyFile_IsEmpty()
    {
        Directory.CreateDirectory(_work);
        var path = Path.Combine(_work, "empty.log");
        File.WriteAllText(path, "");

        BuildChecker.ReadLogTail(path).Should().BeEmpty();
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static void WriteCobertura(string folder, (string File, int Line, int Hits)[] lines)
    {
        Directory.CreateDirectory(folder);
        var classes = string.Join("", lines.GroupBy(l => l.File).Select(g =>
            $"""<class filename="{g.Key}"><lines>{string.Join("", g.Select(l => $"""<line number="{l.Line}" hits="{l.Hits}"/>"""))}</lines></class>"""));
        File.WriteAllText(Path.Combine(folder, "coverage.cobertura.xml"),
            $"""<?xml version="1.0"?><coverage><sources><source>/src/</source></sources><packages><package><classes>{classes}</classes></package></packages></coverage>""");
    }

    private static void WriteTrx(string folder, int total, int passed, int failed,
        (string Name, string Message)[] failures, int notExecuted = 0, string file = "results.trx")
    {
        Directory.CreateDirectory(folder);
        var results = string.Join("", failures.Select(f =>
            $"""<UnitTestResult testName="{f.Name}" outcome="Failed"><Output><ErrorInfo><Message>{f.Message}</Message></ErrorInfo></Output></UnitTestResult>"""));
        File.WriteAllText(Path.Combine(folder, file), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>{results}</Results>
              <ResultSummary outcome="{(failed > 0 ? "Failed" : "Completed")}">
                <Counters total="{total}" executed="{total - notExecuted}" passed="{passed}" failed="{failed}" error="0" timeout="0" aborted="0" notExecuted="{notExecuted}" />
              </ResultSummary>
            </TestRun>
            """);
    }

    /// <summary>Plays the container: given the phase and the work folder's out/, writes what the scripts would and returns their exit code.</summary>
    private static class Container
    {
        /// <summary>Restore and build succeed; the test run is <paramref name="test"/>.</summary>
        public static Func<string, string, ProcessResult> Restored(Func<string, ProcessResult> test) =>
            (phase, outDir) => phase == "test" ? test(outDir) : new ProcessResult(0, "");

        /// <summary>Restore succeeds; the build container ends as <paramref name="build"/> says, and must not succeed.</summary>
        public static Func<string, string, ProcessResult> BuildEnds(Func<string, ProcessResult> build) =>
            (phase, outDir) => phase switch
            {
                "restore" => new ProcessResult(0, ""),
                "build" => build(outDir),
                _ => throw new InvalidOperationException("the tests ran after a failed build")
            };

        public static Func<string, string, ProcessResult> Passing(int total = 1, (string, int, int)[]? coverage = null, Action<string>? inspect = null) =>
            Restored(outDir =>
            {
                inspect?.Invoke(Path.GetDirectoryName(outDir)!);
                WriteTrx(Path.Combine(outDir, "tests"), total, total, 0, []);
                if (coverage is not null)
                    WriteCobertura(Path.Combine(outDir, "tests", "guid"), coverage);
                return new ProcessResult(0, "");
            });
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public List<List<string>> Calls { get; } = [];
        public List<string> Phases { get; } = [];
        public ProcessResult Version { get; set; } = new(0, "29.2.0");
        public bool ImagePresent { get; set; } = true;
        public ProcessResult Pull { get; set; } = new(0, "pulled");
        public Func<string, string, ProcessResult> Container { get; set; } = (_, _) => new ProcessResult(0, "");

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        {
            var args = arguments.ToList();
            Calls.Add(args);
            return Task.FromResult(args[0] switch
            {
                "version" => Version,
                "image" => ImagePresent ? new ProcessResult(0, "sha256:abc") : new ProcessResult(1, "No such image"),
                "pull" => Pull,
                "run" => RunContainer(args),
                _ => new ProcessResult(0, "")
            });
        }

        private ProcessResult RunContainer(List<string> args)
        {
            var mount = args.First(a => a.StartsWith("type=bind,") && a.EndsWith(",target=/out"));
            var outDir = mount["type=bind,source=".Length..^",target=/out".Length];
            var phase = Path.GetFileNameWithoutExtension(args[^1]);
            Phases.Add(phase);
            return Container(phase, outDir);
        }
    }
}
