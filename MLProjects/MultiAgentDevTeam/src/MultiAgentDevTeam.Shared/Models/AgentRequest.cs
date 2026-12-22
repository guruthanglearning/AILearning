using System.Text.Json.Serialization;

namespace MultiAgentDevTeam.Shared.Models;

public class AgentRequest
{
    public string Task { get; init; } = string.Empty;
    public Dictionary<string, string> Context { get; init; } = new();
    public string? PreviousFeedback { get; init; }
}

/// <summary>
/// Why an agent (and therefore the pipeline) failed — lets the API return a meaningful
/// HTTP status instead of a generic 500 for problems that aren't bugs in this service.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentFailureKind>))]
public enum AgentFailureKind
{
    None,
    Internal,
    Authentication,
    RateLimited,
    Timeout,
    Upstream,
    Refused
}

public class AgentResponse
{
    public bool Success { get; init; }
    public string Content { get; init; } = string.Empty;
    public string AgentName { get; init; } = string.Empty;
    public string? ErrorMessage { get; init; }
    public AgentFailureKind FailureKind { get; init; }
    public TimeSpan Duration { get; init; }

    /// <summary>True when the model stopped because it hit the token limit, so Content is incomplete.</summary>
    public bool Truncated { get; init; }

    /// <summary>Tokens billed for the call; null when the API was never reached.</summary>
    public TokenUsage? Usage { get; init; }

    public static AgentResponse Ok(string content, string agentName, TimeSpan duration, bool truncated = false, TokenUsage? usage = null) =>
        new() { Success = true, Content = content, AgentName = agentName, Duration = duration, Truncated = truncated, Usage = usage };

    public static AgentResponse Fail(string error, string agentName, AgentFailureKind kind = AgentFailureKind.Internal, TokenUsage? usage = null) =>
        new() { Success = false, ErrorMessage = error, AgentName = agentName, FailureKind = kind, Usage = usage };
}

public class OrchestratorRequest
{
    public string Requirement { get; init; } = string.Empty;
    public List<string> SkipAgents { get; init; } = new();
    public string? StartFromAgent { get; init; }
    public int MaxReviewLoops { get; init; } = 3;

    /// <summary>Fix rounds after a failed build check; null uses AgentConfiguration:BuildCheck:MaxFixAttempts, 0 only reports.</summary>
    public int? MaxBuildFixAttempts { get; init; }
}

public class OrchestratorResponse
{
    public bool Success { get; init; }
    public Guid SessionId { get; init; }
    public Dictionary<string, string> Artifacts { get; init; } = new();
    public List<string> AgentLog { get; init; } = new();
    public string? ErrorMessage { get; init; }
    public AgentFailureKind FailureKind { get; init; }
    public TimeSpan TotalDuration { get; init; }

    /// <summary>One entry per agent call, in the order the calls were made.</summary>
    public List<TokenUsage> Usage { get; init; } = new();

    /// <summary>Sum of the per-call estimates; calls on unpriced models are left out.</summary>
    public decimal EstimatedCostUsd => Usage.Sum(u => u.EstimatedCostUsd ?? 0m);

    /// <summary>One result per tracked requirement; empty when nothing could be tracked.</summary>
    public List<RequirementResult> Requirements { get; init; } = new();

    /// <summary>The last build-and-test check; null when the check isn't wired in.</summary>
    public BuildCheckResult? BuildCheck { get; init; }

    /// <summary>Null when no requirements were tracked; otherwise false if any was not met.</summary>
    public bool? RequirementsMet => Requirements.Count == 0
        ? null
        : Requirements.All(r => r.Status != RequirementStatus.Failed);
}

/// <summary>
/// Thrown by the orchestrator when an agent fails, carrying the failure category
/// so it survives up to the HTTP layer.
/// </summary>
public class AgentFailedException(string agentName, string message, AgentFailureKind kind)
    : Exception($"Agent '{agentName}' failed: {message}")
{
    public string AgentName { get; } = agentName;
    public AgentFailureKind Kind { get; } = kind;
}
