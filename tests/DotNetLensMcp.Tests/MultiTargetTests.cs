using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Tests on the MultiTarget fixture: one project that targets net8.0 and net10.0, which the
/// workspace loads twice, as <c>MultiTargetLib(net8.0)</c> and <c>MultiTargetLib(net10.0)</c>.
/// </summary>
/// <remarks>
/// <c>Sample.cs</c> has an unused variable in every target (<c>unusedEverywhere</c>) and one that
/// only the net8.0 target compiles (<c>unusedOnNet8</c>). Both are warning CS0168.
/// <c>Usage.cs</c> calls <c>Sample.Shared</c> once, through <c>Derived</c>, which derives from
/// <c>Sample</c>. Roslyn finds each of these once per target; the tools report each once.
/// </remarks>
public class MultiTargetTests : IAsyncLifetime
{
    private static readonly string Root = Path.Combine(
        FindRepoRoot(), "tests", "DotNetLensMcp.Tests", "TestSolutions", "MultiTarget");

    private static readonly string SamplePath = Path.Combine(Root, "MultiTargetLib", "Sample.cs");

    private RoslynService _service = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(Path.Combine(Root, "MultiTarget.sln")));
        result["success"]!.Value<bool>().Should().BeTrue($"MultiTarget should load: {result["error"]}");
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetDiagnostics_ForTheProjectName_ReportsEachDiagnosticOnceWithItsTargets()
    {
        var data = Data(await _service.GetDiagnosticsAsync(null, "MultiTargetLib", "Warning", includeHidden: false));

        UnusedVariables(data).Should().BeEquivalentTo(new Dictionary<string, string[]>
        {
            ["unusedEverywhere"] = ["net10.0", "net8.0"],
            ["unusedOnNet8"] = ["net8.0"],
        });
        data["warningCount"]!.Value<int>().Should().Be(2);
    }

    [Fact]
    public async Task GetDiagnostics_ForAFile_ChecksItInEveryTarget()
    {
        var data = Data(await _service.GetDiagnosticsAsync(SamplePath, null, "Warning", includeHidden: false));

        UnusedVariables(data).Keys.Should().BeEquivalentTo("unusedEverywhere", "unusedOnNet8");
    }

    [Fact]
    public async Task GetDiagnostics_ForOneTarget_ReportsOnlyThatTarget()
    {
        var data = Data(await _service.GetDiagnosticsAsync(null, "MultiTargetLib(net10.0)", "Warning", includeHidden: false));

        UnusedVariables(data).Should().BeEquivalentTo(new Dictionary<string, string[]>
        {
            ["unusedEverywhere"] = ["net10.0"],
        });
    }

    [Fact]
    public async Task GetDiagnostics_ForTheProjectFilePath_FindsTheProject()
    {
        var data = Data(await _service.GetDiagnosticsAsync(
            null, Path.Combine("MultiTargetLib", "MultiTargetLib.csproj"), "Warning", includeHidden: false));

        data["warningCount"]!.Value<int>().Should().Be(2);
    }

    [Fact]
    public async Task GetDiagnostics_ForAnUnknownProject_ReportsProjectNotFound()
    {
        var result = await _service.GetDiagnosticsAsync(null, "NoSuchProject", null, includeHidden: false);

        ErrorContext(result, ErrorCodes.ProjectNotFound)["availableProjects"]!
            .Select(p => p.Value<string>()).Should().Equal("MultiTargetLib");
    }

    [Fact]
    public async Task GetDiagnostics_ForAnUnknownSeverity_ReportsInvalidParameter()
    {
        var result = await _service.GetDiagnosticsAsync(null, null, "Severe", includeHidden: false);

        ErrorContext(result, ErrorCodes.InvalidParameter);
    }

    [Fact]
    public async Task ProjectFilter_WithThePlainNameOfAMultiTargetProject_FindsIt()
    {
        var data = Data(await _service.GetPublicApiSurfaceAsync(projectFilter: "MultiTargetLib"));

        data.ToString().Should().Contain("MultiTargetLib.Sample");
    }

    [Fact]
    public async Task ProjectFilter_WithAnUnknownName_ReportsProjectNotFound()
    {
        var result = await _service.FindLargeClassesAsync(projectFilter: "NoSuchProject");

        ErrorContext(result, ErrorCodes.ProjectNotFound);
    }

    [Fact]
    public async Task References_ToAMethodInAMultiTargetProject_AreReportedOnce()
    {
        var (line, column) = SharedPosition();

        Data(await _service.FindReferencesAsync(SamplePath, line, column))["totalReferences"]!.Value<int>().Should().Be(1);
        Data(await _service.FindCallersAsync(SamplePath, line, column))["callers"]!.Should().HaveCount(1);
        Data(await _service.AnalyzeChangeImpactAsync(SamplePath, line, column, "rename", "Other"))["impactedLocations"]!
            .Should().HaveCount(1);
        Data(await _service.AnalyzeMethodAsync("Sample", "Shared"))["totalCallers"]!.Value<int>().Should().Be(1);
    }

    [Fact]
    public async Task CallGraph_OfAMultiTargetProject_HasEachEdgeOnceAndNoFalseCycle()
    {
        var data = Data(await _service.GetCallGraphAsync("Sample", "Shared", depth: 2, direction: "callers"));

        data["edges"]!.Should().HaveCount(1);
        data["cycleNodes"]!.Should().BeEmpty();
    }

    [Fact]
    public async Task Declarations_InAMultiTargetProject_AreListedOnce()
    {
        Data(await _service.SearchSymbolsAsync("Shared", null, 50))["results"]!.Should().HaveCount(1);
        Data(await _service.GetDerivedTypesAsync("Sample"))["derivedTypes"]!.Should().HaveCount(1);

        var unused = Data(await _service.FindUnusedCodeAsync("MultiTargetLib", includePrivate: true, includeInternal: true))["unusedSymbols"]!
            .Select(u => u["fullyQualifiedName"]!.Value<string>()).ToList();
        unused.Should().OnlyHaveUniqueItems().And.Contain("MultiTargetLib.Sample.Net8Only()");
    }

    [Fact]
    public async Task LargeClasses_ReportsEachTypeOnce_WithTheMostMembersAndItsRealLineCount()
    {
        var classes = Data(await _service.FindLargeClassesAsync(memberCountThreshold: 0, lineCountThreshold: 0))["classes"]!;

        classes.Select(c => c["fullName"]!.Value<string>()).Should().OnlyHaveUniqueItems();
        var sample = classes.Single(c => c["fullName"]!.Value<string>() == "MultiTargetLib.Sample");
        sample["memberCount"]!.Value<int>().Should().Be(2, "the net8.0 target also declares Net8Only");
        var lines = File.ReadAllLines(SamplePath);
        var classStart = Array.FindIndex(lines, l => l.StartsWith("public class Sample", StringComparison.Ordinal));
        sample["lineCount"]!.Value<int>().Should().Be(lines.Length - classStart, "the class runs from its declaration to the last line");
    }

    [Fact]
    public async Task RenamePreview_ListsEachFileOnce()
    {
        var (line, column) = SharedPosition();

        var data = Data(await _service.RenameSymbolAsync(SamplePath, line, column, "Common", preview: true));

        data["changes"]!.Select(c => c["filePath"]!.Value<string>())
            .Should().BeEquivalentTo("MultiTargetLib/Sample.cs", "MultiTargetLib/Usage.cs");
    }

    [Fact]
    public async Task DocumentScans_ReportAFindingInAMultiTargetProjectOnce()
    {
        var violations = Data(await _service.FindAsyncViolationsAsync("MultiTargetLib"))["violations"]!;

        violations.Should().ContainSingle().Which["project"]!.Value<string>().Should().Be("MultiTargetLib");
    }

    [Fact]
    public async Task EditorQueries_InAMultiTargetProject_ReportEachDeclarationAndCallOnce()
    {
        var (line, column) = SharedPosition();

        (await _service.FindWorkspaceSymbolsAsync("Shared")).Should().ContainSingle();
        var call = (await _service.GetIncomingCallSitesAsync(SamplePath, line, column)).Should().ContainSingle().Which;
        call.FromRanges.Should().ContainSingle();
        (await _service.FindImplementationRangesAsync(SamplePath, line, column)).Should().ContainSingle();
    }

    private static (int Line, int Column) SharedPosition()
    {
        var lines = File.ReadAllLines(SamplePath);
        var line = Array.FindIndex(lines, l => l.Contains("void Shared()", StringComparison.Ordinal));
        return (line, lines[line].IndexOf("Shared", StringComparison.Ordinal));
    }

    /// <summary>Each CS0168 diagnostic's variable name, with the target frameworks it was reported in.</summary>
    private static Dictionary<string, string[]> UnusedVariables(JToken data) =>
        data["diagnostics"]!
            .Where(d => d["id"]!.Value<string>() == "CS0168")
            .ToDictionary(
                d => d["message"]!.Value<string>()!.Split('\'')[1],
                d => d["targetFrameworks"]!.Select(t => t.Value<string>()!).ToArray());

    private static JToken Data(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }

    private static JToken ErrorContext(object response, string expectedCode)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeFalse();
        var error = (JObject)json["error"]!;
        error.GetValue("code", StringComparison.OrdinalIgnoreCase)!.Value<string>().Should().Be(expectedCode);
        return error.GetValue("context", StringComparison.OrdinalIgnoreCase)!;
    }

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "DotNetLensMcp.sln")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new InvalidOperationException("Could not find DotNetLensMcp.sln");
    }
}
