using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MultiAgentDevTeam.Orchestrator.Services;

/// <summary>One artifact on the page: its heading, the .md file next to the page, and a copy of its content.</summary>
public record ArtifactSection(string Heading, string File, string Markdown);

/// <summary>
/// The artifacts/index.html page written into each generated project: one expandable section per artifact.
/// Each section carries a copy of its .md file, because a page opened from disk can't read other files.
/// </summary>
public static partial class ArtifactPage
{
    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("MultiAgentDevTeam.Orchestrator.Services.ArtifactPage.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // The default encoder escapes <, > and &, so no artifact text can close the <script> it is embedded in
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // One pass, so a placeholder name inside the request or an artifact is never itself replaced
    public static string Build(string requirement, IEnumerable<ArtifactSection> sections)
    {
        var request = WebUtility.HtmlEncode(Summary(requirement));
        var data = JsonSerializer.Serialize(sections, Json);
        return Placeholder().Replace(Template.Value, m => m.Value == "__REQUEST__" ? request : data);
    }

    [GeneratedRegex("__REQUEST__|__ARTIFACTS__")]
    private static partial Regex Placeholder();

    // The request on one line; numbered steps often start with a bare "Perform the following."
    private static string Summary(string requirement)
    {
        var text = string.Join(' ', requirement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > 200 ? text[..200].TrimEnd() + "…" : text;
    }
}
