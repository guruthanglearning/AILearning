using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MultiAgentDevTeam.Orchestrator.Services;
using MultiAgentDevTeam.Shared.Configuration;
using MultiAgentDevTeam.Shared.Models;
using Xunit;

namespace MultiAgentDevTeam.IntegrationTests;

/// <summary>
/// The real BuildChecker against a real Docker daemon. Opt-in, because it needs Docker and pulls the
/// .NET SDK image and a few NuGet packages: set MADT_DOCKER_TESTS=1 to run them; otherwise they return at once.
/// </summary>
public class BuildCheckerDockerTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("MADT_DOCKER_TESTS") == "1";

    private const string AppProject = """
        ### File: src/Greeter/Greeter.csproj
        ```xml
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        ```
        """;

    private const string TestProject = """
        ### File: tests/Greeter.Tests/Greeter.Tests.csproj
        ```xml
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <IsPackable>false</IsPackable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="coverlet.collector" Version="6.0.4" />
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
            <PackageReference Include="xunit" Version="2.9.3" />
            <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
          </ItemGroup>
          <ItemGroup>
            <ProjectReference Include="../../src/Greeter/Greeter.csproj" />
          </ItemGroup>
        </Project>
        ```
        """;

    private static string Source(string body) => AppProject + $$"""

        ### File: src/Greeter/Greeting.cs
        ```csharp
        namespace Greeter;
        public static class Greeting
        {
            public static string For(string name) => {{body}};
        }
        ```
        """;

    private static string Tests(string expected) => TestProject + $$"""

        ### File: tests/Greeter.Tests/GreetingTests.cs
        ```csharp
        using Xunit;
        namespace Greeter.Tests;
        public class GreetingTests
        {
            [Fact]
            public void SaysHello() => Assert.Equal("{{expected}}", Greeter.Greeting.For("Ada"));
        }
        ```
        """;

    private static Task<BuildCheckResult> Check(string code, string tests)
    {
        var checker = new BuildChecker(Options.Create(new AgentConfiguration()), new ProcessRunner(), NullLogger<BuildChecker>.Instance);
        return checker.CheckAsync("Greeter library", Guid.NewGuid(), 1,
            new Dictionary<ArtifactType, string> { [ArtifactType.SourceCode] = code, [ArtifactType.TestResults] = tests });
    }

    [Fact]
    public async Task WorkingProject_Passes_WithMeasuredCoverage()
    {
        if (!Enabled) return;

        var result = await Check(Source("$\"Hello, {name}!\""), Tests("Hello, Ada!"));

        result.Status.Should().Be(BuildCheckStatus.Passed, result.ToMarkdown());
        result.TestsTotal.Should().Be(1);
        result.TestsPassed.Should().Be(1);
        result.CoveragePercent.Should().Be(100.0);
        result.Target.Should().Be(".buildcheck/BuildCheck.slnx");
    }

    [Fact]
    public async Task CompileError_IsReportedWithItsLocation()
    {
        if (!Enabled) return;

        var result = await Check(Source("$\"Hello, {nme}!\""), Tests("Hello, Ada!"));

        result.Status.Should().Be(BuildCheckStatus.BuildFailed, result.ToMarkdown());
        result.Errors.Should().Contain(e => e.StartsWith("src/Greeter/Greeting.cs(") && e.Contains("error CS0103"));
    }

    [Fact]
    public async Task FailingTest_IsReportedByName()
    {
        if (!Enabled) return;

        var result = await Check(Source("$\"Hi, {name}\""), Tests("Hello, Ada!"));

        result.Status.Should().Be(BuildCheckStatus.TestsFailed, result.ToMarkdown());
        result.TestsFailed.Should().Be(1);
        result.FailedTests.Should().ContainSingle().Which.Name.Should().Be("Greeter.Tests.GreetingTests.SaysHello");
        result.FailedTests[0].Message.Should().Contain("Hi, Ada");
    }
}
