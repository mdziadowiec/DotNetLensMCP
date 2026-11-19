using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

[Collection("MixedSample")]
public class EditorApiTests : IAsyncLifetime
{
    private RoslynService _service = null!;
    private string[] _lines = null!;
    private string _diskText = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]?.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");

        _diskText = await File.ReadAllTextAsync(MixedSamplePaths.TestServiceVb);
        _lines = _diskText.ReplaceLineEndings("\n").Split('\n');
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SetDocumentText_ThenDiagnostics_ReflectsNewText()
    {
        try
        {
            var broken = _diskText.Replace("Return _value", "Return _valu");

            (await _service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, broken)).Should().BeTrue();
            var diagnostics = await _service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb);

            var errors = diagnostics.Where(d => d.Level == EditorDiagnosticLevel.Error).ToList();
            errors.Should().ContainSingle();
            errors[0].Code.Should().Be("BC30451");
            errors[0].Range.StartLine.Should().Be(LineOf("Return _value"));
            errors[0].Range.FilePath.Should().BeEquivalentTo(MixedSamplePaths.TestServiceVb);

            await _service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, _diskText);
            (await _service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb)).Should().BeEmpty();
        }
        finally
        {
            await _service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, _diskText);
        }
    }

    [Fact]
    public async Task SetDocumentText_UnknownFile_ReturnsFalse()
    {
        var notInSolution = Path.Combine(Path.GetTempPath(), "NotInSolution.vb");

        (await _service.SetDocumentTextAsync(notInSolution, "Module M\nEnd Module\n")).Should().BeFalse();
    }

    [Fact]
    public async Task FindDefinitions_OnFieldUsage_ReturnsDeclaration()
    {
        var usageLine = LineOf("Console.WriteLine(_value)");

        var definitions = await _service.FindDefinitionsAsync(
            MixedSamplePaths.TestServiceVb, usageLine, _lines[usageLine].IndexOf("_value", StringComparison.Ordinal));

        var declarationLine = LineOf("Private _value As Integer");
        definitions.Should().ContainSingle();
        var range = definitions[0];
        range.FilePath.Should().BeEquivalentTo(MixedSamplePaths.TestServiceVb);
        range.StartLine.Should().Be(declarationLine);
        range.StartCharacter.Should().Be(_lines[declarationLine].IndexOf("_value", StringComparison.Ordinal));
        (range.EndCharacter - range.StartCharacter).Should().Be(6);
    }

    [Fact]
    public async Task FindReferenceRanges_OnField_HonoursIncludeDeclaration()
    {
        var declarationLine = LineOf("Private _value As Integer");
        var character = _lines[declarationLine].IndexOf("_value", StringComparison.Ordinal);

        var withDeclaration = await _service.FindReferenceRangesAsync(
            MixedSamplePaths.TestServiceVb, declarationLine, character, includeDeclaration: true);
        var withoutDeclaration = await _service.FindReferenceRangesAsync(
            MixedSamplePaths.TestServiceVb, declarationLine, character, includeDeclaration: false);

        withDeclaration.Select(r => r.StartLine).Order().Should().Equal(6, 9, 13, 17);
        withoutDeclaration.Select(r => r.StartLine).Order().Should().Equal(9, 13, 17);
    }

    [Fact]
    public async Task FindDefinitions_UnknownFileOrBadPosition_ReturnsEmpty()
    {
        var notInSolution = Path.Combine(Path.GetTempPath(), "NotInSolution.vb");
        var blankLine = Array.FindIndex(_lines, string.IsNullOrWhiteSpace);
        blankLine.Should().BeGreaterThan(0, "the fixture has a blank line");

        (await _service.FindDefinitionsAsync(notInSolution, 0, 0)).Should().BeEmpty();
        (await _service.FindDefinitionsAsync(MixedSamplePaths.TestServiceVb, 999, 0)).Should().BeEmpty();
        (await _service.FindDefinitionsAsync(MixedSamplePaths.TestServiceVb, blankLine, 0)).Should().BeEmpty();
        (await _service.FindReferenceRangesAsync(notInSolution, 0, 0, includeDeclaration: true)).Should().BeEmpty();
        (await _service.GetDocumentDiagnosticsAsync(notInSolution)).Should().BeEmpty();
    }

    private int LineOf(string text) =>
        Array.FindIndex(_lines, l => l.Contains(text, StringComparison.Ordinal));
}
