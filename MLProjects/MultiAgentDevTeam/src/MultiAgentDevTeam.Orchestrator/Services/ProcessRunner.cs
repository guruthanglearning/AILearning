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

    /// <summary>How long to wait for the rest of the output once the process has exited or been killed.</summary>
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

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
        void Append(string line)
        {
            lock (output)
            {
                output.AppendLine(line);
                if (output.Length > MaxOutputChars * 2)
                    output.Remove(0, output.Length - MaxOutputChars);
            }
        }

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return new ProcessResult(-1, ex.Message, StartFailed: true);
        }
        var readers = Task.WhenAll(Pump(process.StandardOutput, Append), Pump(process.StandardError, Append));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            // The pipes close with the process; don't wait long for anything that inherited them
            await Task.WhenAny(readers, Task.Delay(DrainTimeout, CancellationToken.None));
            ct.ThrowIfCancellationRequested();
            return new ProcessResult(-1, Tail(output), TimedOut: true);
        }
        // The rest of the output, up to the end of both streams; a descendant that kept a pipe open
        // can't hold the run past a short drain
        try
        {
            await readers.WaitAsync(DrainTimeout, ct);
        }
        catch (TimeoutException)
        {
        }
        return new ProcessResult(process.ExitCode, Tail(output));
    }

    /// <summary>
    /// Reads a stream in fixed-size chunks and hands on whole lines, each cut to <see cref="MaxOutputChars"/>,
    /// so memory stays bounded even for a line that never ends (line-based reading would buffer all of it).
    /// </summary>
    private static async Task Pump(StreamReader reader, Action<string> append)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            foreach (var c in buffer.AsSpan(0, read))
            {
                if (c == '\n')
                {
                    append(line.ToString().TrimEnd('\r'));
                    line.Clear();
                }
                else if (line.Length < MaxOutputChars)
                {
                    line.Append(c);
                }
            }
        }
        if (line.Length > 0) append(line.ToString().TrimEnd('\r'));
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
