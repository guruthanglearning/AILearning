using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace MultiAgentDevTeam.Shared.Models;

[JsonConverter(typeof(JsonStringEnumConverter<BuildCheckStatus>))]
public enum BuildCheckStatus
{
    /// <summary>The check didn't run: turned off, no .NET project, or Docker unavailable.</summary>
    Skipped,
    /// <summary>It builds and every test that ran passed.</summary>
    Passed,
    /// <summary>Restore or compile failed, so no tests ran.</summary>
    BuildFailed,
    /// <summary>It builds, but tests failed, crashed or timed out.</summary>
    TestsFailed
}

/// <summary>A test that failed, with the first lines of its error.</summary>
public record FailedTest(string Name, string Message);

/// <summary>What happened when the generated project was built and tested in a container.</summary>
public record BuildCheckResult
{
    public const int MaxListed = 25;

    public BuildCheckStatus Status { get; init; }

    /// <summary>Why the check was skipped, or a note on a failure that has no compiler errors (a timeout, a crash).</summary>
    public string? Reason { get; init; }

    /// <summary>Which check this was: 1 for the first, then one more per fix round.</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>The solution or project file that was built, relative to the project folder.</summary>
    public string? Target { get; init; }

    /// <summary>Restore and compiler errors, one per line, paths relative to the project folder.</summary>
    public List<string> Errors { get; init; } = new();

    public int TestsTotal { get; init; }
    public int TestsPassed { get; init; }
    public int TestsFailed { get; init; }
    public int TestsSkipped { get; init; }

    /// <summary>Tests that actually ran: found and not skipped.</summary>
    public int TestsExecuted => Math.Max(TestsTotal - TestsSkipped, 0);

    /// <summary>The failing tests, at most <see cref="MaxListed"/>; <see cref="TestsFailed"/> has the full count.</summary>
    public List<FailedTest> FailedTests { get; init; } = new();

    /// <summary>Line coverage measured by coverlet, 0-100; null when it couldn't be measured.</summary>
    public double? CoveragePercent { get; init; }

    public TimeSpan Duration { get; init; }

    [JsonIgnore]
    public bool Ran => Status != BuildCheckStatus.Skipped;

    /// <summary>A hash of the build inputs that were checked, so a later change to them can be spotted.</summary>
    [JsonIgnore]
    public string? InputFingerprint { get; init; }

    /// <summary>QA's test project was among the checked files, so tests had to run for the check to pass.</summary>
    [JsonIgnore]
    public bool TestsExpected { get; init; }

    public static BuildCheckResult Skipped(string reason) => new() { Status = BuildCheckStatus.Skipped, Reason = reason };

    /// <summary>One line for the run log.</summary>
    public string Summary()
    {
        var prefix = $"🔨 Build check (attempt {Attempt}):";
        return Status switch
        {
            BuildCheckStatus.Skipped => $"🔨 Build check skipped: {Reason}",
            BuildCheckStatus.BuildFailed => Errors.Count > 0
                ? $"{prefix} ❌ build failed with {Errors.Count}{(Errors.Count >= MaxListed ? "+" : "")} error(s)"
                : $"{prefix} ❌ build failed: {Reason ?? "see the build report"}",
            BuildCheckStatus.TestsFailed => $"{prefix} build ✅ · ❌ {TestLine()}{CoverageLine()}",
            _ => $"{prefix} build ✅ · {TestLine()}{CoverageLine()}"
        };
    }

    private string TestLine()
    {
        if (TestsExecuted == 0)
            return Reason is not null ? $"tests: {Reason}" : TestsTotal == 0 ? "no tests ran" : $"no tests ran (all {TestsTotal} skipped)";
        var line = $"tests {TestsPassed}/{TestsTotal} passed";
        if (TestsFailed > 0) line += $" ({TestsFailed} failed)";
        if (TestsSkipped > 0) line += $" ({TestsSkipped} skipped)";
        if (Reason is not null) line += $" — {Reason}";
        return line;
    }

    private string CoverageLine() =>
        CoveragePercent is { } c ? $" · coverage {Percent(c)}" : string.Empty;

    private static string Percent(double value) => value.ToString("F1", CultureInfo.InvariantCulture) + "%";

    /// <summary>What the Developer and QA are told after a failed check.</summary>
    public string ToFeedback()
    {
        var sb = new StringBuilder();
        sb.AppendLine("The project was built and tested in a clean .NET SDK container (`dotnet restore`, `dotnet build`, " +
                      "then `dotnet test` with no network). It failed. These are the real results, not a review:");
        AppendDetails(sb);
        return sb.ToString().TrimEnd().ReplaceLineEndings("\n");
    }

    /// <summary>Markdown for the Build Report artifact and the Verifier.</summary>
    public string ToMarkdown(IEnumerable<string>? history = null)
    {
        var sb = new StringBuilder();
        var lines = history?.ToList() ?? [];
        sb.AppendLine("# Build & Test Report");
        sb.AppendLine();
        if (Status == BuildCheckStatus.Skipped)
        {
            sb.AppendLine($"The project was **not** compiled or tested: {Reason}");
            sb.AppendLine();
            sb.AppendLine("Requirements were judged by reading the code only.");
            if (lines.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Checks run: {lines.Count}");
            }
            AppendHistory(sb, lines);
            return sb.ToString().TrimEnd().ReplaceLineEndings("\n");
        }

        sb.AppendLine("| Check | Result |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Status | {StatusText()} |");
        if (Target is not null) sb.AppendLine($"| Built | `{Target}` |");
        sb.AppendLine($"| Build | {(Status == BuildCheckStatus.BuildFailed ? "❌ failed" : "✅ succeeded")} |");
        sb.AppendLine($"| Tests | {(Status == BuildCheckStatus.BuildFailed ? "not run" : TestsExecuted == 0 ? "none ran" : $"{TestsPassed} passed, {TestsFailed} failed, {TestsSkipped} skipped of {TestsTotal}")} |");
        sb.AppendLine($"| Line coverage | {(CoveragePercent is { } c ? Percent(c) : "not measured")} |");
        // Every check run, not the attempt number of the result that stands (an earlier failure can outlive later checks)
        sb.AppendLine($"| Checks run | {(lines.Count > 0 ? lines.Count : Attempt)} |");
        AppendDetails(sb);
        AppendHistory(sb, lines);
        return sb.ToString().TrimEnd().ReplaceLineEndings("\n");
    }

    /// <summary>One summary line per check run, whatever the result that stands.</summary>
    private static void AppendHistory(StringBuilder sb, List<string> lines)
    {
        if (lines.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine("## History");
        foreach (var line in lines) sb.AppendLine($"- {line}");
    }

    private string StatusText() => Status switch
    {
        BuildCheckStatus.Passed => "✅ Passed",
        BuildCheckStatus.BuildFailed => "❌ Build failed",
        BuildCheckStatus.TestsFailed => "❌ Tests failed",
        _ => Status.ToString()
    };

    private void AppendDetails(StringBuilder sb)
    {
        if (Reason is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"Note: {Reason}");
        }
        if (Errors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"## Build errors ({Errors.Count}{(Errors.Count >= MaxListed ? "+, first ones shown" : "")})");
            foreach (var e in Errors) sb.AppendLine($"- `{e}`");
        }
        if (FailedTests.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"## Failing tests ({TestsFailed} of {TestsTotal}{(FailedTests.Count < TestsFailed ? $", first {FailedTests.Count} shown" : "")})");
            foreach (var t in FailedTests) sb.AppendLine($"- **{t.Name}**: {t.Message}");
        }
    }
}
