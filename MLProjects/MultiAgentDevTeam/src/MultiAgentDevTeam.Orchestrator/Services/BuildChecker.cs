using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Models;

namespace MultiAgentDevTeam.Orchestrator.Services;

public interface IBuildChecker
{
    /// <summary>
    /// Builds the project in <paramref name="artifacts"/> and runs its tests in throwaway containers.
    /// Never throws for a broken project or a missing Docker: those come back as a status.
    /// </summary>
    Task<BuildCheckResult> CheckAsync(
        string requirement, Guid sessionId, int attempt, IReadOnlyDictionary<ArtifactType, string> artifacts,
        Func<string, Task>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// Stages the agents' files and runs two containers on them: <c>dotnet restore</c>, which needs the network
/// for NuGet, then <c>dotnet build</c> and <c>dotnet test</c> with coverage and no network. Generated code
/// never runs on the host. Project files with custom MSBuild logic aren't checked at all, because restore
/// evaluates them while the network is on; restore is also pinned to one package source, and packages go to
/// a Docker volume of this check's own, so nothing one check restores is used by another.
/// <para>
/// Each check gets a work folder with three parts: <c>src/</c> (the project, writable), <c>check/</c> (the
/// scripts and the generated solution, read-only) and <c>out/</c> (logs, TRX and Cobertura). Whether the build
/// and <c>dotnet test</c> succeeded comes from the container's exit code, set by the read-only script, so
/// generated code can't turn a failure into a pass by rewriting files. The test counts and coverage come from
/// reports in <c>out/</c>, which the tests could in principle alter, so they're checked for consistency.
/// </para>
/// </summary>
public partial class BuildChecker : IBuildChecker
{
    /// <summary>Script exit codes (the container's exit code). Docker itself uses 125-127, and 137 when killed.</summary>
    public const int ExitRestoreFailed = 3, ExitBuildFailed = 3, ExitTestsFailed = 4;

    public const string SolutionName = "BuildCheck.slnx";

    /// <summary>A result file larger than this is ignored: it can only come from generated code misbehaving.</summary>
    public const long MaxReportBytes = 32L * 1024 * 1024;

    /// <summary>Only the end of a log is read: that's where errors are.</summary>
    public const int MaxLogBytes = 256 * 1024;

    private const int MaxReports = 100;

    /// <summary>
    /// XML nodes (elements, attributes, text) in one report: counted while streaming, before the report is
    /// loaded, so millions of tiny elements within the byte limit can't blow up the orchestrator's memory.
    /// </summary>
    public const int MaxReportNodes = 2_000_000;

    /// <summary>
    /// How deeply XML may nest; deeper is refused before loading. Real projects, NuGet's files and the reports
    /// nest a handful of levels, and very deep nesting could exhaust the stack when the text is read back.
    /// </summary>
    public const int MaxXmlDepth = 256;

    /// <summary>All the reports of one check together; beyond it the rest are ignored.</summary>
    public const long MaxTotalReportBytes = 128L * 1024 * 1024;

    /// <summary>Distinct source lines tracked for coverage; beyond it coverage is reported as not measured.</summary>
    public const int MaxCoverageLines = 2_000_000;

    /// <summary>Distinct source files tracked for coverage; beyond it coverage is reported as not measured.</summary>
    public const int MaxCoverageFiles = 100_000;

    /// <summary>The characters of every tracked file's full path together; beyond it coverage is reported as not measured.</summary>
    public const int MaxCoveragePathChars = 16 * 1024 * 1024;

    /// <summary>A coverage report's source root longer than this isn't a real path, and the report is left out.</summary>
    public const int MaxSourceRootChars = 8192;

    private static readonly TimeSpan DockerQueryTimeout = TimeSpan.FromSeconds(60);

    // LF only: they run under sh in a Linux container. {source} is the configured package source
    private const string RestoreScript =
        "cd /src\n" +
        "dotnet restore /check/" + SolutionName + " -nologo --source '{source}' > /out/restore.log 2>&1\n" +
        "rc=$?\n" +
        "chmod -R a+rwX /src /out 2>/dev/null\n" +
        "if [ $rc -ne 0 ]; then exit 3; fi\n" +
        "exit 0\n";

    // Build and test are separate containers: the build's verdict is its own container's exit code, which code
    // run later by the tests can't change (a marker file in out/ could be written by the build's own code)
    private const string BuildScript =
        "cd /src\n" +
        "dotnet build /check/" + SolutionName + " --no-restore -nologo > /out/build.log 2>&1\n" +
        "rc=$?\n" +
        "chmod -R a+rwX /src /out 2>/dev/null\n" +
        "if [ $rc -ne 0 ]; then exit 3; fi\n" +
        "exit 0\n";

    private const string TestScript =
        "cd /src\n" +
        "dotnet test /check/" + SolutionName + " --no-build -nologo --logger trx --results-directory /out/tests " +
        "--collect:\"XPlat Code Coverage\" > /out/test.log 2>&1\n" +
        "rc=$?\n" +
        "chmod -R a+rwX /src /out 2>/dev/null\n" +
        "if [ $rc -ne 0 ]; then exit 4; fi\n" +
        "exit 0\n";

    private readonly BuildCheckOptions _options;
    private readonly ProjectOutputOptions _output;
    private readonly IProcessRunner _runner;
    private readonly ILogger<BuildChecker> _logger;

    /// <summary>
    /// A check's work folder name, from the session and attempt: a fresh GUID in it means nobody can predict it.
    /// Settable so tests can name the folder.
    /// </summary>
    public Func<Guid, int, string> WorkFolderName { get; set; } = (sessionId, attempt) => $"{sessionId:N}-{attempt}-{Guid.NewGuid():N}";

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
        var files = StagedFiles(requirement, artifacts);
        var expectTests = ExpectsTests(requirement, artifacts);
        var result = await RunCheckAsync(files, sessionId, attempt, expectTests, progress, ct);
        return result with { Attempt = attempt, InputFingerprint = Fingerprint(files), TestsExpected = expectTests };
    }

    private async Task<BuildCheckResult> RunCheckAsync(
        List<ProjectFile> files, Guid sessionId, int attempt, bool expectTests, Func<string, Task>? progress, CancellationToken ct)
    {
        if (!_options.Enabled)
            return BuildCheckResult.Skipped("it's turned off (AgentConfiguration:BuildCheck:Enabled)");

        var projects = files.Where(f => IsProject(f.Path)).Select(f => f.Path).ToList();
        if (projects.Count == 0)
            return BuildCheckResult.Skipped("the generated code has no .csproj project file to build");
        // Projects in one folder share obj/project.assets.json: each would be built against whichever restore
        // graph was written last, so the result wouldn't say anything about either
        var shared = projects.GroupBy(p => Path.GetDirectoryName(p.Replace('\\', '/')) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
            return BuildCheckResult.Skipped($"{string.Join(" and ", shared)} are in one folder and would share one obj/project.assets.json, so they can't be built reliably");

        var unsafeLogic = FindCustomBuildLogic(files);
        if (unsafeLogic is not null)
            return BuildCheckResult.Skipped($"{unsafeLogic}; restore would run it with network access, so the project wasn't built");

        var docker = await CheckDockerAsync(progress, ct);
        if (docker is not null) return docker;

        if (!Uri.TryCreate(_options.PackageSource, UriKind.Absolute, out var source)
            || source.Scheme is not ("https" or "http") || _options.PackageSource.Contains('\''))
            return BuildCheckResult.Skipped($"BuildCheck:PackageSource '{_options.PackageSource}' isn't an http(s) URL");

        var name = WorkFolderName(sessionId, attempt);
        var folders = WorkFolders(name);
        if (folders is null)
            return BuildCheckResult.Skipped("the build work folder isn't reachable from this service and from Docker");
        var (local, daemon) = folders.Value;
        // This check's own package folder: created by the first container, removed below
        var packages = $"madt-build-pkgs-{Guid.NewGuid():N}";

        var stopwatch = Stopwatch.StartNew();
        // Only a folder this check created is deleted afterwards: one that was already there isn't ours
        var created = false;
        try
        {
            // Created first, owner-only, before anything is written, so no other host user can read the project
            // while it's staged; and created exclusively where the folder is the default one
            (local, daemon) = CreateWorkFolder(local, daemon);
            created = true;
            var root = Path.GetFullPath(local);
            var src = Path.Combine(root, "src");
            var check = Path.Combine(root, "check");
            var outDir = Path.Combine(root, "out");
            // Restore gets its own copy of the project and its own log folder: it never sees src/ or out/, so
            // it can't change the code that's built and tested or leave reports for the test phase
            var restoreSrc = Path.Combine(root, "restore");
            var restoreOut = Path.Combine(root, "restore-out");
            // The build writes to its own out folder: reports its code leaves there never reach the test phase's
            var buildOut = Path.Combine(root, "build-out");
            foreach (var dir in new[] { src, check, outDir, restoreSrc, restoreOut, buildOut }) Directory.CreateDirectory(dir);
            await ProjectWriter.WriteFilesAsync(src, files, ct);
            await ProjectWriter.WriteFilesAsync(restoreSrc, files, ct);
            await WriteLfAsync(Path.Combine(check, SolutionName), GeneratedSolution(projects), ct);
            await WriteLfAsync(Path.Combine(check, "restore.sh"), RestoreScript.Replace("{source}", _options.PackageSource), ct);
            await WriteLfAsync(Path.Combine(check, "build.sh"), BuildScript, ct);
            await WriteLfAsync(Path.Combine(check, "test.sh"), TestScript, ct);
            OpenToContainer(root, [restoreSrc, restoreOut, src, outDir, buildOut], [check]);

            var restore = await RunContainerAsync(daemon, packages, sessionId, attempt, "restore", ct);
            var result = ReadRestore(restoreOut, restore);
            if (result is null)
            {
                var untrusted = CopyRestoreOutputs(restoreSrc, src, projects, ct);
                if (untrusted is not null)
                    return BuildCheckResult.Skipped($"{untrusted}, so the project wasn't built") with { Target = SolutionName, Duration = stopwatch.Elapsed };
                OpenToContainer(root, [src], []);
                var build = await RunContainerAsync(daemon, packages, sessionId, attempt, "build", ct);
                result = ReadBuild(buildOut, build);
                if (result is null)
                {
                    var test = await RunContainerAsync(daemon, packages, sessionId, attempt, "test", ct);
                    result = ReadTests(outDir, test, expectTests);
                }
            }

            return result with { Target = SolutionName, Duration = stopwatch.Elapsed };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Build check for session {SessionId} couldn't use its work folder {Folder}", sessionId, local);
            return BuildCheckResult.Skipped($"the build work folder couldn't be used: {ex.Message}");
        }
        finally
        {
            await RemoveVolumeAsync(packages);
            if (created && !_options.KeepWorkFolders) TryDelete(local);
        }
    }

    /// <summary>
    /// On a Linux or macOS host the folders are owned by this service's user, and the container's root has
    /// every capability dropped, so it can't write to them as they are (no <c>obj/</c>, no <c>restore.log</c>).
    /// <paramref name="writable"/> folders are opened to everyone (0777 folders, 0666 files) and
    /// <paramref name="readable"/> ones made readable by everyone (0755, 0644), whatever this service's umask,
    /// before a container starts; <paramref name="root"/> above them is made owner-only (0700), so no other host
    /// user can reach them. The container doesn't need the parent: Docker attaches the bind mounts itself.
    /// Windows paths, and drives that don't keep Unix modes, are left as they are.
    /// </summary>
    public static void OpenToContainer(string root, string[] writable, string[] readable)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode read = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        const UnixFileMode traverse = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var folder in writable) SetTree(folder, read | write | traverse, read | write);
            foreach (var folder in readable) SetTree(folder, read | traverse | UnixFileMode.UserWrite, read | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // A drive without Unix modes (a Windows drive seen from a container) needs none of this
        }
    }

    /// <summary>
    /// Creates the work folder and returns it, as this process and the Docker daemon reach it. The default
    /// (the service on the host, no WorkRoot) is created by the OS exclusively, under the requested name plus a
    /// random suffix, and owner-only on Linux/macOS (<see cref="Directory.CreateTempSubdirectory"/>, mkdtemp):
    /// nothing anyone made first can be taken for it. A configured or shared-drive root, which the service's
    /// user alone should be able to change, goes through <see cref="CreateOwnerOnly"/>.
    /// </summary>
    public (string Local, string Daemon) CreateWorkFolder(string local, string daemon)
    {
        if (string.IsNullOrWhiteSpace(_options.WorkRoot) && string.IsNullOrEmpty(_output.HostDrivesPath))
        {
            var created = Directory.CreateTempSubdirectory(Path.GetFileName(local) + "-").FullName;
            return (created, created);
        }
        CreateOwnerOnly(local);
        return (local, daemon);
    }

    /// <summary>
    /// Creates the work folder; on Linux or macOS as owner-only (0700), whatever the umask, so nothing written
    /// into it is readable by other host users at any point. A drive without Unix modes keeps its own. A folder
    /// (or file) already there isn't used: its name has a fresh GUID, so it was put there by someone else.
    /// </summary>
    public static void CreateOwnerOnly(string root)
    {
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException($"{root} already exists, so it isn't this check's own");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(root);
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(root, ownerOnly);
        try
        {
            File.SetUnixFileMode(root, ownerOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // A drive without Unix modes (a Windows drive seen from a container) needs none of this
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void SetTree(string folder, UnixFileMode folders, UnixFileMode files)
    {
        File.SetUnixFileMode(folder, folders);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var dir in Directory.EnumerateDirectories(folder, "*", options)) File.SetUnixFileMode(dir, folders);
        foreach (var file in Directory.EnumerateFiles(folder, "*", options)) File.SetUnixFileMode(file, files);
    }

    /// <summary>The NuGet package folder inside the containers, where the check's package volume is mounted.</summary>
    public const string ContainerPackageFolder = "/root/.nuget/packages/";

    /// <summary>
    /// Copies what a <c>--no-restore</c> build needs from each project's <c>obj/</c> in the restore copy into the
    /// project that's built: <c>project.assets.json</c> and the <c>.nuget.g.props/.targets</c> imports. They come
    /// from a container that had the network, so they're untrusted: only those names, only plain files within
    /// the report size limit, nothing reached through a link, and each must look exactly like what NuGet writes
    /// (<see cref="NuGetImportProblem"/>, <see cref="AssetsProblem"/>). Returns what was wrong, before anything is
    /// copied, or null when everything was copied.
    /// </summary>
    public static string? CopyRestoreOutputs(string from, string to, IEnumerable<string> projects, CancellationToken ct = default)
    {
        var fromRoot = Path.GetFullPath(from);
        var copies = new List<(FileInfo File, string Target)>();
        long totalBytes = 0;
        // Only the names NuGet writes for these projects (three per project), within the total report limit,
        // so the restore container can't leave the orchestrator unbounded work after its timeout
        foreach (var group in projects.Select(p => p.Replace('\\', '/')).GroupBy(p => Path.GetDirectoryName(p)?.Replace('\\', '/') ?? string.Empty))
        {
            ct.ThrowIfCancellationRequested();
            var dir = group.Key;
            var expected = new HashSet<string>(StringComparer.Ordinal) { "project.assets.json" };
            foreach (var project in group.Select(Path.GetFileName))
            {
                expected.Add($"{project}.nuget.g.props");
                expected.Add($"{project}.nuget.g.targets");
            }
            var obj = Path.GetFullPath(Path.Combine(fromRoot, dir, "obj"));
            if (!Directory.Exists(obj)) continue;
            if (LinkOnTheWay(fromRoot, obj)) return $"restore left a link at {dir}/obj";
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in expected.Select(n => new FileInfo(Path.Combine(obj, n))).Where(f => f.Exists))
            {
                ct.ThrowIfCancellationRequested();
                var name = $"{dir}/obj/{file.Name}".TrimStart('/');
                if (!IsPlainFile(file) || file.Length > MaxReportBytes) return $"restore wrote {name} as something other than a plain file of a sensible size";
                if ((totalBytes += file.Length) > MaxTotalReportBytes) return "restore wrote more than the report limit allows";
                var text = File.ReadAllText(file.FullName);
                var problem = file.Name == "project.assets.json"
                    ? AssetsProblem(text, dir)
                    : NuGetImportProblem(text, definesPackageRoot: file.Name.EndsWith(".props", StringComparison.Ordinal));
                if (problem is not null) return $"restore wrote {name}, which doesn't look like NuGet's ({problem})";
                copies.Add((file, Path.Combine(to, dir, "obj", file.Name)));
                names.Add(file.Name);
            }
            // A .targets file's imports use the NuGetPackageRoot its .props file sets
            var orphan = names.FirstOrDefault(n => n.EndsWith(".targets", StringComparison.Ordinal) && !names.Contains(n[..^".targets".Length] + ".props"));
            if (orphan is not null) return $"restore wrote {$"{dir}/obj/{orphan}".TrimStart('/')} without its .props";
        }
        foreach (var (file, target) in copies)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            file.CopyTo(target, overwrite: true);
        }
        return null;
    }

    private static readonly XNamespace MsBuild = "http://schemas.microsoft.com/developer/msbuild/2003";

    private static readonly HashSet<string> NuGetProperties = new(StringComparer.Ordinal)
        { "RestoreSuccess", "RestoreTool", "ProjectAssetsFile", "NuGetPackageRoot", "NuGetPackageFolders", "NuGetProjectStyle", "NuGetToolVersion" };

    [GeneratedRegex(@"^Pkg[A-Za-z0-9_]+$")]
    private static partial Regex PackagePathProperty();

    /// <summary>
    /// Why a <c>.nuget.g.props/.targets</c> file isn't what NuGet writes, or null when it is. Allowed: groups with
    /// conditions; NuGet's own properties and <c>Pkg*</c> package paths, as plain text; <c>SourceRoot</c> items;
    /// and imports of <c>$(NuGetPackageRoot)</c> followed by a relative path. Nothing that MSBuild would run or
    /// that points the build elsewhere (a property function, an item transform, another property such as
    /// <c>CustomBeforeMicrosoftCommonTargets</c>, an import from outside the package folder). With
    /// <paramref name="definesPackageRoot"/> (a <c>.props</c> file, imported before any <c>.targets</c>) the file
    /// must also set <c>NuGetPackageRoot</c>, before any import, under no condition but NuGet's own two, which always hold in the
    /// build: the project files can't set <c>NuGetPackageRoot</c> or <c>ExcludeRestorePackageImports</c>
    /// (<see cref="FindCustomBuildLogic"/>), so every <c>$(NuGetPackageRoot)</c> import is in the package folder.
    /// </summary>
    public static string? NuGetImportProblem(string xml, bool definesPackageRoot = false)
    {
        XDocument doc;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            // Counted while streaming first: millions of tiny elements within the size limit stay unloaded
            using (var counter = XmlReader.Create(new StringReader(xml), settings))
                if (!WithinNodeLimit(counter)) return "too many XML nodes, or nested too deeply";
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return "not XML";
        }
        // Checked on the decoded values, so an entity such as &#36;([ can't hide one
        var values = doc.Descendants().SelectMany(e => e.Attributes().Select(a => a.Value)
            .Concat(e.Nodes().OfType<XText>().Select(t => t.Value)));
        // Every $( must be a bare property reference, $(Name): anything else (a static, instance or registry
        // function, an indexer, whitespace MSBuild would trim) is an expression, not a plain value
        if (values.Any(v => v.Contains("@(", StringComparison.Ordinal) || v.Contains("%(", StringComparison.Ordinal)
                            || CountOf(v, "$(") != PlainPropertyReference.Count(v)))
            return "a property function or item transform";
        var project = doc.Root!;
        if (project.Name != MsBuild + "Project" || project.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != "ToolsVersion"))
            return "not a plain <Project>";
        var rootDefined = false;
        foreach (var group in project.Elements())
        {
            if (group.Attributes().Any(a => a.Name != "Condition")) return $"an attribute on <{group.Name.LocalName}>";
            foreach (var item in group.Elements())
            {
                if (item.HasElements) return $"nested elements in <{item.Name.LocalName}>";
                var name = item.Name.LocalName;
                if (group.Name.LocalName == "PropertyGroup" && name == "NuGetPackageRoot")
                {
                    if ((string?)group.Attribute("Condition") is not (null or RestoreImportsCondition)
                        || (string?)item.Attribute("Condition") is not (null or PackageRootUnsetCondition))
                        return "a NuGetPackageRoot under a condition of its own";
                    rootDefined = true;
                }
                var problem = group.Name.LocalName switch
                {
                    "PropertyGroup" when !NuGetProperties.Contains(name) && !PackagePathProperty().IsMatch(name) => $"the property {name}",
                    "PropertyGroup" when item.Attributes().Any(a => a.Name != "Condition") => $"an attribute on {name}",
                    "PropertyGroup" when name == "ProjectAssetsFile" && item.Value != "$(MSBuildThisFileDirectory)project.assets.json" => "a moved assets file",
                    // The imports below are trusted because $(NuGetPackageRoot) is the check's own package folder
                    "PropertyGroup" when name is "NuGetPackageRoot" or "NuGetPackageFolders" && item.Value != ContainerPackageFolder => $"{name} set to {item.Value}",
                    "PropertyGroup" when PackagePathProperty().IsMatch(name) && !IsInPackageFolder(item.Value) => $"{name} set to {item.Value}",
                    "PropertyGroup" when name != "ProjectAssetsFile" && item.Value.Contains("$(", StringComparison.Ordinal) => $"{name} built from other properties",
                    "PropertyGroup" => null,
                    "ItemGroup" when name != "SourceRoot" || item.Attributes().Any(a => a.Name != "Include" && a.Name != "Condition") => $"the item {name}",
                    "ItemGroup" when (string?)item.Attribute("Include") != ContainerPackageFolder => $"a SourceRoot of {(string?)item.Attribute("Include")}",
                    "ItemGroup" => null,
                    "ImportGroup" when name != "Import" || item.Attributes().Any(a => a.Name != "Project" && a.Name != "Condition") => $"<{name}> in an ImportGroup",
                    "ImportGroup" when !IsPackageImport((string?)item.Attribute("Project")) => $"an import of {(string?)item.Attribute("Project")}",
                    // MSBuild evaluates in document order: an import above the root's definition sees it empty
                    "ImportGroup" when definesPackageRoot && !rootDefined => "an import before NuGetPackageRoot is set",
                    "ImportGroup" => null,
                    _ => $"<{group.Name.LocalName}>"
                };
                if (problem is not null) return problem;
            }
        }
        return definesPackageRoot && !rootDefined ? "no NuGetPackageRoot" : null;
    }

    // NuGet's conditions, as it writes them
    private const string RestoreImportsCondition = " '$(ExcludeRestorePackageImports)' != 'true' ";
    private const string PackageRootUnsetCondition = " '$(NuGetPackageRoot)' == '' ";

    /// <summary>Where a rooted path in <c>project.assets.json</c> may point: the project, NuGet's folders and the SDK.</summary>
    public static readonly string[] AssetsRoots = ["/src/", "/root/.nuget/", "/usr/share/dotnet/"];

    /// <summary>The first path in <paramref name="element"/> (keys and string values) that leaves where it should.</summary>
    private static string? AssetsPathProblem(JsonElement element, string? key)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (!IsAllowedAssetsPath(property.Name, null)) return $"the path {property.Name}";
                    var problem = AssetsPathProblem(property.Value, property.Name);
                    if (problem is not null) return problem;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    var problem = AssetsPathProblem(item, key);
                    if (problem is not null) return problem;
                }
                return null;
            case JsonValueKind.String:
                var value = element.GetString()!;
                return IsAllowedAssetsPath(value, key) ? null : $"the path {value}";
            default:
                return null;
        }
    }

    private static bool IsAllowedAssetsPath(string text, string? key)
    {
        // A package hash is base64 (it may hold '/'), and nothing but one
        if (key == "sha512") return IsSha512(text);
        if (text.StartsWith('\\') || text == "..") return false;
        if (!text.Contains('/') && !text.Contains('\\')) return !(text.Length >= 2 && text[1] == ':' && char.IsLetter(text[0]));
        if (text.StartsWith("https://", StringComparison.Ordinal) || text.StartsWith("http://", StringComparison.Ordinal)) return true;
        if (text.Contains(':') || text.Split('/', '\\').Any(segment => segment == "..")) return false;
        return !text.StartsWith('/') || AssetsRoots.Any(root => text.StartsWith(root, StringComparison.Ordinal));
    }

    /// <summary>The first name that appears twice in one object, anywhere in <paramref name="element"/>, or null.</summary>
    private static string? DuplicateProperty(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                    if (!names.Add(property.Name)) return property.Name;
                return element.EnumerateObject().Select(p => DuplicateProperty(p.Value)).FirstOrDefault(d => d is not null);
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(DuplicateProperty).FirstOrDefault(d => d is not null);
            default:
                return null;
        }
    }

    private static bool IsProjectLibrary(JsonElement library) =>
        library.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "project";

    private static bool IsSha512(string text)
    {
        Span<byte> hash = stackalloc byte[64];
        return text.Length == 88 && Convert.TryFromBase64String(text, hash, out var written) && written == 64;
    }

    /// <summary>
    /// The first bad path in a library entry of the assets file: its name and every field but those
    /// <see cref="AssetsProblem"/> checked already, <c>path</c> and, for a project reference, <c>msbuildProject</c>
    /// (a project reference's may hold <c>..</c>, as long as it stays inside the project).
    /// </summary>
    private static string? LibraryPathProblem(JsonProperty library)
    {
        if (!IsAllowedAssetsPath(library.Name, null)) return $"the path {library.Name}";
        var isProject = IsProjectLibrary(library.Value);
        foreach (var field in library.Value.EnumerateObject().Where(f => f.Name != "path" && !(isProject && f.Name == "msbuildProject")))
        {
            if (!IsAllowedAssetsPath(field.Name, null)) return $"the path {field.Name}";
            var problem = AssetsPathProblem(field.Value, field.Name);
            if (problem is not null) return problem;
        }
        return null;
    }

    /// <summary>A referenced .csproj, relative to the referencing project's folder, that stays inside the project.</summary>
    private static bool IsProjectInside(string projectDir, string path)
    {
        if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':'))
            return false;
        var segments = new List<string>();
        foreach (var segment in $"{projectDir}/{path}".Split('/', '\\'))
        {
            if (segment is "" or ".") continue;
            if (segment != "..") segments.Add(segment);
            else if (segments.Count == 0) return false;
            else segments.RemoveAt(segments.Count - 1);
        }
        return true;
    }

    private static bool IsInPackageFolder(string path) =>
        path.StartsWith(ContainerPackageFolder, StringComparison.Ordinal) && path.Length > ContainerPackageFolder.Length
        && !path.Contains("$(", StringComparison.Ordinal) && IsPlainRelative(path[ContainerPackageFolder.Length..]);

    private static bool IsPackageImport(string? path)
    {
        const string root = "$(NuGetPackageRoot)";
        if (path is null || !path.StartsWith(root, StringComparison.Ordinal)) return false;
        var rest = path[root.Length..];
        return rest.Length > 0 && !rest.Contains("$(", StringComparison.Ordinal) && IsPlainRelative(rest);
    }

    /// <summary>
    /// A relative path that stays where it starts: not rooted, no <c>..</c> segment, no drive or colon, and no
    /// <c>%</c>, since MSBuild unescapes <c>%XX</c> in an import (<c>%2E%2E</c> is <c>..</c>) and NuGet never writes one.
    /// </summary>
    private static bool IsPlainRelative(string path) =>
        !path.StartsWith('/') && !path.StartsWith('\\') && !path.Contains(':') && !path.Contains('%')
        && !path.Split('/', '\\').Any(segment => segment == "..");

    /// <summary>
    /// Why a <c>project.assets.json</c> isn't what NuGet writes for this check, or null when it is: JSON whose only
    /// package folder (and restore packagesPath) is the container's own (<see cref="ContainerPackageFolder"/>);
    /// whose every library has a path, a relative one inside the package folder, or for a project library (a
    /// project reference) a <c>.csproj</c> inside the project, resolved from <paramref name="projectDir"/> (the
    /// referencing project's folder, relative); and in which every other path, key or value, in any section but
    /// <c>logs</c> (messages, not read by the build) is relative without <c>..</c>, an http(s) package source, or
    /// rooted under one of <see cref="AssetsRoots"/>.
    /// </summary>
    public static string? AssetsProblem(string json, string projectDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var rootElement = doc.RootElement;
            if (rootElement.ValueKind != JsonValueKind.Object) return "not a JSON object";
            // The checks below read one occurrence of a name; a second could say something else
            var duplicate = DuplicateProperty(rootElement);
            if (duplicate is not null) return $"the property {duplicate} twice in one object";
            if (!rootElement.TryGetProperty("packageFolders", out var folders) || folders.ValueKind != JsonValueKind.Object
                || folders.EnumerateObject().Select(f => f.Name).ToList() is not [ContainerPackageFolder])
                return $"a package folder other than {ContainerPackageFolder}";
            if (rootElement.TryGetProperty("project", out var project) && project.ValueKind == JsonValueKind.Object
                && project.TryGetProperty("restore", out var restore) && restore.ValueKind == JsonValueKind.Object
                && restore.TryGetProperty("packagesPath", out var packagesPath)
                && (packagesPath.ValueKind != JsonValueKind.String || packagesPath.GetString() != ContainerPackageFolder))
                return "a packagesPath other than the package folder";
            if (rootElement.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
                foreach (var library in libraries.EnumerateObject())
                {
                    if (library.Value.ValueKind != JsonValueKind.Object || !library.Value.TryGetProperty("path", out var path)
                        || path.ValueKind != JsonValueKind.String)
                        return $"no library path for {library.Name}";
                    var isProject = IsProjectLibrary(library.Value);
                    // NuGet hashes every package it extracts
                    if (!isProject && (!library.Value.TryGetProperty("sha512", out var hash) || hash.ValueKind != JsonValueKind.String))
                        return $"no package hash for {library.Name}";
                    if (isProject ? !IsProjectInside(projectDir, path.GetString()!) : !IsPlainRelative(path.GetString()!))
                        return $"the library path of {library.Name}";
                    if (isProject && library.Value.TryGetProperty("msbuildProject", out var msbuild)
                        && (msbuild.ValueKind != JsonValueKind.String || !IsProjectInside(projectDir, msbuild.GetString()!)))
                        return $"the project path of {library.Name}";
                }
            foreach (var section in rootElement.EnumerateObject().Where(p => p.Name != "logs"))
            {
                if (!IsAllowedAssetsPath(section.Name, null)) return $"the path {section.Name}";
                // Every library is an object with a checked path by now
                var problem = section.Name == "libraries" && section.Value.ValueKind == JsonValueKind.Object
                    ? section.Value.EnumerateObject().Select(LibraryPathProblem).FirstOrDefault(p => p is not null)
                    : AssetsPathProblem(section.Value, null);
                if (problem is not null) return $"{problem} in {section.Name}";
            }
            return null;
        }
        // A string that can't be decoded (an unpaired \uD800 escape) throws InvalidOperationException when read
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "not JSON";
        }
    }

    /// <summary>Whether any folder from just below <paramref name="root"/> down to <paramref name="path"/> is a link.</summary>
    private static bool LinkOnTheWay(string root, string path)
    {
        for (var current = path; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
            if (IsLink(current)) return true;
        return false;
    }

    // ── What gets checked ──────────────────────────────────────────────────────

    /// <summary>The Developer's and QA's files (and DevOps's, once it has run), as the project writer would write them.</summary>
    public static List<ProjectFile> StagedFiles(string requirement, IReadOnlyDictionary<ArtifactType, string> artifacts) =>
        ProjectWriter.CollectFiles(artifacts, ProjectWriter.FindRequestedFolder(requirement));

    /// <summary>
    /// A hash of the files that can change the build's outcome, so the orchestrator can tell whether DevOps
    /// changed them after the check. That's every file except a few that aren't compiled: files named
    /// Dockerfile or .dockerignore (in any casing), and workflow and docs files (.yml, .yaml, .md, any casing)
    /// under the top-level .github/. Anything else there counts: a .csproj under .github/ is built, and a
    /// .cs file there is compiled by a project at the root. The excluded files are assumed not to change what
    /// the build and tests do: a test that reads the Dockerfile itself wouldn't be re-run for a DevOps change to it.
    /// </summary>
    public static string Fingerprint(IEnumerable<ProjectFile> files)
    {
        using var sha = SHA256.Create();
        // Paths as written, casing included: on a case-sensitive file system App.csproj and app.csproj differ
        foreach (var file in files.Where(f => IsBuildInput(f.Path)).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var bytes = Encoding.UTF8.GetBytes(file.Path + "\0" + file.Content + "\0");
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    public static string Fingerprint(string requirement, IReadOnlyDictionary<ArtifactType, string> artifacts) =>
        Fingerprint(StagedFiles(requirement, artifacts));

    private static bool IsBuildInput(string path)
    {
        var name = Path.GetFileName(path);
        return !name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
               && !name.Equals(".dockerignore", StringComparison.OrdinalIgnoreCase)
               && !(path.StartsWith(".github/", StringComparison.OrdinalIgnoreCase)
                    && Path.GetExtension(path).ToLowerInvariant() is ".yml" or ".yaml" or ".md");
    }

    private static bool IsProject(string path) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>QA wrote a test project, so a run with no executed tests is a failure, not a pass.</summary>
    private static bool ExpectsTests(string requirement, IReadOnlyDictionary<ArtifactType, string> artifacts) =>
        artifacts.TryGetValue(ArtifactType.TestResults, out var tests)
        && ProjectWriter.CollectFiles(new Dictionary<ArtifactType, string> { [ArtifactType.TestResults] = tests },
            ProjectWriter.FindRequestedFolder(requirement)).Any(f => IsProject(f.Path));

    // MSBuild runs targets, tasks and response files while restore evaluates the project; NuGet sources
    // could fill the shared package cache with packages from anywhere; the restore imports are trusted
    // only because NuGetPackageRoot is the check's package folder, which a project setting it (or turning the
    // imports off and on) would change; and the SDK's import hooks (Directory.Build.* paths, CustomBefore/After*,
    // extension and obj folders, ImportByWildcard*, LanguageTargets, and any property named *Targets, *Props,
    // *TargetsPath or *PropsPath, such as CodeAnalysisTargets) would point imports somewhere else. Every staged
    // MSBuild project is screened anyway, whatever a hook points at; refusing them is a second layer
    [GeneratedRegex(@"<\s*(?<what>Target|UsingTask|Exec|Import)\b|(?<what>InitialTargets)\s*=|(?<what>RestoreSources|RestoreAdditionalProjectSources|RestoreConfigFile|RestoreFallbackFolders|RestorePackagesPath|NuGetPackageRoot|NuGetPackageFolders|ExcludeRestorePackageImports|DirectoryBuildPropsPath|DirectoryBuildTargetsPath|DirectoryPackagesPropsPath|ImportDirectoryBuild\w*|ImportDirectoryPackagesProps|CustomBefore\w*|CustomAfter\w*|ImportByWildcard\w*|ImportUserLocationsByWildcard\w*|ImportProjectExtension\w*|MSBuildProjectExtensionsPath|BaseIntermediateOutputPath|MSBuildUserExtensionsPath|MSBuildExtensionsPath\w*|AlternateCommonProps|LanguageTargets)\b|<\s*(?<what>[A-Za-z_][\w.-]*(?:Targets|Props|TargetsPath|PropsPath))[\s/>]",
        RegexOptions.IgnoreCase)]
    private static partial Regex CustomBuildLogic();

    /// <summary>Why the files can't be built safely, or null. Plain SDK-style projects pass.</summary>
    public static string? FindCustomBuildLogic(IEnumerable<ProjectFile> files)
    {
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.Path);
            if (name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase))
                return $"{file.Path} sets its own NuGet sources";
            // .user files are imported by every project next to them, like .targets
            if (name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".user", StringComparison.OrdinalIgnoreCase))
                return $"{file.Path} adds custom MSBuild logic";
            // MSBuild SDKs named there are downloaded from NuGet and run while restore evaluates the project
            if (name.Equals("global.json", StringComparison.OrdinalIgnoreCase))
            {
                var sdks = GlobalJsonProblem(file.Content);
                if (sdks is not null) return $"{file.Path} {sdks}";
                continue;
            }
            // Any file MSBuild could import, whatever it's called, is screened: a property can point an import
            // at a staged .txt as easily as at a .props
            if (!IsProject(name) && !name.EndsWith(".props", StringComparison.OrdinalIgnoreCase) && !IsMsBuildProject(file.Content)) continue;

            var match = CustomBuildLogic().Match(file.Content);
            if (match.Success)
                return $"{file.Path} uses {match.Groups["what"].Value}, custom MSBuild logic";
            var structural = ProjectXmlProblem(file.Content);
            if (structural is not null)
                return $"{file.Path} {structural}";
        }
        return null;
    }

    /// <summary>
    /// The text as MSBuild will read it: the UTF-8 bytes <see cref="ProjectWriter.WriteFilesAsync"/> writes (a leading
    /// U+FEFF becomes a byte-order mark), with a DTD skipped as MSBuild skips it, never expanded or fetched.
    /// </summary>
    private static XmlReader ReadAsWritten(string content) =>
        XmlReader.Create(new MemoryStream(new UTF8Encoding(false).GetBytes(content)),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });

    /// <summary>Whether text is an MSBuild project (XML whose root is <c>&lt;Project&gt;</c>), the only kind MSBuild imports.</summary>
    private static bool IsMsBuildProject(string content)
    {
        try
        {
            using var reader = ReadAsWritten(content);
            return reader.MoveToContent() == XmlNodeType.Element && reader.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>A global.json that names MSBuild SDKs (property names decoded, at any depth), or that can't be read.</summary>
    private static string? GlobalJsonProblem(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return NamesProperty(doc.RootElement, "msbuild-sdks") ? "names MSBuild SDKs, custom MSBuild logic" : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return "isn't valid JSON, so the SDKs it names can't be checked";
        }

        static bool NamesProperty(JsonElement element, string name) => element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || NamesProperty(p.Value, name)),
            JsonValueKind.Array => element.EnumerateArray().Any(e => NamesProperty(e, name)),
            _ => false
        };
    }

    /// <summary>
    /// What a project file pulls in, read from its parsed XML (attribute values decoded, any attribute order or
    /// quoting): an <c>&lt;Sdk&gt;</c> element, an <c>Sdk</c> attribute outside <see cref="AllowedSdks"/>, or a
    /// <c>ProjectReference</c> whose <c>Include</c> isn't a plain <c>.csproj</c> path (restore evaluates every
    /// referenced project, whatever it's called; the .csproj files are all screened). Null when it's fine.
    /// </summary>
    private static string? ProjectXmlProblem(string content)
    {
        XDocument doc;
        try
        {
            // Streamed first, like NuGet's files and the reports: too big or too deeply nested is never loaded
            using (var counter = ReadAsWritten(content))
                if (!WithinNodeLimit(counter)) return "has too many XML nodes, or nests too deeply, to be checked";
            using var reader = ReadAsWritten(content);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return "isn't valid XML, so what it pulls in can't be checked";
        }
        foreach (var element in doc.Descendants())
        {
            var name = element.Name.LocalName;
            if (name.Equals("Sdk", StringComparison.OrdinalIgnoreCase))
                return "uses <Sdk>, custom MSBuild logic";
            var sdk = element.Attributes().FirstOrDefault(a => !a.IsNamespaceDeclaration && a.Name.LocalName.Equals("Sdk", StringComparison.OrdinalIgnoreCase));
            if (sdk is not null && !AllowedSdks.Contains(sdk.Value.Trim()))
                return $"uses the SDK '{sdk.Value}', custom MSBuild logic";
            // Any property that names targets or props to import, the bare names included
            if (element.Parent?.Name.LocalName.Equals("PropertyGroup", StringComparison.OrdinalIgnoreCase) == true
                && HookSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                return $"sets {name}, an import hook";
            if (!name.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)) continue;
            var include = element.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("Include", StringComparison.OrdinalIgnoreCase))?.Value;
            if (include is not null && !PlainCsproj().IsMatch(include.Trim()))
                return $"references '{include}', which isn't a plain .csproj path";
        }
        return null;
    }

    /// <summary>A bare property reference, <c>$(Name)</c>: no whitespace, function, indexer or registry lookup.</summary>
    private static readonly Regex PlainPropertyReference = new(@"\$\([A-Za-z_][A-Za-z0-9_-]*\)", RegexOptions.Compiled);

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static readonly string[] HookSuffixes = ["Targets", "Props", "TargetsPath", "PropsPath"];

    /// <summary>The .NET SDKs a project may name; any other would be downloaded and run by restore.</summary>
    private static readonly HashSet<string> AllowedSdks = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web", "Microsoft.NET.Sdk.Worker", "Microsoft.NET.Sdk.Razor",
        "Microsoft.NET.Sdk.BlazorWebAssembly", "Microsoft.NET.Sdk.WindowsDesktop"
    };

    // One relative or absolute path to a .csproj (decoded): no properties, item lists, escapes (%3B),
    // wildcards, list separators or line breaks
    [GeneratedRegex(@"^[^$@%;*?&\r\n\t]+\.csproj$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainCsproj();

    /// <summary>A solution listing every project, so nothing QA wrote is left out.</summary>
    public static string GeneratedSolution(IEnumerable<string> projects)
    {
        var sb = new StringBuilder("<Solution>\n");
        foreach (var project in projects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            sb.Append($"  <Project Path=\"../src/{System.Security.SecurityElement.Escape(project)}\" />\n");
        return sb.Append("</Solution>\n").ToString();
    }

    private static Task WriteLfAsync(string path, string content, CancellationToken ct) =>
        File.WriteAllTextAsync(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);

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

    private async Task<ProcessResult> RunContainerAsync(
        string daemonFolder, string packages, Guid sessionId, int attempt, string phase, CancellationToken ct)
    {
        var name = $"madt-build-{sessionId.ToString("N")[..8]}-{attempt}-{phase}-{Guid.NewGuid().ToString("N")[..12]}";
        var args = ContainerArguments(name, daemonFolder, packages, phase);
        var timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);

        _logger.LogInformation("Build check {Phase} for session {SessionId} in container {Container}", phase, sessionId, name);
        try
        {
            var result = await _runner.RunAsync(_options.DockerPath, args, timeout, ct);
            // Killing the CLI at the timeout leaves the container running
            if (result.TimedOut) await RemoveContainerAsync(name);
            return result;
        }
        catch (OperationCanceledException)
        {
            // The request was cancelled: the CLI is gone, the container isn't
            await RemoveContainerAsync(name);
            throw;
        }
    }

    private async Task RemoveVolumeAsync(string volume)
    {
        // Missing is fine: the check may have stopped before a container created it
        var removed = await _runner.RunAsync(_options.DockerPath, ["volume", "rm", "-f", volume], DockerQueryTimeout, CancellationToken.None);
        if (!removed.Succeeded)
            _logger.LogWarning("Couldn't remove package volume {Volume}: {Output}", volume, FirstLine(removed.Output));
    }

    private async Task RemoveContainerAsync(string name)
    {
        var removed = await _runner.RunAsync(_options.DockerPath, ["rm", "-f", name], DockerQueryTimeout, CancellationToken.None);
        if (!removed.Succeeded)
            _logger.LogWarning("Couldn't remove build container {Container}: {Output}", name, FirstLine(removed.Output));
    }

    /// <summary>
    /// The <c>docker run</c> arguments for one phase. <c>--mount</c> rather than <c>-v</c>: a missing source
    /// folder is an error instead of a new empty folder. Only restore has network or writable packages, and it
    /// works on its own copy of the project (restore/, restore-out/), never on what's built and tested. Each phase
    /// has its own out folder (restore-out/, build-out/, out/), so only the test run's reports are read as test results.
    /// </summary>
    public List<string> ContainerArguments(string name, string daemonFolder, string packagesVolume, string phase)
    {
        var restore = phase == "restore";
        var args = new List<string>
        {
            "run", "--rm", "--name", name,
            "--cpus", _options.Cpus, "--memory", _options.Memory, "--pids-limit", "1024",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
            "--mount", $"type=bind,source={JoinDaemon(daemonFolder, restore ? "restore" : "src")},target=/src",
            "--mount", $"type=bind,source={JoinDaemon(daemonFolder, "check")},target=/check,readonly",
            "--mount", $"type=bind,source={JoinDaemon(daemonFolder, phase switch { "restore" => "restore-out", "build" => "build-out", _ => "out" })},target=/out",
            "--mount", $"type=volume,source={packagesVolume},target=/root/.nuget/packages{(restore ? "" : ",readonly")}",
            "-e", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "-e", "DOTNET_NOLOGO=1", "-e", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
        };
        if (!restore) args.AddRange(["--network", "none"]);
        args.AddRange([_options.Image, "sh", $"/check/{phase}.sh"]);
        return args;
    }

    private static string JoinDaemon(string folder, string child) =>
        folder.StartsWith('/') ? $"{folder.TrimEnd('/')}/{child}" : Path.Combine(folder, child);

    // ── Work folders ───────────────────────────────────────────────────────────

    /// <summary>
    /// The work folder as this process reaches it, and as the Docker daemon does. Run directly on the
    /// host they're the same path; in a container the host's drives are mounted at different places for each.
    /// </summary>
    public (string Local, string Daemon)? WorkFolders(string name)
    {
        var hostDrives = _output.HostDrivesPath;
        if (string.IsNullOrEmpty(hostDrives))
        {
            // By default straight in the temp folder under a name nobody can predict, not in a shared parent
            // folder: another user could create that parent first and rename entries in it while the project
            // is staged (the temp folder's sticky bit stops them doing that to ours). The daemon resolves a
            // relative path differently, so both get the absolute one
            var path = Path.GetFullPath(string.IsNullOrWhiteSpace(_options.WorkRoot)
                ? Path.Combine(Path.GetTempPath(), "madt-build-" + name)
                : Path.Combine(_options.WorkRoot, name));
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
    private BuildCheckResult? ReadRestore(string outDir, ProcessResult container)
    {
        if (container.Succeeded) return null;
        if (container.TimedOut || container.ExitCode is not ExitRestoreFailed)
            return ContainerProblem(container, "restore", testsStarted: false);

        var log = ReadLogTail(Path.Combine(outDir, "restore.log"));
        var errors = ParseErrors(log);
        return new BuildCheckResult
        {
            Status = BuildCheckStatus.BuildFailed,
            Errors = errors,
            Reason = errors.Count > 0 ? "dotnet restore failed" : $"dotnet restore failed: {LastLines(log)}"
        };
    }

    /// <summary>Null when the build container said the build succeeded, and the tests should run.</summary>
    private BuildCheckResult? ReadBuild(string outDir, ProcessResult container)
    {
        if (container.Succeeded) return null;
        if (container.TimedOut || container.ExitCode is not ExitBuildFailed)
            return ContainerProblem(container, "the build", testsStarted: false);

        var log = ReadLogTail(Path.Combine(outDir, "build.log"));
        var errors = ParseErrors(log);
        return new BuildCheckResult
        {
            Status = BuildCheckStatus.BuildFailed,
            Errors = errors,
            Reason = errors.Count > 0 ? null : $"dotnet build failed: {LastLines(log)}"
        };
    }

    private BuildCheckResult ReadTests(string outDir, ProcessResult container, bool expectTests)
    {
        // The build already passed in its own container, so anything that goes wrong here is the test run's
        if (container.TimedOut || container.ExitCode is not (0 or ExitTestsFailed))
            return ContainerProblem(container, "the test run", testsStarted: true);

        var tests = ParseTestResults(Path.Combine(outDir, "tests"));
        var coverage = ParseCoverage(Path.Combine(outDir, "tests"));
        var executed = tests.Total - tests.Skipped;

        // Counts that don't add up can't vouch for anything, whatever dotnet test returned: none of the report's
        // numbers, names or coverage are passed on, so nothing downstream takes them as tests that ran
        if (!tests.Consistent)
            return new BuildCheckResult
            {
                Status = BuildCheckStatus.TestsFailed,
                Reason = "the test reports are inconsistent or unreadable (counts that don't add up, or a report that's " +
                         "malformed, oversized, linked or can't be listed), so the run can't be trusted"
            };

        string? reason = null;
        var failed = container.ExitCode == ExitTestsFailed || tests.Failed > 0;
        if (container.ExitCode == ExitTestsFailed && tests.Failed == 0)
            reason = $"dotnet test failed: {LastLines(ReadLogTail(Path.Combine(outDir, "test.log")))}";
        else if (!failed && executed == 0 && expectTests)
        {
            failed = true;
            reason = tests.Total == 0
                ? "no tests ran: the test projects built, but no test was found"
                : "no tests ran: every test was skipped";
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

    /// <summary>The container ended without its script's verdict: a timeout, out of memory, or Docker itself failed.</summary>
    private BuildCheckResult ContainerProblem(ProcessResult container, string phase, bool testsStarted)
    {
        var status = testsStarted ? BuildCheckStatus.TestsFailed : BuildCheckStatus.BuildFailed;
        if (container.TimedOut)
            return new BuildCheckResult { Status = status, Reason = $"{phase} didn't finish within {_options.TimeoutSeconds}s" };
        if (container.ExitCode == 137)
            return new BuildCheckResult { Status = status, Reason = $"{phase} was killed, most likely out of memory (limit {_options.Memory})" };
        // 125-127: docker couldn't create or start the container. Before the tests nothing was built, so the check
        // didn't run; once the build has passed, its verdict stands and the tests are what never ran
        if (container.StartFailed || container.ExitCode is 125 or 126 or 127)
            return testsStarted
                ? new BuildCheckResult { Status = BuildCheckStatus.TestsFailed, Reason = $"the build succeeded, but the test container didn't run ({ContainerExitText(container)})" }
                : BuildCheckResult.Skipped($"the build container didn't run ({ContainerExitText(container)})");
        return new BuildCheckResult { Status = status, Reason = $"{phase} ended unexpectedly ({ContainerExitText(container)})" };
    }

    private static string ContainerExitText(ProcessResult container) =>
        container.StartFailed ? "docker couldn't be started" : $"exit {container.ExitCode}: {FirstLine(container.Output)}";

    /// <summary>The last <see cref="MaxLogBytes"/> of a log; empty when it's missing or unreadable.</summary>
    public static string ReadLogTail(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!IsPlainFile(info)) return string.Empty;
            using var stream = info.OpenRead();
            if (stream.Length > MaxLogBytes) stream.Seek(-MaxLogBytes, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    // "src/App/Program.cs(12,5): error CS0103: The name 'x' does not exist [/src/src/App/App.csproj]",
    // "error NU1101: Unable to find package Foo", "MSBUILD : error MSB1009: Project file does not exist."
    [GeneratedRegex(@"^.*(?:^|[\s:)])error(?:\s+[A-Z]{2,}\d+)?\s*:.*$", RegexOptions.Multiline)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\s+\[[^\]]+\]\s*$")]
    private static partial Regex ProjectSuffix();

    // The project is mounted at /src: "/src/App/Program.cs" is "App/Program.cs"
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

    public record TestCounts(int Total, int Passed, int Failed, int Skipped, List<FailedTest> FailedTests, bool Consistent = true);

    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>Totals and failing tests across every TRX file (one per test project).</summary>
    public static TestCounts ParseTestResults(string folder)
    {
        long total = 0, passed = 0, failed = 0, skipped = 0;
        var consistent = true;
        var failures = new List<FailedTest>();

        foreach (var doc in LoadReports(folder, "*.trx"))
        {
            // A TRX file that couldn't be read (broken, oversized, empty, past the limits) may hide a failure
            if (doc is null)
            {
                consistent = false;
                continue;
            }
            // As the logger writes it: one ResultSummary under the root, with an outcome and the report's only
            // Counters. Anything else (no counters, a second set, a total, executed or outcome count that isn't
            // a number) can't say what ran
            // A TestRun root, and its one ResultSummary the only one anywhere in the document
            var summary = doc.Root?.Name == Trx + "TestRun"
                          && doc.Descendants(Trx + "ResultSummary").ToList() is [var only] && only.Parent == doc.Root
                ? only : null;
            var counters = summary is not null && doc.Descendants(Trx + "Counters").ToList() is [var single] && single.Parent == summary
                ? single : null;
            var summaryOutcome = (string?)summary?.Attribute("outcome");
            if (counters is null || summaryOutcome is null || !CountersValid(counters)) consistent = false;
            long reportPassed = 0, reportFailed = 0, reportSkipped = 0;
            if (counters is not null)
            {
                // As the TRX logger writes them: a skipped test is in total but not in executed (notExecuted
                // stays 0 for xUnit skips), and every executed test has one outcome. long: each counter is at
                // most int.MaxValue, so these sums can't overflow
                long t = Count(counters, "total"), e = Count(counters, "executed");
                var p = PassedOutcomes.Sum(o => Count(counters, o));
                var f = FailedOutcomes.Sum(o => Count(counters, o));
                // Outcomes that don't account for every executed test (or exceed them), or more executed or
                // not-executed tests than the total, are a report that can't vouch for anything
                if (e > t || p + f != e || Count(counters, "notExecuted") > t - e) consistent = false;
                // The logger's summary is Completed when nothing failed and Failed otherwise: a summary that
                // disagrees with the counters is a report that contradicts itself
                if (summaryOutcome != (f > 0 ? "Failed" : "Completed")) consistent = false;
                total += t; passed += p; failed += f; skipped += Math.Max(t - e, 0);
                reportPassed = p;
                reportFailed = f;
                reportSkipped = Math.Max(t - e, 0);
            }

            // Nor may it list more passing or skipped tests than its counters count
            var outcomes = doc.Descendants(Trx + "UnitTestResult").Select(r => (string?)r.Attribute("outcome") ?? string.Empty).ToList();
            // Every result the logger writes has one of the TRX outcomes: one with none, or another, says nothing
            if (outcomes.Any(o => !KnownOutcomes.Contains(o, StringComparer.OrdinalIgnoreCase))) consistent = false;
            // Each executed outcome listed no more often than its own counter counts it (skips are checked below)
            if (counters is not null
                && PassedOutcomes.Concat(FailedOutcomes).Any(o => outcomes.Count(x => x.Equals(o, StringComparison.OrdinalIgnoreCase)) > Count(counters, o)))
                consistent = false;
            if (outcomes.Count(o => PassedOutcomes.Contains(o, StringComparer.OrdinalIgnoreCase)) > reportPassed
                || outcomes.Count(o => o.Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)) > reportSkipped)
                consistent = false;

            var failing = doc.Descendants(Trx + "UnitTestResult")
                .Where(r => FailedOutcomes.Contains((string?)r.Attribute("outcome") ?? string.Empty, StringComparer.OrdinalIgnoreCase)).ToList();
            // A failing result that its own report's counters don't count is a contradiction too
            if (failing.Count > reportFailed) consistent = false;
            foreach (var result in failing.Take(BuildCheckResult.MaxListed - failures.Count))
            {
                var message = result.Descendants(Trx + "Message").FirstOrDefault()?.Value ?? (string?)result.Attribute("outcome") ?? "failed";
                // The name comes from the report like the message, so it's cut the same way
                failures.Add(new FailedTest(Shorten((string?)result.Attribute("testName") ?? "unknown test"), Shorten(message)));
            }
        }
        // No real run has more tests than an int holds: a total that big is a forged report
        if (total > int.MaxValue) consistent = false;
        return new TestCounts(Clamp(total), Clamp(passed), Clamp(failed), Clamp(skipped), failures, consistent);
    }

    /// <summary>TRX outcome counters of executed tests that count as a pass; every other outcome is a failure.</summary>
    private static readonly string[] PassedOutcomes = ["passed", "warning", "completed"];

    private static readonly string[] FailedOutcomes =
        ["failed", "error", "timeout", "aborted", "inconclusive", "passedButRunAborted", "notRunnable", "disconnected", "inProgress", "pending"];

    /// <summary>Every outcome a TRX result can have (the schema's TestOutcome).</summary>
    private static readonly string[] KnownOutcomes = [.. PassedOutcomes, .. FailedOutcomes, "notExecuted"];

    /// <summary>
    /// total and executed are present (the TRX logger always writes both) and every counter that's present is a
    /// non-negative int; a missing outcome counter means 0.
    /// </summary>
    private static bool CountersValid(XElement counters) =>
        counters.Attribute("total") is not null && counters.Attribute("executed") is not null
        && PassedOutcomes.Concat(FailedOutcomes).Concat(["notExecuted", "total", "executed"])
            .Select(name => (string?)counters.Attribute(name))
            .All(value => value is null
                          || (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0));

    private static int Clamp(long value) => (int)Math.Min(value, int.MaxValue);

    /// <summary>A counter's value; missing, negative or not a number (too big included) counts as 0.</summary>
    private static long Count(XElement counters, string name) =>
        int.TryParse((string?)counters.Attribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Max(n, 0) : 0;

    /// <summary>
    /// Line coverage across every Cobertura report, 0-100; null when no line was measured. Reports are merged
    /// line by line, so two test projects covering different halves of one assembly make 100%, not 50%.
    /// </summary>
    public static double? ParseCoverage(string folder)
    {
        // A file is its full path, root and filename joined, so /src/ + App/Foo.cs and /src/App/ + Foo.cs are one
        // file. Memory stays bounded: roots are capped in length, and the stored paths together in characters
        var files = new Dictionary<string, Dictionary<int, bool>>(StringComparer.Ordinal);
        var tracked = 0;
        long pathChars = 0;
        // Coverage only adds detail, so a report that couldn't be read is left out rather than failing the run
        foreach (var doc in LoadReports(folder, "coverage.cobertura.xml").OfType<XDocument>())
        {
            var source = doc.Descendants("source").FirstOrDefault()?.Value.Trim() ?? string.Empty;
            if (source.Length > MaxSourceRootChars) continue;
            // Ending in exactly one '/', the file system root kept: "/" stays "/", "/src//" becomes "/src/"
            var prefix = source.Length > 0 ? source.Replace('\\', '/').TrimEnd('/') + "/" : string.Empty;
            foreach (var cls in doc.Descendants("class"))
            {
                var key = CoverageKey(prefix, (string?)cls.Attribute("filename") ?? string.Empty);
                files.TryGetValue(key, out var lines);
                foreach (var line in cls.Elements("lines").Elements("line"))
                {
                    if (!int.TryParse((string?)line.Attribute("number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) continue;
                    var hit = long.TryParse((string?)line.Attribute("hits"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hits) && hits > 0;
                    if (lines is not null && lines.TryGetValue(number, out var covered))
                    {
                        lines[number] = covered || hit;
                        continue;
                    }
                    // Far more lines or files than any generated project has: give up rather than grow without bound
                    if (++tracked > MaxCoverageLines) return null;
                    if (lines is null)
                    {
                        // Only a file with a measured line is kept
                        if (files.Count >= MaxCoverageFiles || (pathChars += key.Length) > MaxCoveragePathChars) return null;
                        files[key] = lines = new Dictionary<int, bool>();
                    }
                    lines[number] = hit;
                }
            }
        }
        return tracked == 0 ? null : Math.Round(100.0 * files.Values.Sum(l => l.Values.Count(v => v)) / tracked, 1);
    }

    /// <summary>
    /// Which file a class's lines belong to, as a full path: a relative filename is joined to its report's
    /// source root (<paramref name="prefix"/>, ending in '/'), an absolute one is taken as it is. So
    /// <c>/src/App.cs</c>, <c>App.cs</c> under <c>/src</c> and <c>src/App.cs</c> under <c>/</c> are one file.
    /// </summary>
    private static string CoverageKey(string prefix, string file)
    {
        var normalized = file.Replace('\\', '/');
        return Path.IsPathRooted(file) || normalized.StartsWith('/') ? normalized : prefix + normalized;
    }

    /// <summary>
    /// The reports the container wrote, within limits: no links followed, no deeper than a few folders, at
    /// most <see cref="MaxReports"/> files of up to <see cref="MaxReportBytes"/>, no DTDs. Copies coverlet
    /// leaves under an "In" folder duplicate the real reports, so they're skipped. A file that's there but
    /// can't be read (broken, oversized, empty, not a plain file, past the count or byte limits) is yielded as
    /// null, so the caller can tell a report it lost from one that was never written.
    /// </summary>
    private static IEnumerable<XDocument?> LoadReports(string folder, string pattern)
    {
        // The container creates out/tests, so it could make it a link: only a real folder inside a real out/ is
        // read. Missing is no report; a link, or a file where the folder should be, may stand for one, so it's a
        // report that couldn't be read
        if (IsLink(folder) || IsLink(Path.GetDirectoryName(Path.GetFullPath(folder))!) || File.Exists(folder))
        {
            yield return null;
            yield break;
        }
        if (!Directory.Exists(folder)) yield break;
        long totalBytes = 0;

        // Not IgnoreInaccessible: a folder that can't be listed may hold a report, so it's reported as one lost
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 6,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxReportBytes };

        var skipInFolders = pattern != "*.trx";
        // Files deeper than the search reaches can't be seen: any folder that deep means a report may be missed.
        // Nor are links followed, and a link may stand for a report: a real test run never makes one
        if (FolderBeyondDepth(folder, options.MaxRecursionDepth) || HasLink(folder, options.MaxRecursionDepth))
        {
            yield return null;
            yield break;
        }

        var count = 0;
        using var files = Directory.EnumerateFiles(folder, pattern, options).GetEnumerator();
        while (true)
        {
            string file;
            try
            {
                if (!files.MoveNext()) break;
                file = files.Current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                file = string.Empty;
            }
            if (file.Length == 0)
            {
                yield return null;
                yield break;
            }
            // coverlet's copies in "In" folders duplicate the real reports; a TRX is never one of those copies
            if (skipInFolders && Path.GetRelativePath(folder, file).Replace('\\', '/').Split('/').Contains("In")) continue;
            if (++count > MaxReports)
            {
                yield return null;
                yield break;
            }
            var info = new FileInfo(file);
            if (!IsPlainFile(info) || info.Length > MaxReportBytes)
            {
                yield return null;
                continue;
            }
            if ((totalBytes += info.Length) > MaxTotalReportBytes)
            {
                yield return null;
                yield break;
            }

            XDocument? doc;
            try
            {
                // Too many nodes to load is a report that couldn't be read
                doc = null;
                bool withinLimit;
                using (var counter = XmlReader.Create(file, settings))
                    withinLimit = WithinNodeLimit(counter);
                if (withinLimit)
                {
                    using var reader = XmlReader.Create(file, settings);
                    doc = XDocument.Load(reader);
                }
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                doc = null;
            }
            yield return doc;
        }
    }

    /// <summary>
    /// Streams through XML counting its nodes, in constant memory: false past <see cref="MaxReportNodes"/> nodes
    /// or <see cref="MaxXmlDepth"/> levels of nesting.
    /// </summary>
    private static bool WithinNodeLimit(XmlReader reader)
    {
        long nodes = 0;
        while (reader.Read())
            if ((nodes += 1 + reader.AttributeCount) > MaxReportNodes || reader.Depth > MaxXmlDepth) return false;
        return true;
    }

    /// <summary>
    /// A file that's safe to open: present, not a link, and not empty. Opening a named pipe the container made
    /// would block the orchestrator with no timeout; a pipe or socket always has length 0, and with every
    /// capability dropped the container can't create devices. The container has exited before anything is
    /// read, so the file can't be swapped between this check and the read.
    /// </summary>
    private static bool IsPlainFile(FileInfo info) =>
        info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is null && info.Length > 0;

    /// <summary>
    /// Whether anything under <paramref name="folder"/>, file or folder, down to <paramref name="depth"/> levels,
    /// is a link (never followed), or the tree can't be listed or is too big to tell.
    /// </summary>
    private static bool HasLink(string folder, int depth)
    {
        var seen = 0;
        return Walk(new DirectoryInfo(folder), depth);

        bool Walk(DirectoryInfo dir, int levels)
        {
            try
            {
                var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
                foreach (var entry in dir.EnumerateFileSystemInfos("*", options))
                {
                    if (++seen > MaxReportFolders + MaxReports * 10) return true;
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.LinkTarget is not null) return true;
                    if (entry is DirectoryInfo sub && levels > 0 && Walk(sub, levels - 1)) return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="folder"/> has a sub-folder more than <paramref name="depth"/> levels down, where a
    /// search limited to that depth finds no files (or the folder tree is too big or can't be listed to tell).
    /// </summary>
    private static bool FolderBeyondDepth(string folder, int depth)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = depth + 1,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            var seen = 0;
            foreach (var dir in Directory.EnumerateDirectories(folder, "*", options))
            {
                if (++seen > MaxReportFolders) return true;
                if (Path.GetRelativePath(folder, dir).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length > depth) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Folders under the reports folder that are looked through; beyond it reports may be missed.</summary>
    public const int MaxReportFolders = 10_000;

    private static bool IsLink(string path)
    {
        var info = new DirectoryInfo(path);
        // A path that isn't there reports every attribute (-1), ReparsePoint included, yet a dangling link is
        // still a link: its LinkTarget says so
        var attributes = info.Attributes;
        return (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint)) || info.LinkTarget is not null;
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
