using System.Diagnostics;
using System.Reflection;
using DotNetLensLsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

[Collection("MixedSample")]
public class LspLifecycleTests
{
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Dispose_DuringLoad_ReturnsPromptlyAndCompletesSolutionLoaded()
    {
        var client = LspTestClient.Start(new LspServerOptions(SolutionPath: MixedSamplePaths.SolutionPath));
        await client.InitializeAsync(FileUri.FromLocalPath(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
        client.Server.SolutionLoaded.IsCompleted.Should().BeFalse("the load takes seconds");

        var stopwatch = Stopwatch.StartNew();
        await client.DisposeAsync();
        stopwatch.Elapsed.Should().BeLessThan(Prompt, "exit must not wait for a solution load in progress");

        await client.Server.SolutionLoaded.WaitAsync(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Dispose_WithoutInitialized_ReturnsPromptly()
    {
        var client = LspTestClient.Start(new LspServerOptions(SolutionPath: MixedSamplePaths.SolutionPath));
        await client.RequestAsync("initialize", new { processId = (int?)null, rootUri = (string?)null, capabilities = new { } });

        var stopwatch = Stopwatch.StartNew();
        await client.DisposeAsync();

        stopwatch.Elapsed.Should().BeLessThan(Prompt, "a load that never started must not be waited for");
    }

    [Fact]
    public async Task Initialized_WithUnusableSolutionPath_CompletesSolutionLoaded()
    {
        await using var client = LspTestClient.Start(new LspServerOptions(SolutionPath: "bad\0path.sln"));

        await client.InitializeAsync("file:///d%3A/x");

        await client.Server.SolutionLoaded.WaitAsync(Prompt);
    }

    [Fact]
    public void LspAssembly_HasNoMemberNamesTheSelfHostingTestsLookUp()
    {
        // The suite loads DotNetLensMcp.sln itself and takes search_symbols hits for these names.
        string[] reserved =
        [
            "RoslynService", "McpServer", "LoadSolutionAsync", "CreateSuccessResponse",
            "GetHealthCheckAsync", "SemanticQueryAsync", "EnsureSolutionLoaded", "_workspace",
        ];
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var names = typeof(LspServer).Assembly.GetTypes()
            .SelectMany(t => t.GetMembers(all).Select(m => m.Name).Append(t.Name));

        names.Where(n => reserved.Any(r => n.Contains(r, StringComparison.Ordinal)))
            .Should().BeEmpty();
    }
}
