using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// get_call_graph on <c>CsSample/CallShapes.cs</c> in the MixedSample fixture: a diamond, which
/// reaches one method twice without a cycle, and two methods that call each other.
/// </summary>
[Collection("MixedSample")]
public class CallGraphShapeTests : IAsyncLifetime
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
    public async Task Diamond_IsNotACycle()
    {
        var data = await GraphAsync("Top", "callees");

        data["edges"]!.Should().HaveCount(4);
        data["nodes"]!.Should().HaveCount(4);
        data["cycleNodes"]!.Should().BeEmpty("Bottom is reached twice, but no call leads back");
    }

    [Fact]
    public async Task MethodsThatCallEachOther_AreACycle()
    {
        var data = await GraphAsync("Ping", "callees");

        data["cycleNodes"]!.Select(n => n.Value<string>())
            .Should().Equal("CsSample.CallShapes.Ping(int)", "CsSample.CallShapes.Pong(int)");
    }

    [Fact]
    public async Task Diamond_SeenFromItsBottom_IsNotACycle()
    {
        var data = await GraphAsync("Bottom", "callers");

        data["edges"]!.Should().HaveCount(4);
        data["cycleNodes"]!.Should().BeEmpty();
    }

    private async Task<JToken> GraphAsync(string methodName, string direction)
    {
        var json = JObject.FromObject(await _service.GetCallGraphAsync("CallShapes", methodName, depth: 3, direction: direction));
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }
}
