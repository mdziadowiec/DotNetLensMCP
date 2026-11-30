using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Tests for infrastructure tools: health_check, load_solution, get_project_structure
/// </summary>
public class InfrastructureTests : RoslynServiceTestBase
{
    [Fact]
    public async Task GetHealthCheck_ReturnsSolutionInfo()
    {
        // Act
        var result = await Service.GetHealthCheckAsync();

        // Assert - health check has different structure (status, solution.loaded, etc.)
        var json = JObject.FromObject(result);
        json["status"]!.Value<string>().Should().Be("Ready");
        json["solution"]!["loaded"]!.Value<bool>().Should().BeTrue();
        json["solution"]!["path"]!.Value<string>().Should().EndWith("DotNetLensMcp.sln");
    }

    [Fact]
    public async Task GetHealthCheck_DoesNotReportPartialDiagnosticCounts()
    {
        // Counting diagnostics compiles projects (33 s on a 560-project solution) and covered only
        // the first five projects, so health_check leaves errors to get_diagnostics.
        var json = JObject.FromObject(await Service.GetHealthCheckAsync());

        ((JObject)json["solution"]!).Properties().Select(p => p.Name).Should().NotContain(new[] { "errors", "warnings" });
    }

    [Fact]
    public async Task GetHealthCheck_ServerVersion_MatchesMcpServerVersion()
    {
        // health_check and the MCP initialize response must report the same version,
        // even though RoslynService and McpServer live in different assemblies.
        var mcpVersion = typeof(McpServer).Assembly.GetName().Version!.ToString(3);

        var result = await Service.GetHealthCheckAsync();

        var json = JObject.FromObject(result);
        json["serverVersion"]!.Value<string>().Should().Be(mcpVersion);
    }

    [Fact]
    public async Task LoadSolution_WithValidPath_Succeeds()
    {
        // Already loaded in InitializeAsync, but we can verify the result
        var result = await Service.LoadSolutionAsync(SolutionPath);

        AssertSuccess(result);
        var data = GetData(result);
        data["projectCount"]!.Value<int>().Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    public async Task LoadSolution_WithInvalidPath_ReturnsError()
    {
        // Arrange
        var invalidPath = @"C:\NonExistent\Fake.sln";

        // Act
        var result = await Service.LoadSolutionAsync(invalidPath);

        // Assert
        AssertError(result, ErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task GetProjectStructure_ReturnsSolutionInfo()
    {
        // Act - use correct signature: includeReferences, includeDocuments
        var result = await Service.GetProjectStructureAsync(
            includeReferences: true,
            includeDocuments: true);

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        var projects = data["projects"] as JArray;
        projects.Should().NotBeNull();
        projects!.Count.Should().BeGreaterOrEqualTo(1);

        // Project order is not part of the contract; check the two src projects by name
        foreach (var name in new[] { "DotNetLens.Core", "DotNetLens.Mcp" })
        {
            var project = projects.FirstOrDefault(p => p["name"]?.Value<string>() == name);
            project.Should().NotBeNull($"project {name} should be in the solution");
            project!["language"]!.Value<string>().Should().Be("C#");
        }
    }

    [Fact]
    public async Task GetProjectStructure_WithSummaryOnly_ReturnsMinimalInfo()
    {
        // Act
        var result = await Service.GetProjectStructureAsync(
            includeReferences: false,
            includeDocuments: false,
            summaryOnly: true);

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        var projects = data["projects"] as JArray;
        projects.Should().NotBeNull();
    }

    [Fact]
    public async Task DependencyGraph_ReturnsJsonFormat()
    {
        // Act
        var result = await Service.GetDependencyGraphAsync(format: "json");

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        data["dependencies"].Should().NotBeNull();
        data["hasCycles"].Should().NotBeNull();
    }

    [Fact]
    public async Task DependencyGraph_ReturnsMermaidFormat()
    {
        // Act
        var result = await Service.GetDependencyGraphAsync(format: "mermaid");

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        data["graph"]!.Value<string>().Should().Contain("graph");
    }

    [Fact]
    public async Task Paths_AreRelativeByDefault()
    {
        // Act - search for a symbol to get file paths
        var result = await Service.SearchSymbolsAsync("RoslynService", kind: "Class", maxResults: 1);

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        var symbols = data["results"] as JArray;
        symbols.Should().NotBeNull();
        symbols!.Count.Should().BeGreaterThan(0);

        // Path is inside location object
        var location = symbols[0]["location"];
        location.Should().NotBeNull();
        var filePath = location!["filePath"]?.Value<string>();
        filePath.Should().NotBeNull();
        filePath.Should().NotStartWith("C:");
        filePath.Should().NotStartWith("/");
        // Should use forward slashes for cross-platform consistency
        filePath.Should().NotContain("\\");
        // Should be a relative path like "src/RoslynService.cs"
        filePath.Should().StartWith("src/");
    }

    [Fact]
    public async Task RelativePathFromAResult_WorksAsAnArgument()
    {
        // The test's working directory is its bin folder, so the path resolves only against the solution folder.
        var search = await Service.SearchSymbolsAsync("RoslynService", kind: "Class", maxResults: 1);
        var relativePath = GetData(search)["results"]![0]!["location"]!["filePath"]!.Value<string>()!;
        File.Exists(Path.GetFullPath(relativePath)).Should().BeFalse("the test needs a working directory other than the solution folder");

        var result = await Service.GetFileOverviewAsync(relativePath);

        GetData(result)["filePath"]!.Value<string>().Should().Be(relativePath);
    }

    [Fact]
    public async Task SyncDocuments_WithNoFiles_SyncsAllDocuments()
    {
        // Act - sync all documents (no specific files)
        var result = await Service.SyncDocumentsAsync(null);

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        data["totalSynced"]!.Value<int>().Should().BeGreaterOrEqualTo(0);
        data["updated"].Should().NotBeNull();
        data["added"].Should().NotBeNull();
        data["removed"].Should().NotBeNull();
    }

    [Fact]
    public async Task SyncDocuments_WithSpecificFile_SyncsOnlyThatFile()
    {
        // Act - sync a specific file
        var result = await Service.SyncDocumentsAsync(new List<string> { "src/DotNetLens.Core/RoslynService.cs" });

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        // File exists, should be in updated list
        var updatedFiles = data["updatedFiles"] as JArray;
        updatedFiles.Should().NotBeNull();

        // Should have synced exactly 1 file
        data["totalSynced"]!.Value<int>().Should().Be(1);
    }

    [Fact]
    public async Task SyncDocuments_WithNonExistentFile_HandlesGracefully()
    {
        // Act - sync a file that doesn't exist and isn't in solution
        var result = await Service.SyncDocumentsAsync(new List<string> { "src/NonExistent.cs" });

        // Assert
        AssertSuccess(result);
        var data = GetData(result);
        // Nothing to sync for non-existent file not in solution
        data["totalSynced"]!.Value<int>().Should().Be(0);
    }
}
