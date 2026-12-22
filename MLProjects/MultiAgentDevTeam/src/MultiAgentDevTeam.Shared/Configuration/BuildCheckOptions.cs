namespace MultiAgentDevTeam.Shared.Configuration;

/// <summary>
/// The build-and-test check: after QA, the generated project is compiled and its tests run in a
/// throwaway Docker container, and real failures go back to the Developer and QA.
/// </summary>
public class BuildCheckOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>SDK image the project is built in; it matches the .NET 10 code the agents write.</summary>
    public string Image { get; set; } = "mcr.microsoft.com/dotnet/sdk:10.0";

    /// <summary>Fix rounds (Developer, then QA when tests are involved) after a failed check.</summary>
    public int MaxFixAttempts { get; set; } = 2;

    /// <summary>Limit for each container run (restore, then build + test).</summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>Limit for pulling the image the first time it's needed.</summary>
    public int PullTimeoutSeconds { get; set; } = 1200;

    public string Cpus { get; set; } = "2";
    public string Memory { get; set; } = "2g";

    /// <summary>
    /// The NuGet source restore is given (<c>dotnet restore --source</c>), in place of any the project names.
    /// It isn't a network allowlist: the restore container can still reach the network.
    /// </summary>
    public string PackageSource { get; set; } = "https://api.nuget.org/v3/index.json";

    /// <summary>The docker CLI to call.</summary>
    public string DockerPath { get; set; } = "docker";

    /// <summary>
    /// Where each check's copy of the project is staged, as a host path; it should be a folder only the
    /// service's user can change. Empty: straight in the system temp folder (madt-build-&lt;name&gt;), or, when the service runs in a container (ProjectOutput:HostDrivesPath set), ".madt-build" under
    /// ProjectOutput:DefaultRoot, because the Docker daemon has to see the folder too.
    /// </summary>
    public string WorkRoot { get; set; } = string.Empty;

    /// <summary>Where the Docker daemon sees the host's drives (Docker Desktop: /run/desktop/mnt/host).</summary>
    public string DaemonDrivesPath { get; set; } = "/run/desktop/mnt/host";

    /// <summary>Keep the staged copies (with bin/obj and logs) for debugging instead of deleting them.</summary>
    public bool KeepWorkFolders { get; set; }
}
