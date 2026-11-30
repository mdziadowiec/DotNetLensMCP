using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

[Collection("MixedSample")]
public class ChangeSignatureTests : IAsyncLifetime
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
    public async Task ChangeSignature_Preview_ListsTheNewSignature()
    {
        var (line, column) = GreetPosition();

        var response = JObject.FromObject(await _service.ChangeSignatureAsync(
            MixedSamplePaths.Class1Cs, line, column, [new SignatureChange { Action = "add", Name = "suffix", Type = "string" }]));

        response["success"]!.Value<bool>().Should().BeTrue($"got {response}");
        response["data"]!["newSignature"]!.Value<string>().Should().Contain("suffix");
    }

    [Fact]
    public async Task ChangeSignature_Apply_IsRefusedInsteadOfReportingChangesItDidNotMake()
    {
        var (line, column) = GreetPosition();
        var before = await File.ReadAllTextAsync(MixedSamplePaths.Class1Cs);

        var response = JObject.FromObject(await _service.ChangeSignatureAsync(
            MixedSamplePaths.Class1Cs, line, column, [new SignatureChange { Action = "add", Name = "suffix", Type = "string" }],
            preview: false));

        response["success"]!.Value<bool>().Should().BeFalse("change_signature cannot edit files");
        ((JObject)response["error"]!).GetValue("code", StringComparison.OrdinalIgnoreCase)!.Value<string>()
            .Should().Be(ErrorCodes.InvalidOperation);
        (await File.ReadAllTextAsync(MixedSamplePaths.Class1Cs)).Should().Be(before);
    }

    private static (int Line, int Column) GreetPosition()
    {
        var lines = File.ReadAllLines(MixedSamplePaths.Class1Cs);
        var line = Array.FindIndex(lines, l => l.Contains("Greet(", StringComparison.Ordinal));
        return (line, lines[line].IndexOf("Greet", StringComparison.Ordinal));
    }
}
