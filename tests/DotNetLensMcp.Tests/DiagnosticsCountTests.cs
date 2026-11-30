using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// get_diagnostics counts every matching diagnostic, not only the ones it returns, and returns the
/// most severe ones first in a stable order.
/// </summary>
[Collection("MixedSample")]
public class DiagnosticsCountTests : IAsyncLifetime
{
    // Two errors (CS0103) after three warnings (CS0219), so source order alone would return warnings first.
    private const string BrokenCode = """
        namespace CsSample;

        public class VbConsumer
        {
            public void M()
            {
                int unused1 = 0;
                int unused2 = 0;
                int unused3 = 0;
                Undefined1();
                Undefined2();
            }
        }
        """;

    private RoslynService _service = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService { MaxDiagnostics = 2 };
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]!.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");
        (await _service.SetDocumentTextAsync(MixedSamplePaths.VbConsumerCs, BrokenCode)).Should().BeTrue();
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetDiagnostics_MoreThanTheLimit_CountsAllAndReturnsErrorsFirst()
    {
        // Newtonsoft keeps ResponseMetadata's PascalCase names; the MCP output is camelCase.
        var response = JObject.FromObject(await _service.GetDiagnosticsAsync(MixedSamplePaths.VbConsumerCs, null, null, false));

        var data = response["data"]!;
        data["errorCount"]!.Value<int>().Should().Be(2);
        data["warningCount"]!.Value<int>().Should().Be(3);
        ((JArray)data["diagnostics"]!).Select(d => d["id"]!.Value<string>()).Should().Equal("CS0103", "CS0103");
        response["meta"]!["TotalCount"]!.Value<int>().Should().Be(5);
        response["meta"]!["ReturnedCount"]!.Value<int>().Should().Be(2);
        response["meta"]!["Truncated"]!.Value<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task GetDiagnostics_WholeSolution_IsStableAcrossCalls()
    {
        var first = JObject.FromObject(await _service.GetDiagnosticsAsync(null, null, null, false))["data"]!.ToString();
        var second = JObject.FromObject(await _service.GetDiagnosticsAsync(null, null, null, false))["data"]!.ToString();

        second.Should().Be(first);
    }
}
