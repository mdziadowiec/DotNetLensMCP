using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Base class for RoslynService integration tests.
/// Loads the actual DotNetLensMcp solution for testing.
/// </summary>
public abstract class RoslynServiceTestBase : IAsyncLifetime
{
    protected RoslynService Service { get; private set; } = null!;
    protected string SolutionPath { get; private set; } = null!;
    protected string RoslynServicePath { get; private set; } = null!;
    protected string McpServerPath { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        // Find the solution path (go up from test bin directory)
        var currentDir = Directory.GetCurrentDirectory();
        var solutionDir = currentDir;

        while (solutionDir != null && !File.Exists(Path.Combine(solutionDir, "DotNetLensMcp.sln")))
        {
            solutionDir = Directory.GetParent(solutionDir)?.FullName;
        }

        if (solutionDir == null)
            throw new InvalidOperationException("Could not find DotNetLensMcp.sln");

        SolutionPath = Path.Combine(solutionDir, "DotNetLensMcp.sln");
        RoslynServicePath = Path.Combine(solutionDir, "src", "DotNetLens.Core", "RoslynService.cs");
        McpServerPath = Path.Combine(solutionDir, "src", "DotNetLens.Mcp", "McpServer.cs");

        Service = new RoslynService();
        var result = await Service.LoadSolutionAsync(SolutionPath);

        // Verify solution loaded successfully
        var json = JObject.FromObject(result);
        json["success"]!.Value<bool>().Should().BeTrue("Solution should load successfully");
    }

    public Task DisposeAsync()
    {
        // RoslynService doesn't implement IDisposable
        return Task.CompletedTask;
    }

    /// <summary>
    /// Asserts that a response indicates success.
    /// </summary>
    protected void AssertSuccess(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue(
            $"Expected success but got: {json["error"]}");
    }

    /// <summary>
    /// Asserts that a response indicates failure with specific error.
    /// </summary>
    protected void AssertError(object response, string? errorCodeContains = null)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeFalse();

        if (errorCodeContains != null)
        {
            // Newtonsoft keeps RoslynError's PascalCase property names ("Code").
            ((JObject)json["error"]!).GetValue("code", StringComparison.OrdinalIgnoreCase)!.Value<string>()
                .Should().Contain(errorCodeContains);
        }
    }

    /// <summary>
    /// Gets the data portion of a successful response.
    /// </summary>
    protected JToken GetData(object response)
    {
        var json = JObject.FromObject(response);
        AssertSuccess(response);
        return json["data"]!;
    }

    /// <summary>
    /// Gets where the first result of a search_symbols response is declared.
    /// </summary>
    /// <remarks>
    /// Fails when the search found nothing, so a test cannot pass without running its checks.
    /// </remarks>
    /// <returns>The absolute file path and the zero-based line and column.</returns>
    protected (string File, int Line, int Column) FirstLocation(object searchResponse)
    {
        var results = GetData(searchResponse)["results"] as JArray;
        results.Should().NotBeNullOrEmpty("the search must find the symbol the test works on");

        var location = results![0]["location"]!;
        var file = Path.GetFullPath(location["filePath"]!.Value<string>()!, Path.GetDirectoryName(SolutionPath)!);
        return (file, location["line"]!.Value<int>(), location["column"]!.Value<int>());
    }
}
