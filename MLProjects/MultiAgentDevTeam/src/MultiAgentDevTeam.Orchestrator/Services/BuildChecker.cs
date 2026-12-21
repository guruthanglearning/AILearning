using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Models;

namespace MultiAgentDevTeam.Orchestrator.Services;

public interface IBuildChecker
{
    /// <summary>
    /// Builds the project in <paramref name="artifacts"/> and runs its tests in a throwaway container.
    /// Never throws for a broken project or a missing Docker: those come back as a status.
    /// </summary>
    Task<BuildCheckResult> CheckAsync(
        string requirement, Guid sessionId, int attempt, IReadOnlyDictionary<ArtifactType, string> artifacts,
        Func<string, Task>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// Stages the agents' files in a work folder, then runs two containers on it: <c>dotnet restore</c>
/// (with network, for NuGet), then <c>dotnet build</c> and <c>dotnet test</c> with coverage and no network,
/// so generated code never runs on the host or reaches the internet. Results come back as files the
/// container writes to .buildcheck/ in the work folder: exit codes, logs, TRX and Cobertura reports.
/// </summary>
public partial class BuildChecker : IBuildChecker
{
    public const string CheckFolder = ".buildcheck";

    private static readonly TimeSpan DockerQueryTimeout = TimeSpan.FromSeconds(60);

    // LF only: they run under sh in a Linux container
    private const string RestoreScript =
        "cd /src\n" +
        "target=$(cat .buildcheck/target)\n" +
        "dotnet restore \"$target\" -nologo > .buildcheck/restore.log 2>&1\n" +
        "echo $? > .buildcheck/restore.exit\n" +
        "chmod -R a+rwX /src 2>/dev/null\n" +
        "exit 0\n";

    private const string TestScript =
        "cd /src\n" +
        "target=$(cat .buildcheck/target)\n" +
        "dotnet build \"$target\" --no-restore -nologo > .buildcheck/build.log 2>&1\n" +
        "code=$?\n" +
        "echo $code > .buildcheck/build.exit\n" +
        "if [ \"$code\" = \"0\" ]; then\n" +
        "  dotnet test \"$target\" --no-build -nologo --logger trx --results-directory /src/.buildcheck/tests " +
        "--collect:\"XPlat Code Coverage\" > .buildcheck/test.log 2>&1\n" +
        "  echo $? > .buildcheck/test.exit\n" +
        "fi\n" +
        "chmod -R a+rwX /src 2>/dev/null\n" +
        "exit 0\n";

    private readonly BuildCheckOptions _options;
    private readonly ProjectOutputOptions _output;
    private readonly IProcessRunner _runner;
    private readonly ILogger<BuildChecker> _logger;

    public BuildChecker(IOptions<AgentConfiguration> config, IProcessRunner runner, ILogger<BuildChecker> logger)
    {
        _options = config.Value.BuildCheck;
        _output = config.Value.ProjectOutput;
        _runner = runner;
        _logger = logger;
    }

    public async Task<BuildCheckResult> CheckAsync(
        string requirement, Guid sessionId, int attempt, IReadOnlyDictionary<ArtifactType, string> artifacts,
        Func<string, Task>? progress = null, CancellationToken ct = default)
    {
        var result = await RunCheckAsync(requirement, sessionId, attempt, artifacts, progress, ct);
        return result with { Attempt = attempt };
    }

    private async Task<BuildCheckResult> RunCheckAsync(
        string requirement, Guid sessionId, int attempt, IReadOnlyDictionary<ArtifactType, string> artifacts,
        Func<string, Task>? progress, CancellationToken ct)
    {
        if (!_options.Enabled)
            return BuildCheckResult.Skipped("it's turned off (AgentConfiguration:BuildCheck:Enabled)");

        var files = ProjectWriter.CollectFiles(artifacts, ProjectWriter.FindRequestedFolder(requirement))
            .Where(f => !f.Path.StartsWith(CheckFolder + "/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (!files.Any(f => f.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            return BuildCheckResult.Skipped("the generated code has no .csproj project file to build");

        var docker = await CheckDockerAsync(progress, ct);
        if (docker is not null) return docker;

        var folders = WorkFolders($"{sessionId.ToString("N")[..8]}-{attempt}-{Guid.NewGuid().ToString("N")[..4]}");
        if (folders is null)
            return BuildCheckResult.Skipped("the build work folder isn't reachable from this service and from Docker");
        var (local, daemon) = folders.Value;

        var stopwatch = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(local);
            var root = Path.GetFullPath(local);
            await ProjectWriter.WriteFilesAsync(root, files, ct);
            var target = await PrepareAsync(root, files, ct);

            var restore = await RunContainerAsync(daemon, sessionId, attempt, "restore", network: true, ct);
            var result = ReadRestore(root, restore);
            if (result is null)
            {
                var test = await RunContainerAsync(daemon, sessionId, attempt, "test", network: false, ct);
                result = ReadBuildAndTests(root, test);
            }

            return result with { Target = target, Duration = stopwatch.Elapsed };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Build check for session {SessionId} couldn't use its work folder {Folder}", sessionId, local);
            return BuildCheckResult.Skipped($"the build work folder couldn't be used: {ex.Message}");
        }
        finally
        {
            if (!_options.KeepWorkFolders) TryDelete(local);
        }
    }

    // ── Docker ─────────────────────────────────────────────────────────────────

    private async Task<BuildCheckResult?> CheckDockerAsync(Func<string, Task>? progress, CancellationToken ct)
    {
        var version = await _runner.RunAsync(_options.DockerPath, ["version", "--format", "{{.Server.Version}}"], DockerQueryTimeout, ct);
        if (version.StartFailed)
            return BuildCheckResult.Skipped($"Docker isn't installed here ('{_options.DockerPath}' couldn't be started)");
        if (!version.Succeeded)
            return BuildCheckResult.Skipped($"Docker isn't running or this service can't reach it ({FirstLine(version.Output)})");

        var image = await _runner.RunAsync(_options.DockerPath, ["image", "inspect", "--format", "{{.Id}}", _options.Image], DockerQueryTimeout, ct);
        if (image.Succeeded) return null;

        if (progress is not null)
            await progress($"⬇️ Pulling {_options.Image} for the build check (first time only)");
        var pull = await _runner.RunAsync(_options.DockerPath, ["pull", _options.Image],
            TimeSpan.FromSeconds(_options.PullTimeoutSeconds), ct);
        return pull.Succeeded
            ? null
            : BuildCheckResult.Skipped($"the image {_options.Image} couldn't be pulled ({(pull.TimedOut ? "timed out" : FirstLine(pull.Output))})");
    }

    private async Task<ProcessResult> RunContainerAsync(string daemonFolder, Guid sessionId, int attempt, string phase, bool network, CancellationToken ct)
    {
        var name = $"madt-build-{sessionId.ToString("N")[..8]}-{attempt}-{phase}-{Guid.NewGuid().ToString("N")[..4]}";
        var args = ContainerArguments(name, daemonFolder, phase == "restore" ? "restore.sh" : "test.sh", network);
        var timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);

        _logger.LogInformation("Build check {Phase} for session {SessionId} in container {Container}", phase, sessionId, name);
        var result = await _runner.RunAsync(_options.DockerPath, args, timeout, ct);
        if (result.TimedOut)
        {
            // Killing the CLI leaves the container running
            await _runner.RunAsync(_options.DockerPath, ["rm", "-f", name], DockerQueryTimeout, CancellationToken.None);
        }
        return result;
    }

    /// <summary>The <c>docker run</c> arguments for one phase.</summary>
    public List<string> ContainerArguments(string name, string daemonFolder, string script, bool network)
    {
        var args = new List<string>
        {
            "run", "--rm", "--name", name,
            "--cpus", _options.Cpus, "--memory", _options.Memory, "--pids-limit", "1024",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "-v", $"{daemonFolder}:/src",
            "-v", $"{_options.NuGetCacheVolume}:/root/.nuget/packages",
            "-e", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "-e", "DOTNET_NOLOGO=1", "-e", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
        };
        if (!network) args.AddRange(["--network", "none"]);
        args.AddRange([_options.Image, "sh", $"/src/{CheckFolder}/{script}"]);
        return args;
    }

    // ── Staging ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes the scripts and picks what to build: the shallowest solution the agents wrote, otherwise a
    /// generated BuildCheck.slnx listing every project.
    /// </summary>
    private static async Task<string> PrepareAsync(string root, List<ProjectFile> files, CancellationToken ct)
    {
        var check = Path.Combine(root, CheckFolder);
        Directory.CreateDirectory(check);

        var target = PickTarget(files.Select(f => f.Path));
        if (target is null)
        {
            target = $"{CheckFolder}/BuildCheck.slnx";
            await File.WriteAllTextAsync(Path.Combine(check, "BuildCheck.slnx"), GeneratedSolution(files.Select(f => f.Path)), ct);
        }

        await WriteLfAsync(Path.Combine(check, "target"), target, ct);
        await WriteLfAsync(Path.Combine(check, "restore.sh"), RestoreScript, ct);
        await WriteLfAsync(Path.Combine(check, "test.sh"), TestScript, ct);
        return target;
    }

    /// <summary>The solution closest to the project root, or null when the agents wrote none.</summary>
    public static string? PickTarget(IEnumerable<string> paths) =>
        paths.Where(p => p.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Count(c => c == '/'))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    /// <summary>A .slnx in .buildcheck/ that lists every project.</summary>
    public static string GeneratedSolution(IEnumerable<string> paths)
    {
        var sb = new StringBuilder("<Solution>\n");
        foreach (var project in paths.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            sb.Append($"  <Project Path=\"../{System.Security.SecurityElement.Escape(project)}\" />\n");
        return sb.Append("</Solution>\n").ToString();
    }

    private static Task WriteLfAsync(string path, string content, CancellationToken ct) =>
        File.WriteAllTextAsync(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);

    /// <summary>
    /// The work folder as this process reaches it, and as the Docker daemon does. Run directly on the
    /// host they're the same path; in a container the host's drives are mounted at different places for each.
    /// </summary>
    public (string Local, string Daemon)? WorkFolders(string name)
    {
        var hostDrives = _output.HostDrivesPath;
        if (string.IsNullOrEmpty(hostDrives))
        {
            var root = string.IsNullOrWhiteSpace(_options.WorkRoot)
                ? Path.Combine(Path.GetTempPath(), "madt-build")
                : _options.WorkRoot;
            var path = Path.Combine(root, name);
            return (path, path);
        }

        var hostRoot = string.IsNullOrWhiteSpace(_options.WorkRoot)
            ? _output.DefaultRoot.TrimEnd('\\', '/') + "\\.madt-build"
            : _options.WorkRoot;
        var hostPath = hostRoot.TrimEnd('\\', '/') + "\\" + name;
        var local = ProjectWriter.ToLocalPath(hostPath, hostDrives);
        var daemon = ToDaemonPath(hostPath, _options.DaemonDrivesPath);
        return local is null || daemon is null ? null : (local, daemon);
    }

    /// <summary>D:\Temp\x as the Docker daemon sees it: /run/desktop/mnt/host/d/Temp/x on Docker Desktop.</summary>
    public static string? ToDaemonPath(string hostPath, string daemonDrivesPath)
    {
        var drive = DrivePath().Match(hostPath);
        if (!drive.Success) return null;
        var rest = drive.Groups["rest"].Value.Replace('\\', '/').Trim('/');
        if (rest.Split('/').Contains("..")) return null;
        var root = $"{daemonDrivesPath.TrimEnd('/')}/{drive.Groups["letter"].Value.ToLowerInvariant()}";
        return rest.Length == 0 ? root : $"{root}/{rest}";
    }

    [GeneratedRegex(@"^(?<letter>[A-Za-z]):[\\/]?(?<rest>.*)$")]
    private static partial Regex DrivePath();

    private void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Couldn't delete build work folder {Folder}", folder);
        }
    }

    // ── Results ────────────────────────────────────────────────────────────────

    /// <summary>Null when restore succeeded and the build should go ahead.</summary>
    private BuildCheckResult? ReadRestore(string root, ProcessResult container)
    {
        var exit = ReadExit(root, "restore.exit");
        if (exit is null) return ContainerProblem(container, "restore");
        if (exit == 0) return null;

        var errors = ParseErrors(ReadLog(root, "restore.log"));
        return new BuildCheckResult
        {
            Status = BuildCheckStatus.BuildFailed,
            Errors = errors,
            Reason = errors.Count > 0 ? "dotnet restore failed" : $"dotnet restore failed: {LastLines(ReadLog(root, "restore.log"))}"
        };
    }

    private BuildCheckResult ReadBuildAndTests(string root, ProcessResult container)
    {
        var build = ReadExit(root, "build.exit");
        if (build is null) return ContainerProblem(container, "build");
        if (build != 0)
        {
            var log = ReadLog(root, "build.log");
            var errors = ParseErrors(log);
            return new BuildCheckResult
            {
                Status = BuildCheckStatus.BuildFailed,
                Errors = errors,
                Reason = errors.Count > 0 ? null : $"dotnet build failed: {LastLines(log)}"
            };
        }

        var tests = ParseTestResults(Path.Combine(root, CheckFolder, "tests"));
        var coverage = ParseCoverage(Path.Combine(root, CheckFolder, "tests"));
        var testExit = ReadExit(root, "test.exit");

        string? reason = null;
        var failed = tests.Failed > 0;
        if (testExit is null)
        {
            failed = true;
            reason = container.TimedOut
                ? $"the tests didn't finish within {_options.TimeoutSeconds}s"
                : $"the test run was stopped ({ContainerExitText(container)})";
        }
        else if (testExit != 0 && tests.Failed == 0)
        {
            failed = true;
            reason = $"dotnet test exited with code {testExit}: {LastLines(ReadLog(root, "test.log"))}";
        }

        return new BuildCheckResult
        {
            Status = failed ? BuildCheckStatus.TestsFailed : BuildCheckStatus.Passed,
            Reason = reason,
            TestsTotal = tests.Total,
            TestsPassed = tests.Passed,
            TestsFailed = tests.Failed,
            TestsSkipped = tests.Skipped,
            FailedTests = tests.FailedTests,
            CoveragePercent = coverage
        };
    }

    /// <summary>The container ended without writing its result: a timeout, out of memory, or Docker itself failed.</summary>
    private BuildCheckResult ContainerProblem(ProcessResult container, string phase)
    {
        if (container.TimedOut)
            return new BuildCheckResult
            {
                Status = BuildCheckStatus.BuildFailed,
                Reason = $"{phase} didn't finish within {_options.TimeoutSeconds}s"
            };
        if (container.ExitCode == 137)
            return new BuildCheckResult
            {
                Status = BuildCheckStatus.BuildFailed,
                Reason = $"{phase} was killed, most likely out of memory (limit {_options.Memory})"
            };
        return BuildCheckResult.Skipped($"the build container didn't run ({ContainerExitText(container)})");
    }

    private static string ContainerExitText(ProcessResult container) =>
        container.StartFailed ? "docker couldn't be started" : $"exit {container.ExitCode}: {FirstLine(container.Output)}";

    private static int? ReadExit(string root, string file)
    {
        var path = Path.Combine(root, CheckFolder, file);
        return File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var code) ? code : null;
    }

    private static string ReadLog(string root, string file)
    {
        var path = Path.Combine(root, CheckFolder, file);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    // "src/App/Program.cs(12,5): error CS0103: The name 'x' does not exist [/src/src/App/App.csproj]",
    // "error NU1101: Unable to find package Foo", "MSBUILD : error MSB1009: Project file does not exist."
    [GeneratedRegex(@"^.*(?:^|[\s:)])error(?:\s+[A-Z]{2,}\d+)?\s*:.*$", RegexOptions.Multiline)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\s+\[[^\]]+\]\s*$")]
    private static partial Regex ProjectSuffix();

    // The project is mounted at /src: "/src/src/App/Program.cs" is "src/App/Program.cs"
    [GeneratedRegex(@"(?<=^|[\s(""'])/src/")]
    private static partial Regex ContainerRoot();

    /// <summary>Distinct restore/compiler error lines, paths relative to the project folder, at most <see cref="BuildCheckResult.MaxListed"/>.</summary>
    public static List<string> ParseErrors(string log) =>
        ErrorLine().Matches(log)
            .Select(m => ContainerRoot().Replace(ProjectSuffix().Replace(m.Value.Trim(), string.Empty), string.Empty))
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(BuildCheckResult.MaxListed)
            .ToList();

    public record TestCounts(int Total, int Passed, int Failed, int Skipped, List<FailedTest> FailedTests);

    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>Totals and failing tests across every TRX file (one per test project).</summary>
    public static TestCounts ParseTestResults(string folder)
    {
        int total = 0, passed = 0, failed = 0, skipped = 0;
        var failures = new List<FailedTest>();
        if (!Directory.Exists(folder)) return new TestCounts(0, 0, 0, 0, failures);

        foreach (var file in Directory.EnumerateFiles(folder, "*.trx", SearchOption.AllDirectories))
        {
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (System.Xml.XmlException) { continue; }

            var counters = doc.Descendants(Trx + "Counters").FirstOrDefault();
            if (counters is not null)
            {
                total += Count(counters, "total");
                passed += Count(counters, "passed");
                failed += Count(counters, "failed") + Count(counters, "error") + Count(counters, "timeout") + Count(counters, "aborted");
                skipped += Count(counters, "notExecuted");
            }

            foreach (var result in doc.Descendants(Trx + "UnitTestResult")
                         .Where(r => (string?)r.Attribute("outcome") is "Failed" or "Error" or "Timeout" or "Aborted"))
            {
                if (failures.Count >= BuildCheckResult.MaxListed) break;
                var message = result.Descendants(Trx + "Message").FirstOrDefault()?.Value ?? (string?)result.Attribute("outcome") ?? "failed";
                failures.Add(new FailedTest((string?)result.Attribute("testName") ?? "unknown test", Shorten(message)));
            }
        }
        return new TestCounts(total, passed, failed, skipped, failures);
    }

    private static int Count(XElement counters, string name) =>
        int.TryParse((string?)counters.Attribute(name), out var n) ? n : 0;

    /// <summary>
    /// Line coverage across every Cobertura report, 0-100; null when none covered any lines. Copies coverlet
    /// leaves under an "In" folder are the same reports, so they're skipped.
    /// </summary>
    public static double? ParseCoverage(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        long covered = 0, valid = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "coverage.cobertura.xml", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (relative.Split('/').Contains("In")) continue;
            try
            {
                var root = XDocument.Load(file).Root;
                covered += long.TryParse((string?)root?.Attribute("lines-covered"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : 0;
                valid += long.TryParse((string?)root?.Attribute("lines-valid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
            }
            catch (System.Xml.XmlException) { }
        }
        return valid == 0 ? null : Math.Round(100.0 * covered / valid, 1);
    }

    private static string Shorten(string text)
    {
        var flat = Regex.Replace(text, @"\s+", " ").Trim();
        return flat.Length > 300 ? flat[..300] + "…" : flat;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    private static string LastLines(string text, int count = 5)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "no output" : Shorten(string.Join(" | ", lines.TakeLast(count)));
    }
}
