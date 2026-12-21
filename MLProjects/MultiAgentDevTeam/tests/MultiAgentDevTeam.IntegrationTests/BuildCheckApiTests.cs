using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MultiAgentDevTeam.Orchestrator.Services;
using MultiAgentDevTeam.Shared.Interfaces;
using MultiAgentDevTeam.Shared.Models;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace MultiAgentDevTeam.IntegrationTests;

/// <summary>The build check through the HTTP API, with mocked agents and a fake checker (no Docker).</summary>
public class BuildCheckApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly List<int> _attempts = [];

    public BuildCheckApiTests(WebApplicationFactory<Program> factory)
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "test-key-buildcheck");
        _factory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(IAgent) || d.ServiceType == typeof(ISessionRepository)
                                                  || d.ServiceType == typeof(IBuildChecker)).ToList())
                services.Remove(d);

            foreach (var type in Enum.GetValues<ArtifactType>())
            {
                var mock = new Mock<IAgent>();
                mock.Setup(a => a.Name).Returns($"Mock{type}Agent");
                mock.Setup(a => a.OutputType).Returns(type);
                var content = type == ArtifactType.ReviewNotes ? "APPROVED" : $"Mock {type}";
                mock.Setup(a => a.RunAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(AgentResponse.Ok(content, $"Mock{type}Agent", TimeSpan.FromMilliseconds(5)));
                services.AddTransient(_ => mock.Object);
            }

            var repo = new Mock<ISessionRepository>();
            repo.Setup(r => r.SaveAsync(It.IsAny<SessionRecord>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            services.AddSingleton(repo.Object);

            // Fails to compile once, then passes
            var checker = new Mock<IBuildChecker>();
            checker.Setup(c => c.CheckAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<int>(),
                    It.IsAny<IReadOnlyDictionary<ArtifactType, string>>(), It.IsAny<Func<string, Task>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, Guid _, int attempt, IReadOnlyDictionary<ArtifactType, string> _, Func<string, Task>? _, CancellationToken _) =>
                {
                    lock (_attempts) _attempts.Add(attempt);
                    return attempt == 1
                        ? new BuildCheckResult { Status = BuildCheckStatus.BuildFailed, Attempt = 1, Errors = ["Program.cs(1,1): error CS1002: ; expected"] }
                        : new BuildCheckResult { Status = BuildCheckStatus.Passed, Attempt = attempt, TestsTotal = 3, TestsPassed = 3, CoveragePercent = 81.5 };
                });
            services.AddSingleton(checker.Object);
        }));
    }

    [Fact]
    public async Task POST_ApiRun_ReturnsTheBuildCheckAndReport()
    {
        var response = await _factory.CreateClient()
            .PostAsJsonAsync("/api/run", new OrchestratorRequest { Requirement = "Hello World" });

        response.IsSuccessStatusCode.Should().BeTrue();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var build = body.RootElement.GetProperty("buildCheck");
        build.GetProperty("status").GetString().Should().Be("Passed");
        build.GetProperty("attempt").GetInt32().Should().Be(2);
        build.GetProperty("coveragePercent").GetDouble().Should().Be(81.5);
        body.RootElement.GetProperty("artifacts").GetProperty("BuildReport").GetString().Should().Contain("## History");
        body.RootElement.GetProperty("agentLog").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("🔧 Fix round 1: sending the build results back to the developer");
    }

    [Fact]
    public async Task POST_ApiRunPartial_SkipBuild_HasNoBuildCheck()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/run/partial",
            new OrchestratorRequest { Requirement = "Hello World", SkipAgents = ["build"] });

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("buildCheck").ValueKind.Should().Be(JsonValueKind.Null);
        _attempts.Should().BeEmpty();
    }

    [Fact]
    public async Task RealCheckerIsRegistered()
    {
        using var scope = new WebApplicationFactory<Program>().Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<IBuildChecker>().Should().BeOfType<BuildChecker>();
        scope.ServiceProvider.GetRequiredService<IProcessRunner>().Should().BeOfType<ProcessRunner>();
    }
}
