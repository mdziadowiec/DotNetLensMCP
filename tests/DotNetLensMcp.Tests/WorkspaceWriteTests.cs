using System.Text;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Tools that write files: rename after rename, rename after a sync, file encodings, and files
/// that changed on disk since the server last read them. Each test works on its own copy of
/// MixedSample.
/// </summary>
[Collection("MixedSample")]
public class WorkspaceWriteTests : IAsyncLifetime
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private string _folder = null!;
    private RoslynService _service = null!;

    private string Solution => Path.Combine(_folder, "MixedSample.sln");
    private string VbConsumerCs => Path.Combine(_folder, "CsSample", "VbConsumer.cs");
    private string TestServiceVb => Path.Combine(_folder, "VbNetSample", "TestService.vb");
    private string InterfaceVb => Path.Combine(_folder, "VbNetSample", "ITestInterface.vb");
    private string Class1Cs => Path.Combine(_folder, "CsSample", "Class1.cs");

    static WorkspaceWriteTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public Task InitializeAsync()
    {
        _folder = MixedSamplePaths.CopyToTemp();
        _service = new RoslynService();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        MixedSamplePaths.DeleteCopy(_folder);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task RenameSymbol_TwoAppliesInARow_BothWriteTheirFiles()
    {
        Data(await _service.LoadSolutionAsync(Solution));

        var (line, column) = Position(VbConsumerCs, "service.DoWork()", "DoWork");
        Data(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "DoWork2", preview: false));

        (line, column) = Position(VbConsumerCs, "service.GetValue()", "GetValue");
        Data(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "GetValue2", preview: false));

        var consumer = await File.ReadAllTextAsync(VbConsumerCs);
        consumer.Should().Contain("service.DoWork2();").And.Contain("service.GetValue2();");
        (await File.ReadAllTextAsync(InterfaceVb)).Should().Contain("Sub DoWork2()").And.Contain("Function GetValue2()");
    }

    [Fact]
    public async Task RenameSymbol_AfterSyncOfAllDocuments_WritesOnlyTheFilesTheRenameChanges()
    {
        Data(await _service.LoadSolutionAsync(Solution));
        var sync = Data(await _service.SyncDocumentsAsync(null));
        sync["updated"]!.Value<int>().Should().Be(0, "no file changed on disk since the load");

        var before = SnapshotSources();
        var (line, column) = Position(VbConsumerCs, "service.DoWork()", "DoWork");
        Data(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "DoWork2", preview: false));

        var changed = before.Where(entry => !File.ReadAllBytes(entry.Key).SequenceEqual(entry.Value))
            .Select(entry => Path.GetFileName(entry.Key));
        changed.Should().BeEquivalentTo(["VbConsumer.cs", "TestService.vb", "ITestInterface.vb"]);
    }

    [Fact]
    public async Task RenameSymbol_AfterSync_KeepsEachFilesEncoding()
    {
        // VbConsumer.cs gets a byte order mark, TestService.vb becomes Windows-1252 with umlauts,
        // and ITestInterface.vb stays UTF-8 without a byte order mark.
        var windows1252 = Encoding.GetEncoding(1252);
        await File.WriteAllBytesAsync(VbConsumerCs, [.. Utf8Bom, .. await File.ReadAllBytesAsync(VbConsumerCs)]);
        var vbText = (await File.ReadAllTextAsync(TestServiceVb)).Replace("Imports System", "' Größe, Maß und Übermaß\r\nImports System");
        await File.WriteAllBytesAsync(TestServiceVb, windows1252.GetBytes(vbText));

        Data(await _service.LoadSolutionAsync(Solution));
        Data(await _service.SyncDocumentsAsync(null));
        var (line, column) = Position(VbConsumerCs, "service.DoWork()", "DoWork");
        Data(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "DoWork2", preview: false));

        var consumer = await File.ReadAllBytesAsync(VbConsumerCs);
        consumer.Take(3).Should().Equal(Utf8Bom, "a file with a byte order mark keeps it");
        consumer.Skip(3).Take(3).Should().NotEqual(Utf8Bom, "the byte order mark is not written twice");

        var vb = await File.ReadAllBytesAsync(TestServiceVb);
        vb.Take(3).Should().NotEqual(Utf8Bom);
        windows1252.GetString(vb).Should().Contain("' Größe, Maß und Übermaß").And.Contain("Public Sub DoWork2()");

        (await File.ReadAllBytesAsync(InterfaceVb)).Take(3).Should().NotEqual(Utf8Bom, "a file without a byte order mark gets none");
    }

    [Fact]
    public async Task RenameSymbol_FileOpenInEditorWithoutChanges_KeepsTheFilesEncoding()
    {
        // An editor buffer has no encoding of its own; the file on disk has no byte order mark.
        Data(await _service.LoadSolutionAsync(Solution));
        (await _service.SetDocumentTextAsync(InterfaceVb, await File.ReadAllTextAsync(InterfaceVb))).Should().BeTrue();

        var (line, column) = Position(VbConsumerCs, "service.DoWork()", "DoWork");
        Data(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "DoWork2", preview: false));

        var bytes = await File.ReadAllBytesAsync(InterfaceVb);
        bytes.Take(3).Should().NotEqual(Utf8Bom);
        Encoding.UTF8.GetString(bytes).Should().Contain("Sub DoWork2()");
    }

    [Fact]
    public async Task RenameSymbol_FileChangedOnDiskSinceLastSync_RefusesAndWritesNothing()
    {
        Data(await _service.LoadSolutionAsync(Solution));
        await _service.GetDocumentDiagnosticsAsync(VbConsumerCs); // the server reads the file before it changes
        var edited = (await File.ReadAllTextAsync(VbConsumerCs)) + "\n// edited outside the server\n";
        await File.WriteAllTextAsync(VbConsumerCs, edited);
        var before = SnapshotSources();

        var (line, column) = Position(VbConsumerCs, "service.DoWork()", "DoWork");
        var response = JObject.FromObject(await _service.RenameSymbolAsync(VbConsumerCs, line, column, "DoWork2", preview: false));

        response["success"]!.Value<bool>().Should().BeFalse();
        response.ToString().Should().Contain("VbConsumer.cs").And.Contain("sync_documents");
        foreach (var (path, bytes) in before)
            File.ReadAllBytes(path).Should().Equal(bytes, $"{Path.GetFileName(path)} must stay as it was");
    }

    [Fact]
    public async Task SyncDocuments_ReportsOnlyFilesWhoseTextChanged()
    {
        Data(await _service.LoadSolutionAsync(Solution));
        await _service.GetDocumentDiagnosticsAsync(Class1Cs); // the server reads the file before it changes
        var project = _service.GetSolutionForTesting()!.Projects.First(p => p.Name == "CsSample");
        _ = await _service.GetProjectCompilationAsync(project);
        await File.WriteAllTextAsync(Class1Cs, (await File.ReadAllTextAsync(Class1Cs)) + "\n// changed\n");

        var sync = Data(await _service.SyncDocumentsAsync(null));

        sync["updated"]!.Value<int>().Should().Be(1);
        sync["updatedFiles"]!.Values<string>().Should().ContainSingle().Which.Should().EndWith("Class1.cs");
        _service._compilationCache.Should().BeEmpty("a sync that changes a file clears the cached compilations");
    }

    [Fact]
    public async Task UnbuiltSolution_LoadCountsProjectsWithoutOutput_AndOnlyAnEmptySearchWarns()
    {
        // The copy has no bin folders, so neither project has build output.
        var load = Data(await _service.LoadSolutionAsync(Solution));
        load["projectsWithoutBuildOutput"]!.Value<int>().Should().Be(2);

        var empty = Data(await _service.GetDerivedTypesAsync("TestService"));
        empty["totalDerived"]!.Value<int>().Should().Be(0);
        empty["warning"]!.Value<string>().Should().Contain("no build output");

        var (line, column) = Position(InterfaceVb, "Public Interface ITestInterface", "ITestInterface");
        var found = Data(await _service.FindImplementationsAsync(InterfaceVb, line, column));
        found["totalImplementations"]!.Value<int>().Should().BeGreaterThan(0);
        found["warning"]!.Type.Should().Be(JTokenType.Null, "a search that found something does not warn");
    }

    private Dictionary<string, byte[]> SnapshotSources() =>
        Directory.EnumerateFiles(_folder, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToDictionary(path => path, File.ReadAllBytes);

    private static (int Line, int Column) Position(string file, string lineText, string name)
    {
        var lines = File.ReadAllText(file).ReplaceLineEndings("\n").Split('\n');
        var line = Array.FindIndex(lines, l => l.Contains(lineText, StringComparison.Ordinal));
        line.Should().BeGreaterThanOrEqualTo(0, $"{Path.GetFileName(file)} contains '{lineText}'");
        return (line, lines[line].IndexOf(name, StringComparison.Ordinal));
    }

    private static JToken Data(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }
}
