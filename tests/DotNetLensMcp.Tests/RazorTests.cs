using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Razor components on the RazorSample fixture, and the check that finds source generators this
/// server's Roslyn cannot run.
/// </summary>
/// <remarks>
/// <c>RazorLib/Counter.razor</c> declares the component <c>RazorLib.Counter</c>, which only the
/// SDK's Razor source generator creates; <c>RazorLib/CounterUser.cs</c> uses it. The generator is
/// built against the SDK's own compiler, so it runs only when this server's Roslyn is as new.
/// </remarks>
public class RazorTests : IAsyncLifetime
{
    private static readonly string Root = Path.Combine(
        FindRepoRoot(), "tests", "DotNetLensMcp.Tests", "TestSolutions", "RazorSample");

    private static readonly string CounterUserPath = Path.Combine(Root, "RazorLib", "CounterUser.cs");

    private RoslynService _service = null!;
    private JToken _load = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(Path.Combine(Root, "RazorSample.sln")));
        result["success"]!.Value<bool>().Should().BeTrue($"RazorSample should load: {result["error"]}");
        _load = result["data"]!;
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void Load_ReportsNoAnalyzerThatNeedsANewerCompiler()
    {
        _load["analyzersNeedingNewerCompiler"]!.Type.Should().Be(JTokenType.Null);
    }

    [Fact]
    public async Task Component_FromARazorFile_IsAType()
    {
        var diagnostics = Data(await _service.GetDiagnosticsAsync(null, "RazorLib", "Error", includeHidden: false));
        diagnostics["errorCount"]!.Value<int>().Should().Be(0, "CounterUser.cs uses the generated Counter class: {0}", diagnostics["diagnostics"]);

        Data(await _service.SearchSymbolsAsync("Counter", "Class", 20))["results"]!
            .Select(r => r["fullyQualifiedName"]!.Value<string>())
            .Should().Contain("RazorLib.Counter");
    }

    [Fact]
    public async Task GoToDefinition_OnAComponent_FindsIt()
    {
        var lines = await File.ReadAllLinesAsync(CounterUserPath);
        var line = Array.FindIndex(lines, l => l.Contains("Read(Counter", StringComparison.Ordinal));
        var column = lines[line].IndexOf("Counter", StringComparison.Ordinal);

        var data = Data(await _service.GoToDefinitionAsync(CounterUserPath, line, column));

        data.ToString().Should().Contain("RazorLib.Counter");
    }

    [Fact]
    public void CompilerVersionCheck_FindsAnAnalyzerBuiltAgainstANewerRoslyn()
    {
        var folder = Directory.CreateTempSubdirectory("dotnet-lens-analyzer-").FullName;
        try
        {
            var analyzerPath = Path.Combine(folder, "FutureGenerator.dll");
            EmitAssemblyReferencingCompiler(analyzerPath, new Version(99, 0, 0, 0));

            RoslynService.ReferencedCompilerVersion(analyzerPath).Should().Be(new Version(99, 0, 0, 0));
            RoslynService.ReferencedCompilerVersion(typeof(RoslynService).Assembly.Location)
                .Should().Be(RoslynService.ServerCompilerVersion, "DotNetLens.Core is built against the server's own Roslyn");
            RoslynService.ReferencedCompilerVersion(CounterUserPath).Should().BeNull("a source file is not an assembly");

            using var workspace = new AdhocWorkspace();
            var project = workspace.AddProject("Consumer", LanguageNames.CSharp)
                .AddAnalyzerReference(new AnalyzerFileReference(analyzerPath, new NoLoading()));

            var found = RoslynService.FindAnalyzersNeedingNewerCompiler(project.Solution);

            found.Should().ContainSingle();
            found[0].Assembly.Should().Be("FutureGenerator.dll");
            found[0].RequiredCompilerVersion.Should().Be(new Version(99, 0, 0, 0));
            found[0].Projects.Should().Equal("Consumer");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// Writes an assembly to <paramref name="path"/> that references <c>Microsoft.CodeAnalysis</c>
    /// of <paramref name="compilerVersion"/>, as a generator built against that compiler does.
    /// </summary>
    private static void EmitAssemblyReferencingCompiler(string path, Version compilerVersion)
    {
        var corlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);

        var compiler = CSharpCompilation.Create(
            "Microsoft.CodeAnalysis",
            [CSharpSyntaxTree.ParseText($"[assembly: System.Reflection.AssemblyVersion(\"{compilerVersion}\")] public class CompilerType {{ }}")],
            [corlib],
            options);
        using var compilerImage = new MemoryStream();
        compiler.Emit(compilerImage).Success.Should().BeTrue();

        var generator = CSharpCompilation.Create(
            "FutureGenerator",
            [CSharpSyntaxTree.ParseText("public class Generator { public CompilerType? Uses; }")],
            [corlib, MetadataReference.CreateFromImage(compilerImage.ToArray())],
            options);
        generator.Emit(path).Success.Should().BeTrue();
    }

    /// <summary>An analyzer loader for references that the test never loads.</summary>
    private sealed class NoLoading : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public System.Reflection.Assembly LoadFromPath(string fullPath) =>
            throw new InvalidOperationException("The test reads the analyzer's metadata only.");
    }

    private static JToken Data(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "DotNetLensMcp.sln")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new InvalidOperationException("Could not find DotNetLensMcp.sln");
    }
}
