using System.Text.Json.Nodes;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

[Collection("MixedSample")]
public class ProjectStructureTests : IAsyncLifetime
{
    private RoslynService _service = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]!.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetProjectStructure_DefaultArguments_ReportsTargetFrameworkAndOmitsReferences()
    {
        var handler = new McpToolCallHandler(_service);

        var response = JObject.FromObject(await handler.HandleAsync(
            "roslyn_get_project_structure", new ToolArguments(new JsonObject())));

        var projects = ((JArray)response["data"]!["projects"]!).ToList();
        projects.Should().HaveCount(2);
        foreach (var project in projects)
        {
            project["targetFramework"]!.Value<string>().Should().Be("net8.0", $"project was {project}");
            project["platform"]!.Value<string>().Should().Be("AnyCpu");
            project["references"]!.Type.Should().Be(JTokenType.Null, "references make the output large, so they are opt-in");
            project["referenceCount"]!.Value<int>().Should().BePositive();
        }
    }

    [Theory]
    [InlineData("Lib(net8.0)", null, "net8.0")]
    [InlineData("Lib(net10.0-windows)", null, "net10.0-windows")]
    [InlineData("Lib", @"C:\src\Lib\bin\Debug\net48\Lib.dll", "net48")]
    [InlineData("Lib", @"C:\src\Lib\bin\Debug\netstandard2.0\Lib.dll", "netstandard2.0")]
    [InlineData("Lib", @"C:\src\Lib\bin\Lib.dll", null)]
    [InlineData("Lib", null, null)]
    public void TargetFrameworkOf_ProjectNameOrOutputFolder(string projectName, string? outputPath, string? expected)
    {
        RoslynService.TargetFrameworkOf(projectName, outputPath).Should().Be(expected);
    }
}
