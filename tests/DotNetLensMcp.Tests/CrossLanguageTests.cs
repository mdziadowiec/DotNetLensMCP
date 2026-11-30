using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Navigation from C# code into a referenced VB.NET project. Roslyn compiles a project in another
/// language as a metadata reference, so the symbols that C# code resolves have no source location
/// until they are mapped back to the VB.NET declaration.
/// </summary>
[Collection("MixedSample")]
public class CrossLanguageTests : IAsyncLifetime
{
    private RoslynService _service = null!;
    private string[] _csLines = null!;
    private string[] _vbLines = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]!.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");

        _csLines = (await File.ReadAllTextAsync(MixedSamplePaths.VbConsumerCs)).ReplaceLineEndings("\n").Split('\n');
        _vbLines = (await File.ReadAllTextAsync(MixedSamplePaths.TestServiceVb)).ReplaceLineEndings("\n").Split('\n');
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Fixture_CsConsumer_CompilesAgainstVbProject()
    {
        var diagnostics = await _service.GetDocumentDiagnosticsAsync(MixedSamplePaths.VbConsumerCs);

        diagnostics.Where(d => d.Level == EditorDiagnosticLevel.Error)
            .Should().BeEmpty("CsSample references VbNetSample, so VbConsumer.cs must bind to TestService");
    }

    [Theory]
    [InlineData("service.DoWork()", "DoWork", "Public Sub DoWork()")]
    [InlineData("service.GetValue()", "GetValue", "Public Function GetValue()")]
    [InlineData("new TestService(42)", "TestService", "Public Class TestService")]
    public async Task GoToDefinition_FromCsUsage_ReturnsVbDeclaration(string csText, string name, string vbDeclaration)
    {
        var (line, column) = CsPosition(csText, name);

        var data = Data(await _service.GoToDefinitionAsync(MixedSamplePaths.VbConsumerCs, line, column));

        var definition = data["definition"]!;
        IsTestServiceVb(definition["filePath"]!.Value<string>()).Should().BeTrue($"definition was {definition}");
        definition["line"]!.Value<int>().Should().Be(VbLine(vbDeclaration));
        data["symbol"]!["fullyQualifiedName"]!.Value<string>().Should().NotStartWith("Public",
            "names come from the symbol C# resolved, not from the VB.NET declaration");
    }

    [Fact]
    public async Task GetSymbolInfo_FromCsUsage_ReportsVbLocation()
    {
        var (line, column) = CsPosition("service.DoWork()", "DoWork");

        var data = Data(await _service.GetSymbolInfoAsync(MixedSamplePaths.VbConsumerCs, line, column));

        IsTestServiceVb(data["location"]!["filePath"]!.Value<string>()).Should().BeTrue($"symbol info was {data}");
        data["location"]!["line"]!.Value<int>().Should().Be(VbLine("Public Sub DoWork()"));
    }

    [Fact]
    public async Task GetMethodOverloads_FromCsUsage_ReportsVbLocation()
    {
        var (line, column) = CsPosition("service.DoWork()", "DoWork");

        var data = Data(await _service.GetMethodOverloadsAsync(MixedSamplePaths.VbConsumerCs, line, column));

        var overload = ((JArray)data["overloads"]!).Single();
        IsTestServiceVb(overload["location"]!["filePath"]!.Value<string>()).Should().BeTrue($"overload was {overload}");
        overload["location"]!["line"]!.Value<int>().Should().Be(VbLine("Public Sub DoWork()"));
    }

    [Fact]
    public async Task GetTypeHierarchy_FromCsUsage_ReportsVbInterfaceLocation()
    {
        var (line, column) = CsPosition("new TestService(42)", "TestService");

        var data = Data(await _service.GetTypeHierarchyAsync(MixedSamplePaths.VbConsumerCs, line, column));

        var testInterface = ((JArray)data["interfaces"]!).Single();
        testInterface["location"]?["filePath"]?.Value<string>()?.Replace('\\', '/')
            .Should().EndWith("VbNetSample/ITestInterface.vb", $"interface was {testInterface}");
    }

    [Fact]
    public async Task FindDefinitions_FromCsUsage_ReturnsVbRange()
    {
        var (line, column) = CsPosition("service.DoWork()", "DoWork");

        var definitions = await _service.FindDefinitionsAsync(MixedSamplePaths.VbConsumerCs, line, column);

        definitions.Should().ContainSingle();
        definitions[0].FilePath.Should().BeEquivalentTo(MixedSamplePaths.TestServiceVb);
        definitions[0].StartLine.Should().Be(VbLine("Public Sub DoWork()"));
        definitions[0].StartCharacter.Should().Be(_vbLines[VbLine("Public Sub DoWork()")].IndexOf("DoWork", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FindReferenceRanges_FromCsUsage_IncludeDeclarationAddsVbDeclaration()
    {
        var (line, column) = CsPosition("service.DoWork()", "DoWork");
        var declarationLine = VbLine("Public Sub DoWork()");
        // The same VB line also references DoWork in its Implements clause, so match the column too.
        var declarationColumn = _vbLines[declarationLine].IndexOf("DoWork", StringComparison.Ordinal);

        var withDeclaration = await _service.FindReferenceRangesAsync(
            MixedSamplePaths.VbConsumerCs, line, column, includeDeclaration: true);
        var withoutDeclaration = await _service.FindReferenceRangesAsync(
            MixedSamplePaths.VbConsumerCs, line, column, includeDeclaration: false);

        withDeclaration.Should().Contain(r =>
            string.Equals(r.FilePath, MixedSamplePaths.TestServiceVb, StringComparison.OrdinalIgnoreCase)
            && r.StartLine == declarationLine && r.StartCharacter == declarationColumn);
        withoutDeclaration.Should().NotContain(r =>
            string.Equals(r.FilePath, MixedSamplePaths.TestServiceVb, StringComparison.OrdinalIgnoreCase)
            && r.StartLine == declarationLine && r.StartCharacter == declarationColumn);
        withoutDeclaration.Should().Contain(r =>
            string.Equals(r.FilePath, MixedSamplePaths.VbConsumerCs, StringComparison.OrdinalIgnoreCase) && r.StartLine == line);
    }

    [Fact]
    public async Task GetOutgoingCalls_CsMethodCallingVb_ReportsVbCalleesAsInSource()
    {
        var (line, column) = CsPosition("public int UseVb()", "UseVb");

        var data = Data(await _service.GetOutgoingCallsAsync(MixedSamplePaths.VbConsumerCs, line, column));

        var calls = ((JArray)data["calls"]!).ToList();
        foreach (var (name, declaration) in new[] { ("DoWork", "Public Sub DoWork()"), ("GetValue", "Public Function GetValue()") })
        {
            var call = calls.Single(c => c["shortName"]!.Value<string>() == $"TestService.{name}");
            call["isExternal"]!.Value<bool>().Should().BeFalse($"{name} is declared in the solution's VB.NET project");
            IsTestServiceVb(call["location"]!["filePath"]!.Value<string>()).Should().BeTrue($"call was {call}");
            call["location"]!["line"]!.Value<int>().Should().Be(VbLine(declaration));
        }
    }

    [Fact]
    public async Task AnalyzeMethod_CsMethodCallingVb_ReportsVbCalleesAsInSource()
    {
        var data = Data(await _service.AnalyzeMethodAsync("VbConsumer", "UseVb", includeCallers: false, includeOutgoingCalls: true));

        var calls = ((JArray)data["outgoingCalls"]!).ToList();
        calls.Single(c => c["shortName"]!.Value<string>() == "TestService.DoWork")["isExternal"]!.Value<bool>()
            .Should().BeFalse();
    }

    [Fact]
    public async Task GetCallGraph_CsMethodCallingVb_FollowsCalleesIntoVb()
    {
        var data = Data(await _service.GetCallGraphAsync("VbConsumer", "UseVb", depth: 2, direction: "callees"));

        var nodes = ((JArray)data["nodes"]!).ToList();
        var edges = ((JArray)data["edges"]!).ToList();
        var doWork = nodes.Single(n => n["name"]!.Value<string>() == "TestService.DoWork");
        doWork["isExternal"]!.Value<bool>().Should().BeFalse();
        IsTestServiceVb(doWork["filePath"]!.Value<string>()).Should().BeTrue($"node was {doWork}");

        var doWorkId = doWork["id"]!.Value<string>();
        edges.Should().Contain(e => e["from"]!.Value<string>() == doWorkId,
            "depth 2 follows DoWork into its VB.NET body, which calls Console.WriteLine");

        var nodeIds = nodes.Select(n => n["id"]!.Value<string>()).ToHashSet();
        edges.Should().OnlyContain(e => nodeIds.Contains(e["from"]!.Value<string>()) && nodeIds.Contains(e["to"]!.Value<string>()),
            "every edge must connect two listed nodes, also across the language boundary");
    }

    [Fact]
    public async Task RenameSymbol_PreviewFromCsUsage_ChangesVbDeclarationAndCsCaller()
    {
        var (line, column) = CsPosition("service.DoWork()", "DoWork");

        var data = Data(await _service.RenameSymbolAsync(
            MixedSamplePaths.VbConsumerCs, line, column, newName: "DoWork2", preview: true, verbosity: "full"));

        // Roslyn cascades a method rename to the interface member it implements, as Visual Studio does.
        // Apply the reported edits to each file, so the check covers their positions as well as their text.
        var folder = Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!;
        var newTextByFile = ((JArray)data["changes"]!).ToDictionary(
            c => Path.GetFileName(c["filePath"]!.Value<string>()!),
            c => ApplyEdits(Path.GetFullPath(c["filePath"]!.Value<string>()!, folder), (JArray)c["changes"]!));
        newTextByFile.Keys.Should().BeEquivalentTo("VbConsumer.cs", "TestService.vb", "ITestInterface.vb");
        newTextByFile["VbConsumer.cs"].Should().Contain("service.DoWork2();");
        newTextByFile["TestService.vb"].Should().Contain("Public Sub DoWork2() Implements ITestInterface.DoWork2");
        newTextByFile["ITestInterface.vb"].Should().Contain("Sub DoWork2()");
    }

    [Fact]
    public async Task RenameSymbol_ApplyFromCsUsage_WritesBothLanguagesAndStillCompiles()
    {
        var folder = MixedSamplePaths.CopyToTemp();
        using var service = new RoslynService();
        try
        {
            var solution = Path.Combine(folder, "MixedSample.sln");
            var vbFile = Path.Combine(folder, "VbNetSample", "TestService.vb");
            var csFile = Path.Combine(folder, "CsSample", "VbConsumer.cs");
            Data(await service.LoadSolutionAsync(solution));
            var (line, column) = CsPosition("service.DoWork()", "DoWork");

            Data(await service.RenameSymbolAsync(csFile, line, column, newName: "DoWork2", preview: false));

            var interfaceFile = Path.Combine(folder, "VbNetSample", "ITestInterface.vb");
            (await File.ReadAllLinesAsync(vbFile)).Select(l => l.Trim())
                .Should().Contain("Public Sub DoWork2() Implements ITestInterface.DoWork2");
            (await File.ReadAllTextAsync(interfaceFile)).Should().Contain("Sub DoWork2()");
            (await File.ReadAllTextAsync(csFile)).Should().Contain("service.DoWork2();");
            foreach (var file in new[] { vbFile, interfaceFile, csFile })
                (await service.GetDocumentDiagnosticsAsync(file)).Where(d => d.Level == EditorDiagnosticLevel.Error)
                    .Should().BeEmpty($"{Path.GetFileName(file)} must still compile after the rename");
        }
        finally
        {
            MixedSamplePaths.DeleteCopy(folder);
        }
    }

    [Fact]
    public async Task RenameSymbol_Preview_ReportsTheEditNotTheWholeFile()
    {
        var lines = await File.ReadAllLinesAsync(MixedSamplePaths.Class1Cs);
        var line = Array.FindIndex(lines, l => l.Contains("Greet(", StringComparison.Ordinal));

        var data = Data(await _service.RenameSymbolAsync(
            MixedSamplePaths.Class1Cs, line, lines[line].IndexOf("Greet", StringComparison.Ordinal),
            newName: "Greet2", preview: true, verbosity: "full"));

        var edit = ((JArray)((JArray)data["changes"]!).Single()["changes"]!).Single();
        edit["startLine"]!.Value<int>().Should().Be(line);
        edit["endLine"]!.Value<int>().Should().Be(line, "only the identifier changes, not the whole file");
        (edit["oldText"]!.Value<string>() + "|" + edit["newText"]!.Value<string>()).Length.Should().BeLessThan(20);
    }

    [Fact]
    public async Task RenameSymbol_LibrarySymbol_StillRefused()
    {
        var line = VbLine("Console.WriteLine(_value)");

        var response = JObject.FromObject(await _service.RenameSymbolAsync(
            MixedSamplePaths.TestServiceVb, line, _vbLines[line].IndexOf("WriteLine", StringComparison.Ordinal),
            newName: "Write2", preview: true));

        response["success"]!.Value<bool>().Should().BeFalse();
        ((JObject)response["error"]!).GetValue("message", StringComparison.OrdinalIgnoreCase)!.Value<string>()
            .Should().Be("Cannot rename symbol");
    }

    [Theory]
    [InlineData("Helper", "VbNetSample.VbNetSample.TestService.Helper(Integer)")]
    [InlineData("_value", "VbNetSample.VbNetSample.TestService._value")]
    [InlineData("Greet", "CsSample.Class1.Greet(string)")]
    public async Task SearchSymbols_FullyQualifiedName_IsQualifiedInBothLanguages(string query, string expected)
    {
        var data = Data(await _service.SearchSymbolsAsync(query, kind: null, maxResults: 10));

        var symbol = ((JArray)data["results"]!).Single(s => s["name"]!.Value<string>() == query);
        symbol["fullyQualifiedName"]!.Value<string>().Should().Be(expected,
            "a VB.NET member reads as a qualified name too, not as its declaration ('Private Function ...')");
    }

    private static string ApplyEdits(string filePath, JArray edits)
    {
        var text = Microsoft.CodeAnalysis.Text.SourceText.From(File.ReadAllText(filePath));
        var changes = edits.Select(e => new Microsoft.CodeAnalysis.Text.TextChange(
            Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(
                text.Lines.GetPosition(new(e["startLine"]!.Value<int>(), e["startColumn"]!.Value<int>())),
                text.Lines.GetPosition(new(e["endLine"]!.Value<int>(), e["endColumn"]!.Value<int>()))),
            e["newText"]!.Value<string>()!));
        return text.WithChanges(changes).ToString();
    }

    private (int Line, int Column) CsPosition(string lineText, string name)
    {
        var line = Array.FindIndex(_csLines, l => l.Contains(lineText, StringComparison.Ordinal));
        line.Should().BeGreaterThanOrEqualTo(0, $"VbConsumer.cs contains '{lineText}'");
        return (line, _csLines[line].IndexOf(name, StringComparison.Ordinal));
    }

    private int VbLine(string text)
    {
        var line = Array.FindIndex(_vbLines, l => l.Contains(text, StringComparison.Ordinal));
        line.Should().BeGreaterThanOrEqualTo(0, $"TestService.vb contains '{text}'");
        return line;
    }

    private static bool IsTestServiceVb(string? path) =>
        path != null && path.Replace('\\', '/').EndsWith("VbNetSample/TestService.vb", StringComparison.OrdinalIgnoreCase);

    private static JToken Data(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }
}
