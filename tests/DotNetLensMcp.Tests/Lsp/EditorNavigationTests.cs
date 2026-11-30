using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

/// <summary>
/// Hover, document and workspace symbols, implementations and call hierarchy on MixedSample, in C#,
/// in Visual Basic and across the two.
/// </summary>
/// <remarks>
/// <c>CsSample/CallShapes.cs</c> has a diamond: <c>Top</c> calls <c>Left</c> and <c>Right</c>, which
/// both call <c>Bottom</c>. <c>CsSample/TextJoiner.cs</c> has a virtual <c>Join</c> that
/// <c>CommaJoiner</c> overrides. <c>CsSample/VbConsumer.cs</c> calls the Visual Basic
/// <c>TestService</c>, which implements <c>ITestInterface</c>.
/// </remarks>
[Collection("MixedSample")]
public class EditorNavigationTests : IAsyncLifetime
{
    private static readonly string CsSample = Path.GetDirectoryName(MixedSamplePaths.Class1Cs)!;
    private static readonly string VbSample = Path.GetDirectoryName(MixedSamplePaths.TestServiceVb)!;
    private static readonly string CallShapes = Path.Combine(CsSample, "CallShapes.cs");
    private static readonly string TextJoiner = Path.Combine(CsSample, "TextJoiner.cs");
    private static readonly string Interface = Path.Combine(VbSample, "ITestInterface.vb");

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
    public async Task Hover_OnACall_ShowsTheDeclarationAndItsSummary()
    {
        var (line, character) = At(CallShapes, "private void Left()", "Bottom");

        var hover = await _service.GetHoverAsync(CallShapes, line, character);

        hover.Should().NotBeNull();
        hover!.Markdown.Should().Be(
            "```csharp\nvoid CallShapes.Bottom()\n```\n\nEnds both branches of the diamond that `CallShapes.Top` starts."
                .Replace("\n", Environment.NewLine));
        hover.Range.Should().Be(new EditorRange(CallShapes, line, character, line, character + "Bottom".Length));
    }

    [Fact]
    public async Task Hover_InCSharpOnAVisualBasicMember_ShowsItInCSharp()
    {
        var (line, character) = At(MixedSamplePaths.VbConsumerCs, "return service.GetValue()", "GetValue");

        var hover = await _service.GetHoverAsync(MixedSamplePaths.VbConsumerCs, line, character);

        hover!.Markdown.Should().StartWith("```csharp").And.Contain("int TestService.GetValue()");
    }

    [Fact]
    public async Task Hover_InVisualBasic_ShowsVisualBasic_AndALocalIsMarked()
    {
        var (line, character) = At(MixedSamplePaths.TestServiceVb, "Return x * 2", "x");

        var hover = await _service.GetHoverAsync(MixedSamplePaths.TestServiceVb, line, character);

        hover!.Markdown.Should().StartWith("```vb").And.Contain("(parameter) x As Integer");
    }

    [Fact]
    public async Task Hover_OffAnySymbol_IsNull()
    {
        var blankLine = Array.FindIndex(File.ReadAllLines(CallShapes), string.IsNullOrWhiteSpace);

        (await _service.GetHoverAsync(CallShapes, blankLine, 0)).Should().BeNull();
        (await _service.GetHoverAsync(Path.Combine(Path.GetTempPath(), "NotInSolution.cs"), 0, 0)).Should().BeNull();
    }

    [Fact]
    public async Task DocumentSymbols_InVisualBasic_NestMembersInTheirClassAndNamespace()
    {
        var symbols = await _service.GetDocumentSymbolsAsync(MixedSamplePaths.TestServiceVb);

        var ns = symbols.Should().ContainSingle().Which;
        ns.Name.Should().Be("VbNetSample");
        ns.Kind.Should().Be(EditorSymbolKind.Namespace);
        var type = ns.Children.Should().ContainSingle().Which;
        type.Name.Should().Be("TestService");
        type.Kind.Should().Be(EditorSymbolKind.Class);
        type.Children.Select(c => (c.Name, c.Kind)).Should().Equal(
            ("_value", EditorSymbolKind.Field),
            (".ctor", EditorSymbolKind.Constructor),
            ("DoWork", EditorSymbolKind.Method),
            ("GetValue", EditorSymbolKind.Method),
            ("Helper", EditorSymbolKind.Method));

        var lines = File.ReadAllLines(MixedSamplePaths.TestServiceVb);
        type.Range.StartLine.Should().Be(Array.FindIndex(lines, l => l.Contains("Public Class TestService")));
        type.Range.EndLine.Should().Be(Array.FindIndex(lines, l => l.Contains("End Class")), "the range is the whole Class block");
        type.SelectionRange.Should().Be(Range(MixedSamplePaths.TestServiceVb, "Public Class TestService", "TestService"));
        type.Children.Single(c => c.Name == "Helper").Detail.Should().Contain("x As Integer");
    }

    [Fact]
    public async Task DocumentSymbols_InCSharp_ListEveryMethodOfTheClass()
    {
        var symbols = await _service.GetDocumentSymbolsAsync(CallShapes);

        var type = symbols.Should().ContainSingle().Which.Children.Should().ContainSingle().Which;
        type.Name.Should().Be("CallShapes");
        type.Children.Select(c => c.Name).Should().Equal("Top", "Left", "Right", "Bottom", "Ping", "Pong");
        type.Children.Single(c => c.Name == "Ping").Detail.Should().Be("void Ping(int n)");
    }

    [Fact]
    public async Task WorkspaceSymbols_ListExactNamesFirst_InBothLanguages()
    {
        var symbols = await _service.FindWorkspaceSymbolsAsync("GetValue");

        symbols.Should().HaveCount(2);
        symbols.Select(s => s.ContainerName).Should().BeEquivalentTo(
            "VbNetSample.VbNetSample.ITestInterface", "VbNetSample.VbNetSample.TestService");
        symbols.Should().OnlyContain(s => s.Kind == EditorSymbolKind.Method && s.Range.FilePath.EndsWith(".vb"));

        (await _service.FindWorkspaceSymbolsAsync("Joiner")).Select(s => s.Name)
            .Should().Contain(["TextJoiner", "CommaJoiner"]);
        (await _service.FindWorkspaceSymbolsAsync("  ")).Should().BeEmpty();
    }

    [Fact]
    public async Task Implementations_OfAVisualBasicInterface_AreItsImplementingTypes()
    {
        var (line, character) = At(Interface, "Public Interface ITestInterface", "ITestInterface");

        var ranges = await _service.FindImplementationRangesAsync(Interface, line, character);

        ranges.Should().Equal(Range(MixedSamplePaths.TestServiceVb, "Public Class TestService", "TestService"));
    }

    [Fact]
    public async Task Implementations_OfAnInterfaceMember_UsedFromCSharp_AreTheImplementingMembers()
    {
        var (line, character) = At(Interface, "Function GetValue()", "GetValue");

        var ranges = await _service.FindImplementationRangesAsync(Interface, line, character);

        ranges.Should().Equal(Range(MixedSamplePaths.TestServiceVb, "Public Function GetValue()", "GetValue"));
    }

    [Fact]
    public async Task Implementations_OfAVirtualMethod_AreItAndItsOverrides()
    {
        var (line, character) = At(TextJoiner, "public virtual string Join", "Join");

        var ranges = await _service.FindImplementationRangesAsync(TextJoiner, line, character);

        ranges.Should().Equal(
            Range(TextJoiner, "public virtual string Join", "Join"),
            Range(TextJoiner, "public override string Join", "Join"));
    }

    [Fact]
    public async Task Implementations_OfAPlainMethod_IsItsDeclaration()
    {
        var (line, character) = At(MixedSamplePaths.VbConsumerCs, "service.DoWork()", "DoWork");

        var ranges = await _service.FindImplementationRangesAsync(MixedSamplePaths.VbConsumerCs, line, character);

        ranges.Should().Equal(Range(MixedSamplePaths.TestServiceVb, "Public Sub DoWork()", "DoWork"));
    }

    [Fact]
    public async Task CallHierarchy_FromACall_PreparesTheCalledMethod()
    {
        var (line, character) = At(CallShapes, "private void Left()", "Bottom");

        var items = await _service.PrepareCallHierarchyAsync(CallShapes, line, character);

        var item = items.Should().ContainSingle().Which;
        item.Name.Should().Be("Bottom");
        item.Kind.Should().Be(EditorSymbolKind.Method);
        item.Detail.Should().Be("CsSample.CallShapes");
        item.SelectionRange.Should().Be(Range(CallShapes, "private void Bottom()", "Bottom"));

        var declarationLine = item.SelectionRange.StartLine;
        item.Range.StartLine.Should().Be(declarationLine, "the range leaves out the doc comment above the declaration");
        item.Range.EndLine.Should().Be(declarationLine + 2, "the range ends with the closing brace of the body");
    }

    [Fact]
    public async Task CallHierarchy_ForAField_IsEmpty()
    {
        var (line, character) = At(MixedSamplePaths.TestServiceVb, "Private _value As Integer", "_value");

        (await _service.PrepareCallHierarchyAsync(MixedSamplePaths.TestServiceVb, line, character)).Should().BeEmpty();
    }

    [Fact]
    public async Task IncomingCalls_ListEachCallerWithItsCallSites()
    {
        var (line, character) = At(CallShapes, "private void Bottom()", "Bottom");

        var calls = await _service.GetIncomingCallSitesAsync(CallShapes, line, character);

        calls.Select(c => c.Item.Name).Should().Equal("Left", "Right");
        calls[0].FromRanges.Should().Equal(Range(CallShapes, "private void Left()", "Bottom"));
    }

    [Fact]
    public async Task IncomingCalls_ToAVisualBasicMethod_FindTheCSharpCaller()
    {
        var (line, character) = At(MixedSamplePaths.TestServiceVb, "Public Function GetValue()", "GetValue");

        var calls = await _service.GetIncomingCallSitesAsync(MixedSamplePaths.TestServiceVb, line, character);

        var call = calls.Should().ContainSingle().Which;
        call.Item.Name.Should().Be("UseVb");
        call.Item.Detail.Should().Be("CsSample.VbConsumer");
        call.FromRanges.Should().Equal(Range(MixedSamplePaths.VbConsumerCs, "return service.GetValue()", "GetValue"));
    }

    [Fact]
    public async Task OutgoingCalls_ListTheCalledMembersInTheirOrder()
    {
        var (line, character) = At(CallShapes, "public void Top()", "Top");

        var calls = await _service.GetOutgoingCallSitesAsync(CallShapes, line, character);

        calls.Select(c => c.Item.Name).Should().Equal("Left", "Right");
        calls[0].FromRanges.Should().ContainSingle().Which.StartLine.Should().Be(line + 2);
    }

    [Fact]
    public async Task OutgoingCalls_FromCSharpIntoVisualBasic_IncludeTheConstructor_AndLeaveOutTheFramework()
    {
        var (line, character) = At(MixedSamplePaths.VbConsumerCs, "public int UseVb()", "UseVb");

        var calls = await _service.GetOutgoingCallSitesAsync(MixedSamplePaths.VbConsumerCs, line, character);

        calls.Select(c => (c.Item.Name, c.Item.Kind)).Should().Equal(
            ("TestService", EditorSymbolKind.Constructor),
            ("DoWork", EditorSymbolKind.Method),
            ("GetValue", EditorSymbolKind.Method));

        var (doWorkLine, doWorkCharacter) = At(MixedSamplePaths.TestServiceVb, "Public Sub DoWork()", "DoWork");
        (await _service.GetOutgoingCallSitesAsync(MixedSamplePaths.TestServiceVb, doWorkLine, doWorkCharacter))
            .Should().BeEmpty("DoWork calls only Console.WriteLine, which is not in the solution");
    }

    /// <summary>The line of the first line containing <paramref name="lineText"/>, and the column of <paramref name="token"/> in it.</summary>
    private static (int Line, int Character) At(string path, string lineText, string token)
    {
        var lines = File.ReadAllLines(path);
        var line = Array.FindIndex(lines, l => l.Contains(lineText, StringComparison.Ordinal));
        line.Should().BeGreaterThanOrEqualTo(0, $"{Path.GetFileName(path)} should contain \"{lineText}\"");
        var character = lines[line].IndexOf(token, lines[line].IndexOf(lineText, StringComparison.Ordinal), StringComparison.Ordinal);
        return (line, character);
    }

    private static EditorRange Range(string path, string lineText, string token)
    {
        var (line, character) = At(path, lineText, token);
        return new EditorRange(path, line, character, line, character + token.Length);
    }
}
