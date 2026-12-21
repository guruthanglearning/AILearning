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
/// container's part, writing exit codes, logs and reports into the staged .buildcheck/ folder.
/// </summary>
public class BuildCheckerTests : IDisposable
{
    private const string Requirement = "Build a hello world console app";

    private static readonly string Code = """
        ### File: src/App/App.csproj
        ```xml
        <Project Sdk="Microsoft.NET.Sdk"></Project>
        ```

        ### File: src/App/Program.cs
        ```csharp
        Console.WriteLine("Hello");
        ```
        """;

    private static readonly string Tests = """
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

    private Task<BuildCheckResult> Check(BuildChecker checker, string? code = null, string? tests = null, int attempt = 1)
    {
        var artifacts = new Dictionary<ArtifactType, string> { [ArtifactType.SourceCode] = code ?? Code };
        if (tests is not null) artifacts[ArtifactType.TestResults] = tests;
        return checker.CheckAsync(Requirement, Guid.NewGuid(), attempt, artifacts,
            m => { _progress.Add(m); return Task.CompletedTask; });
    }

    // ── Skips ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Disabled_SkipsWithoutCallingDocker()
    {
        var result = await Check(Checker(o => o.Enabled = false));

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("turned off");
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
    public async Task ContainerThatWritesNothing_IsSkippedNotFailed()
    {
        _runner.Container = (_, _) => new ProcessResult(125, "docker: invalid mount config");

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.Skipped);
        result.Reason.Should().Contain("exit 125").And.Contain("invalid mount config");
    }

    // ── Results ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Passing_ReportsTestsAndCoverage()
    {
        _runner.Container = Container.Passing(total: 4, coveredLines: 30, validLines: 40);

        var result = await Check(Checker(), tests: Tests, attempt: 2);

        result.Status.Should().Be(BuildCheckStatus.Passed);
        result.Attempt.Should().Be(2);
        result.TestsTotal.Should().Be(4);
        result.TestsPassed.Should().Be(4);
        result.CoveragePercent.Should().Be(75.0);
        result.Target.Should().Be(".buildcheck/BuildCheck.slnx");
    }

    [Fact]
    public async Task RestoreFailure_IsABuildFailureAndSkipsTheBuild()
    {
        _runner.Container = (phase, check) =>
        {
            File.WriteAllText(Path.Combine(check, "restore.log"),
                "/src/src/App/App.csproj : error NU1101: Unable to find package Nope. [/src/src/App/App.csproj]\n");
            File.WriteAllText(Path.Combine(check, "restore.exit"), "1\n");
            return new ProcessResult(0, "");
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
        _runner.Container = (_, check) =>
        {
            File.WriteAllText(Path.Combine(check, "restore.log"), "something odd\nreally odd\n");
            File.WriteAllText(Path.Combine(check, "restore.exit"), "1");
            return new ProcessResult(0, "");
        };

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("really odd");
    }

    [Fact]
    public async Task CompileErrors_AreParsedAndDeduplicated()
    {
        const string error = "/src/src/App/Program.cs(3,5): error CS0103: The name 'x' does not exist in the current context [/src/src/App/App.csproj]";
        _runner.Container = Container.Restored((_, check) =>
        {
            File.WriteAllText(Path.Combine(check, "build.log"), $"{error}\n  Build FAILED.\n{error}\n    1 Error(s)\n");
            File.WriteAllText(Path.Combine(check, "build.exit"), "1");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Errors.Should().Equal("src/App/Program.cs(3,5): error CS0103: The name 'x' does not exist in the current context");
        result.Reason.Should().BeNull();
        _runner.Phases.Should().Equal("restore", "test");
    }

    [Fact]
    public async Task BuildFailureWithoutErrorLines_ShowsTheLogTail()
    {
        _runner.Container = Container.Restored((_, check) =>
        {
            File.WriteAllText(Path.Combine(check, "build.log"), "Build FAILED.\n");
            File.WriteAllText(Path.Combine(check, "build.exit"), "1");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("Build FAILED.");
    }

    [Fact]
    public async Task FailingTests_AreListedWithTheirMessages()
    {
        _runner.Container = Container.Restored((_, check) =>
        {
            File.WriteAllText(Path.Combine(check, "build.exit"), "0");
            File.WriteAllText(Path.Combine(check, "test.exit"), "1");
            WriteTrx(check, total: 3, passed: 2, failed: 1,
                failures: [("App.Tests.GreetingTests.Prints", "Assert.Equal() Failure\n  Expected: Hello\n  Actual:   Hi")]);
        });

        var result = await Check(Checker(), tests: Tests);

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.TestsFailed.Should().Be(1);
        result.FailedTests.Should().ContainSingle().Which.Should().Be(
            new FailedTest("App.Tests.GreetingTests.Prints", "Assert.Equal() Failure Expected: Hello Actual: Hi"));
        result.Reason.Should().BeNull();
    }

    [Fact]
    public async Task TestRunThatExitsNonZeroWithoutFailures_IsStillAFailure()
    {
        _runner.Container = Container.Restored((_, check) =>
        {
            File.WriteAllText(Path.Combine(check, "build.exit"), "0");
            File.WriteAllText(Path.Combine(check, "test.exit"), "1");
            File.WriteAllText(Path.Combine(check, "test.log"), "The active test run was aborted. Reason: Test host process crashed\n");
        });

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("exited with code 1").And.Contain("Test host process crashed");
    }

    [Fact]
    public async Task TestsThatTimeOut_FailAndTheContainerIsRemoved()
    {
        _runner.Container = Container.Restored((_, check) => File.WriteAllText(Path.Combine(check, "build.exit"), "0"),
            testResult: new ProcessResult(-1, "", TimedOut: true));

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("didn't finish within 30s");
        _runner.Calls.Should().Contain(c => c[0] == "rm" && c[1] == "-f" && c[2].Contains("-test-"));
    }

    [Fact]
    public async Task TestRunStoppedWithoutTimeout_SaysSo()
    {
        _runner.Container = Container.Restored((_, check) => File.WriteAllText(Path.Combine(check, "build.exit"), "0"),
            testResult: new ProcessResult(137, "Killed"));

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.TestsFailed);
        result.Reason.Should().Contain("stopped").And.Contain("exit 137");
    }

    [Fact]
    public async Task RestoreThatTimesOut_IsABuildFailure()
    {
        _runner.Container = (_, _) => new ProcessResult(-1, "", TimedOut: true);

        var result = await Check(Checker());

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("restore didn't finish");
    }

    [Fact]
    public async Task ContainerKilledForMemory_IsABuildFailure()
    {
        _runner.Container = Container.Restored((_, _) => { }, testResult: new ProcessResult(137, ""));

        var result = await Check(Checker(o => o.Memory = "1g"));

        result.Status.Should().Be(BuildCheckStatus.BuildFailed);
        result.Reason.Should().Contain("out of memory").And.Contain("1g");
    }

    // ── Staging and container arguments ─────────────────────────────────────────

    [Fact]
    public async Task StagesFilesAndAGeneratedSolution_ThenDeletesTheWorkFolder()
    {
        string? slnx = null, script = null;
        var files = new List<string>();
        _runner.Container = Container.Passing(inspect: check =>
        {
            slnx ??= File.ReadAllText(Path.Combine(check, "BuildCheck.slnx"));
            script ??= File.ReadAllText(Path.Combine(check, "test.sh"));
            files.AddRange(Directory.EnumerateFiles(Path.GetDirectoryName(check)!, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.GetDirectoryName(check)!, f).Replace('\\', '/')));
        });

        await Check(Checker(), tests: Tests);

        slnx.Should().Contain("<Project Path=\"../src/App/App.csproj\" />")
            .And.Contain("<Project Path=\"../tests/App.Tests/App.Tests.csproj\" />");
        script.Should().NotContain("\r").And.Contain("--no-build").And.Contain("XPlat Code Coverage");
        files.Should().Contain(["src/App/Program.cs", ".buildcheck/target", ".buildcheck/restore.sh"]);
        Directory.EnumerateDirectories(_work).Should().BeEmpty("the work folder is deleted after the check");
    }

    [Fact]
    public async Task KeepWorkFolders_LeavesTheStagedCopy()
    {
        _runner.Container = Container.Passing();

        await Check(Checker(o => o.KeepWorkFolders = true));

        Directory.EnumerateDirectories(_work).Should().ContainSingle();
    }

    [Fact]
    public async Task AnAgentWrittenSolution_IsBuiltInsteadOfAGeneratedOne()
    {
        string? target = null;
        _runner.Container = Container.Passing(inspect: check => target ??= File.ReadAllText(Path.Combine(check, "target")));
        var code = Code + "\n### File: App.sln\n```\nMicrosoft Visual Studio Solution File\n```\n";

        var result = await Check(Checker(), code: code);

        target.Should().Be("App.sln");
        result.Target.Should().Be("App.sln");
    }

    [Fact]
    public async Task RestoreHasNetwork_BuildAndTestDoNot()
    {
        _runner.Container = Container.Passing();

        await Check(Checker());

        var runs = _runner.Calls.Where(c => c[0] == "run").ToList();
        runs.Should().HaveCount(2);
        runs[0].Should().NotContain("--network").And.EndWith("/src/.buildcheck/restore.sh");
        runs[1].Should().ContainInConsecutiveOrder("--network", "none").And.EndWith("/src/.buildcheck/test.sh");
        runs.Should().AllSatisfy(r => r.Should()
            .ContainInConsecutiveOrder("--cap-drop", "ALL")
            .And.ContainInConsecutiveOrder("--memory", "2g")
            .And.Contain("madt-build-nuget:/root/.nuget/packages"));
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
        var checker = Checker(o => o.WorkRoot = "");

        var folders = checker.WorkFolders("abc")!.Value;

        folders.Local.Should().Be(Path.Combine(Path.GetTempPath(), "madt-build", "abc"));
        folders.Daemon.Should().Be(folders.Local);
    }

    [Theory]
    [InlineData(@"C:\Temp\x", "/run/desktop/mnt/host/c/Temp/x")]
    [InlineData(@"D:\", "/run/desktop/mnt/host/d")]
    [InlineData("/tmp/x", null)]
    [InlineData(@"C:\Temp\..\Windows", null)]
    public void ToDaemonPath_MapsDriveLetters(string host, string? expected) =>
        BuildChecker.ToDaemonPath(host, "/run/desktop/mnt/host/").Should().Be(expected);

    [Fact]
    public void PickTarget_PrefersTheShallowestSolution() =>
        BuildChecker.PickTarget(["src/App/App.csproj", "tools/Tools.sln", "App.slnx"]).Should().Be("App.slnx");

    [Fact]
    public void PickTarget_NoSolution_IsNull() =>
        BuildChecker.PickTarget(["src/App/App.csproj"]).Should().BeNull();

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
    public void ParseCoverage_SumsReports_AndSkipsTheInCopies()
    {
        var folder = Path.Combine(_work, "cov");
        WriteCobertura(Path.Combine(folder, "a"), 10, 20);
        WriteCobertura(Path.Combine(folder, "b"), 30, 30);
        WriteCobertura(Path.Combine(folder, "run", "In", "machine"), 0, 1000);

        BuildChecker.ParseCoverage(folder).Should().Be(80.0);
    }

    [Fact]
    public void ParseCoverage_NothingMeasured_IsNull()
    {
        var folder = Path.Combine(_work, "cov0");
        WriteCobertura(Path.Combine(folder, "a"), 0, 0);
        File.WriteAllText(Path.Combine(folder, "a", "broken", "coverage.cobertura.xml").EnsureDirectory(), "<not xml");

        BuildChecker.ParseCoverage(folder).Should().BeNull();
        BuildChecker.ParseCoverage(Path.Combine(_work, "missing")).Should().BeNull();
    }

    [Fact]
    public void ParseTestResults_SumsEveryTrx_AndIgnoresBrokenFiles()
    {
        var folder = Path.Combine(_work, "trx");
        Directory.CreateDirectory(folder);
        WriteTrx(folder, 2, 2, 0, [], "a.trx");
        WriteTrx(folder, 3, 1, 2, [("T.One", "boom"), ("T.Two", "bang")], "b.trx");
        File.WriteAllText(Path.Combine(folder, "c.trx"), "<broken");

        var counts = BuildChecker.ParseTestResults(folder);

        counts.Total.Should().Be(5);
        counts.Passed.Should().Be(3);
        counts.Failed.Should().Be(2);
        counts.FailedTests.Select(t => t.Name).Should().Equal("T.One", "T.Two");
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static void WriteCobertura(string folder, int covered, int valid)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "coverage.cobertura.xml"),
            $"""<?xml version="1.0"?><coverage line-rate="0" lines-covered="{covered}" lines-valid="{valid}"></coverage>""");
    }

    private static void WriteTrx(string folder, int total, int passed, int failed,
        (string Name, string Message)[] failures, string file = "results.trx")
    {
        var tests = Path.Combine(folder, folder.EndsWith(BuildChecker.CheckFolder) ? "tests" : "");
        Directory.CreateDirectory(tests);
        var results = string.Join("", failures.Select(f =>
            $"""<UnitTestResult testName="{f.Name}" outcome="Failed"><Output><ErrorInfo><Message>{f.Message}</Message></ErrorInfo></Output></UnitTestResult>"""));
        File.WriteAllText(Path.Combine(tests, file), $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>{results}</Results>
              <ResultSummary outcome="{(failed > 0 ? "Failed" : "Completed")}">
                <Counters total="{total}" executed="{total}" passed="{passed}" failed="{failed}" error="0" timeout="0" aborted="0" notExecuted="0" />
              </ResultSummary>
            </TestRun>
            """);
    }

    /// <summary>Plays the container: given the phase and the staged .buildcheck folder, writes what the scripts would.</summary>
    private static class Container
    {
        public static Func<string, string, ProcessResult> Restored(Action<string, string> test, ProcessResult? testResult = null) =>
            (phase, check) =>
            {
                if (phase == "restore")
                {
                    File.WriteAllText(Path.Combine(check, "restore.exit"), "0\n");
                    return new ProcessResult(0, "");
                }
                test(phase, check);
                return testResult ?? new ProcessResult(0, "");
            };

        public static Func<string, string, ProcessResult> Passing(int total = 1, int coveredLines = 0, int validLines = 0, Action<string>? inspect = null) =>
            Restored((_, check) =>
            {
                inspect?.Invoke(check);
                File.WriteAllText(Path.Combine(check, "build.exit"), "0");
                File.WriteAllText(Path.Combine(check, "test.exit"), "0");
                WriteTrx(check, total, total, 0, []);
                if (validLines > 0)
                    WriteCobertura(Path.Combine(check, "tests", "guid"), coveredLines, validLines);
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
            var mount = args.First(a => a.EndsWith(":/src"));
            var folder = mount[..^":/src".Length];
            var phase = args[^1].EndsWith("restore.sh") ? "restore" : "test";
            Phases.Add(phase);
            return Container(phase, Path.Combine(folder, BuildChecker.CheckFolder));
        }
    }
}

internal static class PathTestExtensions
{
    /// <summary>Creates the file's folder and returns the path, for one-line writes in tests.</summary>
    public static string EnsureDirectory(this string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
