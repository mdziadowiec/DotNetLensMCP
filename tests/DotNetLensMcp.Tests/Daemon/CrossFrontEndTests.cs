using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetLensDaemon;
using DotNetLensLsp;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Runs an LSP front-end and an MCP front-end on one in-process daemon, and checks that each sees
/// the other's changes. Every test gives its daemon its own pipe name and starts no process.
/// </summary>
/// <remarks>
/// On a daemon it did not start, MCP <c>roslyn_load_solution</c> reloads the solution, which drops
/// every client's buffers; the daemon then sends <c>documentsReset</c>, and the LSP sends its open
/// documents again.
/// </remarks>
[Collection("MixedSample")]
public class CrossFrontEndTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LoadWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    // Serializes a response as McpServer.RunAsync writes it to stdout.
    private static readonly JsonSerializerOptions ResponseJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public async Task LspDidChange_IsVisibleToNextMcpCall_WithoutSync()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        await using var daemon = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        await daemon.StartAsync();
        await using var lsp = await StartLspAsync(pipeName);
        var uri = FileUri.FromLocalPath(MixedSamplePaths.TestServiceVb);
        var diskText = await File.ReadAllTextAsync(MixedSamplePaths.TestServiceVb);

        await lsp.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri, languageId = "vb", version = 1, text = diskText },
        });
        await lsp.NextDiagnosticsAsync(uri, Wait);
        await lsp.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = diskText.Replace("Return _value", "Return _valu") } },
        });

        // The publish shows that the daemon has the new text; MCP gets no sync call.
        await lsp.NextDiagnosticsAsync(uri, Wait);

        // An MCP front-end that did not start the daemon reloads it, which drops the LSP's buffer.
        // The LSP sends it again on documentsReset, after the load call has returned, so the
        // diagnostics are polled until they show it, for at most Wait.
        using var mcp = new McpServer(DaemonToolHost.ForPipe(pipeName));
        await LoadAsync(mcp, MixedSamplePaths.SolutionPath);
        var diagnostics = await PollDiagnosticsAsync(mcp, MixedSamplePaths.TestServiceVb, "BC30451");

        diagnostics.Should().Contain("BC30451");
    }

    [Fact]
    public async Task McpRename_RepublishesLspDiagnostics()
    {
        // rename_symbol with preview: false writes the renamed files, so it runs on a copy.
        var folder = MixedSamplePaths.CopyToTemp();
        try
        {
            var solutionPath = Path.Combine(folder, "MixedSample.sln");
            var testService = Path.Combine(folder, "VbNetSample", "TestService.vb");
            var lines = await File.ReadAllLinesAsync(testService);
            var declarationLine = Array.FindIndex(lines, l => l.Contains("Private _value As Integer", StringComparison.Ordinal));
            var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
            await using var daemon = new LocalDaemonHost(solutionPath, pipeName, TimeSpan.FromMinutes(5));
            await daemon.StartAsync();
            using var mcp = new McpServer(DaemonToolHost.ForPipe(pipeName));
            await LoadAsync(mcp, solutionPath);
            await using var lsp = await StartLspAsync(pipeName);
            var uri = FileUri.FromLocalPath(testService);
            await lsp.NotifyAsync("textDocument/didOpen", new
            {
                textDocument = new { uri, languageId = "vb", version = 1, text = await File.ReadAllTextAsync(testService) },
            });
            await lsp.NextDiagnosticsAsync(uri, Wait);

            var rename = await CallToolAsync(mcp, 2, "roslyn_rename_symbol", new JsonObject
            {
                ["filePath"] = testService,
                ["line"] = declarationLine,
                ["column"] = lines[declarationLine].IndexOf("_value", StringComparison.Ordinal),
                ["newName"] = "_count",
                ["preview"] = false,
            });
            JsonNode.Parse(rename)!["success"]!.GetValue<bool>().Should().BeTrue(rename);

            var republished = () => lsp.NextDiagnosticsAsync(uri, Wait);
            await republished.Should().NotThrowAsync("the rename replaced the daemon's solution");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<LspTestClient> StartLspAsync(string pipeName)
    {
        var client = LspTestClient.Start(new LspServerOptions(PipeName: pipeName));
        await client.InitializeAsync(FileUri.FromLocalPath(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
        await client.Server.SolutionLoaded.WaitAsync(LoadWait);
        return client;
    }

    /// <summary>
    /// Calls <c>roslyn_get_diagnostics</c> until its result contains <paramref name="expected"/> or
    /// <see cref="Wait"/> has passed, and returns the last result.
    /// </summary>
    private static async Task<string> PollDiagnosticsAsync(McpServer mcp, string filePath, string expected)
    {
        var deadline = DateTime.UtcNow + Wait;
        var id = 100;
        string result;
        while (!(result = await CallToolAsync(mcp, id++, "roslyn_get_diagnostics", new JsonObject { ["filePath"] = filePath }))
            .Contains(expected, StringComparison.Ordinal) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval);
        }

        return result;
    }

    private static async Task LoadAsync(McpServer mcp, string solutionPath)
    {
        var load = await CallToolAsync(mcp, 1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = solutionPath });
        JsonNode.Parse(load)!["success"]!.GetValue<bool>().Should().BeTrue(load);
    }

    /// <summary>
    /// Calls one tool and returns the text of its result.
    /// </summary>
    private static async Task<string> CallToolAsync(McpServer mcp, int id, string name, JsonObject arguments)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }.ToJsonString();
        var response = JsonSerializer.Serialize(await mcp.HandleRequestAsync(request), ResponseJsonOptions);
        return JsonNode.Parse(response)!["result"]?["content"]?[0]?["text"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"{name} returned no result: {response}");
    }
}
