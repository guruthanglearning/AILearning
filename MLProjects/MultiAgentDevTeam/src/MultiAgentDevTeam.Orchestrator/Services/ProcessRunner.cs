using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MultiAgentDevTeam.Orchestrator.Services;

/// <summary>How a process ended. <see cref="StartFailed"/>: it never started (the program isn't installed).</summary>
public record ProcessResult(int ExitCode, string Output, bool TimedOut = false, bool StartFailed = false)
{
    public bool Succeeded => !TimedOut && !StartFailed && ExitCode == 0;
}

/// <summary>Runs a program; behind an interface so tests never start docker.</summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default);
}

public class ProcessRunner : IProcessRunner
{
    /// <summary>Only the end of the output is kept: that's where errors are, and it bounds memory.</summary>
    public const int MaxOutputChars = 64 * 1024;

    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        void Append(string? line)
        {
            if (line is null) return;
            lock (output)
            {
                output.AppendLine(line);
                if (output.Length > MaxOutputChars * 2)
                    output.Remove(0, output.Length - MaxOutputChars);
            }
        }
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return new ProcessResult(-1, ex.Message, StartFailed: true);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return new ProcessResult(-1, Tail(output), TimedOut: true);
        }
        // Flushes the redirected streams
        process.WaitForExit();
        return new ProcessResult(process.ExitCode, Tail(output));
    }

    private static string Tail(StringBuilder output)
    {
        lock (output)
        {
            var text = output.ToString();
            return text.Length > MaxOutputChars ? text[^MaxOutputChars..] : text;
        }
    }
}
