using FluentAssertions;
using MultiAgentDevTeam.Orchestrator.Services;
using Xunit;

namespace MultiAgentDevTeam.UnitTests.Services;

/// <summary>Starts real, harmless processes (dotnet, and a sleep) to check output, exit codes and timeouts.</summary>
public class ProcessRunnerTests
{
    private readonly ProcessRunner _runner = new();

    [Fact]
    public async Task CapturesOutputAndExitCode()
    {
        var result = await _runner.RunAsync("dotnet", ["--version"], TimeSpan.FromSeconds(60));

        result.Succeeded.Should().BeTrue();
        result.ExitCode.Should().Be(0);
        result.Output.Should().MatchRegex(@"\d+\.\d+");
    }

    [Fact]
    public async Task NonZeroExit_IsNotSuccess()
    {
        var result = await _runner.RunAsync("dotnet", ["no-such-command-xyz"], TimeSpan.FromSeconds(60));

        result.Succeeded.Should().BeFalse();
        result.ExitCode.Should().NotBe(0);
        result.TimedOut.Should().BeFalse();
    }

    [Fact]
    public async Task MissingProgram_IsStartFailed()
    {
        var result = await _runner.RunAsync("definitely-not-a-real-program-xyz", [], TimeSpan.FromSeconds(5));

        result.StartFailed.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task ALineThatNeverEnds_IsCutToTheLimit()
    {
        // 8 MB with no newline: read in chunks and cut, never buffered whole
        var (file, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-Command", "[Console]::Out.Write('a' * 8000000); [Console]::Out.WriteLine(); 'done'" })
            : ("sh", new[] { "-c", "head -c 8000000 /dev/zero | tr '\\0' a; echo; echo done" });

        var result = await _runner.RunAsync(file, args, TimeSpan.FromSeconds(60));

        result.Succeeded.Should().BeTrue();
        result.Output.Length.Should().BeLessThanOrEqualTo(ProcessRunner.MaxOutputChars);
        result.Output.TrimEnd().Should().EndWith("done", "lines after the long one still arrive");
    }

    [Fact]
    public async Task AChildHoldingThePipe_CantHoldTheRunPastTheDrain()
    {
        // The shell exits at once; the background sleep keeps stdout open for 30 s
        if (OperatingSystem.IsWindows()) return; // no portable way to leave a child on the pipe here

        var started = DateTime.UtcNow;
        var result = await _runner.RunAsync("sh", ["-c", "sleep 30 & echo hi"], TimeSpan.FromSeconds(60));

        result.Succeeded.Should().BeTrue();
        result.Output.Should().Contain("hi");
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task SlowProcess_IsKilledAtTheTimeout()
    {
        var (file, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" })
            : ("sleep", new[] { "30" });

        var started = DateTime.UtcNow;
        var result = await _runner.RunAsync(file, args, TimeSpan.FromSeconds(1));

        result.TimedOut.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task CallerCancellation_Throws()
    {
        var (file, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 30" })
            : ("sleep", new[] { "30" });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var act = () => _runner.RunAsync(file, args, TimeSpan.FromSeconds(60), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
