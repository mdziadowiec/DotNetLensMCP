using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetLensDaemon;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Drives an <see cref="McpServer"/> on a <see cref="DaemonToolHost"/> against the real
/// <c>DotNetLensDaemon.dll</c>, and compares its responses with an in-process server's. Every test
/// uses its own pipe name and kills every daemon process that still runs on it.
/// </summary>
[Collection("MixedSample")]
[SupportedOSPlatform("windows")]
public class DaemonToolHostTests
{
    // The only payload values allowed to differ between the two servers: the load time, and any
    // memory figure, from the load and health payloads.
    private const string IgnoredProperty = "loadedAt";
    private const string IgnoredPropertyFragment = "memory";

    // Serializes a response exactly as McpServer.RunAsync writes it to stdout.
    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    [Fact]
    public async Task ToolCalls_ThroughDaemon_AreByteIdenticalToInProcess()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var inProcess = new McpServer();
            using var host = CreateHost(pipeName);
            using var viaDaemon = new McpServer(host);
            var lines = File.ReadAllLines(MixedSamplePaths.TestServiceVb);
            var usageLine = Array.FindIndex(lines, l => l.Contains("Console.WriteLine(_value)", StringComparison.Ordinal));
            string[] requests =
            [
                ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }),
                ToolCall(2, "roslyn_get_project_structure", new JsonObject()),
                ToolCall(3, "roslyn_search_symbols", new JsonObject { ["query"] = "TestService" }),
                ToolCall(4, "roslyn_get_diagnostics", new JsonObject { ["filePath"] = MixedSamplePaths.TestServiceVb }),
                ToolCall(5, "roslyn_go_to_definition", new JsonObject
                {
                    ["filePath"] = MixedSamplePaths.TestServiceVb,
                    ["line"] = usageLine,
                    ["column"] = lines[usageLine].IndexOf("_value", StringComparison.Ordinal),
                }),
                ToolCall(6, "roslyn_go_to_definition", new JsonObject()),
            ];

            var responses = new List<string>();
            foreach (var request in requests)
            {
                var expected = Serialize(await inProcess.HandleRequestAsync(request));
                var actual = Serialize(await viaDaemon.HandleRequestAsync(request));
                if (await host.GetDaemonInfoAsync() is { } info)
                    seen.Add(info.ProcessId);

                AssertSameResponse(actual, expected, request);
                responses.Add(actual);
            }

            seen.Should().ContainSingle("every call after the load runs on the daemon");
            ResultText(responses[0])["success"]!.GetValue<bool>().Should().BeTrue();
            ResultText(responses[4])["success"]!.GetValue<bool>().Should().BeTrue();
            JsonNode.Parse(responses[5])!["error"]!["code"]!.GetValue<int>().Should().Be(JsonRpc.ErrorCodes.InvalidParams);
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task ToolCalls_RelativeFilePaths_ResolveAgainstFrontEndDirectory()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        var solutionFolder = Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!;
        var relativeFile = Path.GetRelativePath(solutionFolder, MixedSamplePaths.TestServiceVb);
        var originalDirectory = Environment.CurrentDirectory;
        try
        {
            using var inProcess = new McpServer();
            using var host = CreateHost(pipeName);
            using var viaDaemon = new McpServer(host);
            var load = ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath });
            await inProcess.HandleRequestAsync(load);
            await viaDaemon.HandleRequestAsync(load);
            string[] requests =
            [
                ToolCall(2, "roslyn_get_diagnostics", new JsonObject { ["filePath"] = relativeFile }),
                ToolCall(3, "roslyn_get_file_overview", new JsonObject { ["filePath"] = relativeFile }),
                ToolCall(4, "roslyn_validate_code", new JsonObject
                {
                    ["code"] = "Dim x As Integer = 1",
                    ["contextFilePath"] = relativeFile,
                }),
            ];

            var responses = new List<string>();
            foreach (var request in requests)
            {
                // The working directory belongs to the whole test process, so it is changed only
                // for the two calls.
                string expected, actual;
                Environment.CurrentDirectory = solutionFolder;
                try
                {
                    expected = Serialize(await inProcess.HandleRequestAsync(request));
                    actual = Serialize(await viaDaemon.HandleRequestAsync(request));
                }
                finally
                {
                    Environment.CurrentDirectory = originalDirectory;
                }

                AssertSameResponse(actual, expected, request);
                responses.Add(actual);
            }

            foreach (var response in responses)
                ResultText(response)["success"]!.GetValue<bool>().Should().BeTrue(response);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public void ResolvePathArguments_ChangesOnlyRelativePathsOfFilesInTheWorkingDirectory()
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"dotnet-lens-cwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workingDirectory, "src"));
        File.WriteAllText(Path.Combine(workingDirectory, "src", "Foo.cs"), "");
        try
        {
            AssertResolvedPathArguments(workingDirectory);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    private static void AssertResolvedPathArguments(string workingDirectory)
    {
        var absolute = Path.Combine(Path.GetTempPath(), "Absolute.cs");
        var arguments = new JsonObject
        {
            ["filePath"] = Path.Combine("src", "Foo.cs"),
            ["contextFilePath"] = absolute,
            ["filePaths"] = new JsonArray("src/Bar.cs"),
            ["projectPath"] = "src/App.csproj",
            ["scope"] = "file:Foo.cs",
            ["line"] = 3,
        }.ToJsonString();

        var resolved = JsonNode.Parse(DaemonToolHost.ResolvePathArguments(arguments, workingDirectory)!)!;

        resolved["filePath"]!.GetValue<string>().Should().Be(Path.Combine(workingDirectory, "src", "Foo.cs"));
        resolved["contextFilePath"]!.GetValue<string>().Should().Be(absolute);
        resolved["filePaths"]![0]!.GetValue<string>().Should().Be("src/Bar.cs", "sync_documents resolves it against the solution folder");
        resolved["projectPath"]!.GetValue<string>().Should().Be("src/App.csproj");
        resolved["scope"]!.GetValue<string>().Should().Be("file:Foo.cs");
        resolved["line"]!.GetValue<int>().Should().Be(3);
        DaemonToolHost.ResolvePathArguments(null, workingDirectory).Should().BeNull();

        // src/Missing.cs names no file in the working directory, so it stays relative for the daemon.
        var missing = """{"filePath":"src/Missing.cs"}""";
        DaemonToolHost.ResolvePathArguments(missing, workingDirectory).Should().Be(missing);
        foreach (var unchanged in new[] { """{"filePath":""}""", """{"filePath":42}""", """{"line":1}""" })
            DaemonToolHost.ResolvePathArguments(unchanged, workingDirectory).Should().Be(unchanged);
    }

    [Fact]
    public async Task NoSolution_ToolCallsMatchInProcess()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        try
        {
            using var inProcess = new McpServer();
            using var host = CreateHost(pipeName);
            using var viaDaemon = new McpServer(host);
            var missingSolution = Path.Combine(Path.GetTempPath(), $"dotnet-lens-test-{Guid.NewGuid():N}", "Missing.sln");
            string[] requests =
            [
                ToolCall(1, "roslyn_health_check", new JsonObject()),
                ToolCall(2, "roslyn_find_references", new JsonObject
                {
                    ["filePath"] = MixedSamplePaths.TestServiceVb,
                    ["line"] = 0,
                    ["column"] = 0,
                }),
                ToolCall(3, "roslyn_load_solution", new JsonObject { ["solutionPath"] = missingSolution }),
                ToolCall(4, "roslyn_load_solution", new JsonObject()),
            ];

            foreach (var request in requests)
            {
                var expected = Serialize(await inProcess.HandleRequestAsync(request));
                var actual = Serialize(await viaDaemon.HandleRequestAsync(request));

                AssertSameResponse(actual, expected, request);
            }

            (await host.GetDaemonInfoAsync()).Should().BeNull();
            DaemonProcesses.FindIds(pipeName).Should().BeEmpty("no call needed a daemon");
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task LoadSolution_ExistingDaemon_Reloads()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var host = CreateHost(pipeName);
            using var server = new McpServer(host);
            var load = ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath });

            var first = Serialize(await server.HandleRequestAsync(load));
            seen.Add((await host.GetDaemonInfoAsync())!.ProcessId);
            var second = Serialize(await server.HandleRequestAsync(load));
            seen.Add((await host.GetDaemonInfoAsync())!.ProcessId);

            ResultText(first)["success"]!.GetValue<bool>().Should().BeTrue();
            ResultText(second)["success"]!.GetValue<bool>().Should().BeTrue();
            seen.Should().ContainSingle("the second load reuses the running daemon");
            DaemonLogFile.ReadLines(pipeName).Count(line => line.Contains("Load finished: Loaded", StringComparison.Ordinal))
                .Should().Be(2, "the second load must reload, not return the first load's result");
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task LoadSolution_SecondHostOnRunningDaemon_AttachesWithoutReload()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var firstHost = CreateHost(pipeName);
            using var firstServer = new McpServer(firstHost);
            using var secondHost = CreateHost(pipeName);
            using var secondServer = new McpServer(secondHost);
            var load = ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath });

            var first = Serialize(await firstServer.HandleRequestAsync(load));
            seen.Add((await firstHost.GetDaemonInfoAsync())!.ProcessId);
            var second = Serialize(await secondServer.HandleRequestAsync(load));
            seen.Add((await secondHost.GetDaemonInfoAsync())!.ProcessId);

            ResultText(first)["success"]!.GetValue<bool>().Should().BeTrue(first);
            ResultText(second)["success"]!.GetValue<bool>().Should().BeTrue(second);
            seen.Should().ContainSingle("the second host attaches to the running daemon");
            DaemonLogFile.CountFinishedLoads(pipeName)
                .Should().Be(1, "a front-end's first load on a running daemon attaches to its workspace");
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task LoadSolution_AfterAutoLoad_AttachesOnceThenReloads()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        try
        {
            using var host = CreateHost(pipeName);
            using var server = new McpServer(host);
            var load = ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath });

            await server.AutoLoadSolutionAsync(MixedSamplePaths.SolutionPath);
            DaemonLogFile.CountFinishedLoads(pipeName).Should().Be(1, "the auto-load starts the daemon, which loads once");

            var first = Serialize(await server.HandleRequestAsync(load));
            ResultText(first)["success"]!.GetValue<bool>().Should().BeTrue(first);
            DaemonLogFile.CountFinishedLoads(pipeName)
                .Should().Be(1, "the first explicit load after the auto-load attaches to the workspace it just loaded");

            var second = Serialize(await server.HandleRequestAsync(load));
            ResultText(second)["success"]!.GetValue<bool>().Should().BeTrue(second);
            DaemonLogFile.CountFinishedLoads(pipeName)
                .Should().Be(2, "a second explicit load is a repeat load, which reloads");
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task DaemonToolHost_DaemonKilled_ReconnectsAndRetriesOnce()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        try
        {
            var links = new List<DaemonLink>();
            using var host = CreateHost(pipeName, links);
            using var server = new McpServer(host);
            await server.HandleRequestAsync(
                ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }));
            var killed = (await host.GetDaemonInfoAsync())!.ProcessId;

            // The host must know the connection is gone before the call: only then is a call run again.
            DaemonProcesses.Kill(pipeName, killed);
            await links[0].Disconnected.WaitAsync(TimeSpan.FromSeconds(30));
            var structure = Serialize(await server.HandleRequestAsync(ToolCall(2, "roslyn_get_project_structure", new JsonObject())));
            var replacement = (await host.GetDaemonInfoAsync())!.ProcessId;

            ResultText(structure)["success"]!.GetValue<bool>().Should().BeTrue(structure);
            replacement.Should().NotBe(killed);
            links.Should().HaveCount(2);
        }
        finally
        {
            DaemonProcesses.Kill(pipeName);
        }
    }

    [Fact]
    public async Task DaemonToolHost_ConnectionLostDuringCall_ReconnectsWithoutRerunning()
    {
        var first = new FakeDaemon(loseConnectionOnCall: true);
        var second = new FakeDaemon(loseConnectionOnCall: false);
        var daemons = new Queue<FakeDaemon>([first, second]);
        using var server = new McpServer(new DaemonToolHost((_, _) => Task.FromResult(daemons.Dequeue().Link)));
        await server.HandleRequestAsync(
            ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }));

        var rename = JsonNode.Parse(Serialize(await server.HandleRequestAsync(ToolCall(2, "roslyn_rename_symbol", new JsonObject()))))!;

        rename["error"]!["code"]!.GetValue<int>().Should().Be(JsonRpc.ErrorCodes.InternalError);
        rename["error"]!["message"]!.GetValue<string>().Should()
            .Contain("lost during roslyn_rename_symbol").And.Contain("outcome is unknown");
        first.ToolCalls.Should().Equal("roslyn_rename_symbol");
        second.InitialLoadWaits.Should().Be(1, "the host reconnects for the next call");
        second.ToolCalls.Should().BeEmpty("a call that may have run must not run again");

        await server.HandleRequestAsync(ToolCall(3, "roslyn_get_project_structure", new JsonObject()));
        second.ToolCalls.Should().Equal("roslyn_get_project_structure");
    }

    [Fact]
    public async Task DaemonToolHost_ConnectionLostDuringCall_ReconnectFails_ReportsBoth()
    {
        var first = new FakeDaemon(loseConnectionOnCall: true);
        var connects = 0;
        using var server = new McpServer(new DaemonToolHost((_, _) =>
            ++connects == 1 ? Task.FromResult(first.Link) : throw new TimeoutException("No DotNetLens daemon answered.")));
        await server.HandleRequestAsync(
            ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }));

        var rename = JsonNode.Parse(Serialize(await server.HandleRequestAsync(ToolCall(2, "roslyn_rename_symbol", new JsonObject()))))!;

        rename["error"]!["code"]!.GetValue<int>().Should().Be(JsonRpc.ErrorCodes.InternalError);
        rename["error"]!["message"]!.GetValue<string>().Should()
            .Contain("outcome is unknown").And.Contain("Reconnecting to the daemon failed: No DotNetLens daemon answered.");
        first.ToolCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task LoadSolution_DaemonLoadThrows_MatchesInProcessError()
    {
        // A file with a .sln name that is not a solution makes the load itself throw.
        var folder = Path.Combine(Path.GetTempPath(), $"dotnet-lens-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var solutionPath = Path.Combine(folder, "NotASolution.sln");
        await File.WriteAllTextAsync(solutionPath, "This is not a solution file.");
        var pipeName = DaemonProcesses.UniquePipeName();
        try
        {
            await using var daemon = new LocalDaemonHost(solutionPath, pipeName, TimeSpan.FromMinutes(5));
            await daemon.StartAsync();
            using var inProcess = new McpServer();
            using var viaDaemon = new McpServer(DaemonToolHost.ForPipe(pipeName));
            var load = ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = solutionPath });

            var (service, rpc) = await DaemonConnection.ConnectAsync(pipeName, null, TimeSpan.FromSeconds(10));
            using var _ = rpc;
            var initialLoad = () => service.WaitForInitialLoadAsync();

            var expected = Serialize(await inProcess.HandleRequestAsync(load));
            var actual = Serialize(await viaDaemon.HandleRequestAsync(load));

            var error = JsonNode.Parse(expected)!["error"];
            error.Should().NotBeNull("the in-process load must throw for this test to mean anything");
            actual.Should().Be(expected);
            var thrown = await initialLoad.Should().ThrowAsync<StreamJsonRpc.RemoteInvocationException>();
            thrown.Which.ErrorData.Should().BeOfType<ToolCallResult>("the failure kind must cross the pipe")
                .Which.Should().Be(new ToolCallResult(null, ToolFailure.Other, thrown.Which.Message));
            error!["message"]!.GetValue<string>().Should().EndWith(thrown.Which.Message);
        }
        finally
        {
            MixedSamplePaths.DeleteCopy(folder);
        }
    }

    /// <summary>
    /// A host whose daemons run the real exe on <paramref name="pipeName"/>, so they never meet a
    /// real front-end's daemon.
    /// </summary>
    private static DaemonToolHost CreateHost(string pipeName, List<DaemonLink>? links = null) =>
        new(async (solutionPath, ct) =>
        {
            var link = DaemonLink.From(await DaemonConnector.ConnectOrStartAsync(
                solutionPath, pipeName, DaemonProcesses.IdleArguments, null, ct));
            links?.Add(link);
            return link;
        });

    private static string ToolCall(int id, string name, JsonObject arguments) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }.ToJsonString();

    private static string Serialize(object? response) => JsonSerializer.Serialize(response, ResponseJsonOptions);

    private static JsonNode ResultText(string response) =>
        JsonNode.Parse(JsonNode.Parse(response)!["result"]!["content"]![0]!["text"]!.GetValue<string>())!;

    /// <summary>
    /// Requires byte-identical responses. Only a response whose payload carries an ignored property
    /// is compared with those values blanked out.
    /// </summary>
    private static void AssertSameResponse(string actual, string expected, string request)
    {
        var (normalizedActual, actualIgnored) = Normalize(actual);
        var (normalizedExpected, expectedIgnored) = Normalize(expected);
        if (!actualIgnored && !expectedIgnored)
            actual.Should().Be(expected, $"the daemon must answer {request} like the in-process server");
        else
            normalizedActual.Should().Be(normalizedExpected, $"the daemon must answer {request} like the in-process server");
    }

    private static (string Json, bool Ignored) Normalize(string response)
    {
        var root = JsonNode.Parse(response)!;
        if (root["result"]?["content"] is not JsonArray content)
            return (response, false);

        var ignored = false;
        foreach (var item in content)
        {
            var payload = JsonNode.Parse(item!["text"]!.GetValue<string>());
            if (payload is not null && Blank(payload))
            {
                ignored = true;
                item["text"] = payload.ToJsonString();
            }
        }

        return (root.ToJsonString(), ignored);
    }

    private static bool Blank(JsonNode node)
    {
        var blanked = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    if (name == IgnoredProperty || name.Contains(IgnoredPropertyFragment, StringComparison.OrdinalIgnoreCase))
                    {
                        obj[name] = "<ignored>";
                        blanked = true;
                    }
                    else if (obj[name] is { } child)
                    {
                        blanked |= Blank(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    if (child is not null)
                        blanked |= Blank(child);
                }

                break;
        }

        return blanked;
    }

    /// <summary>
    /// A daemon without a process. With <c>loseConnectionOnCall</c>, every tool call closes the
    /// connection and fails the way StreamJsonRpc fails a call in flight.
    /// </summary>
    private sealed class FakeDaemon(bool loseConnectionOnCall) : IDaemonService, IDisposable
    {
        private const string SuccessJson = """{"success":true}""";

        private readonly TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DaemonLink Link => new(this, _disconnected.Task, StartedByThisCall: true, this);

        public List<string> ToolCalls { get; } = [];

        public int InitialLoadWaits { get; private set; }

        public Task<ToolCallResult> CallToolAsync(string name, string? argumentsJson, CancellationToken cancellationToken = default)
        {
            ToolCalls.Add(name);
            if (!loseConnectionOnCall)
                return Task.FromResult(new ToolCallResult(SuccessJson));

            _disconnected.TrySetResult();
            return Task.FromException<ToolCallResult>(new StreamJsonRpc.ConnectionLostException());
        }

        public Task<string> WaitForInitialLoadAsync()
        {
            InitialLoadWaits++;
            return Task.FromResult(SuccessJson);
        }

        public Task<string> ReloadAsync() => Task.FromResult(SuccessJson);

        public Task<DaemonInfo> GetInfoAsync() =>
            Task.FromResult(new DaemonInfo(PipeNames.ContractVersion, PipeNames.ServerVersion, "", 0, DaemonLoadState.Loaded));

        public Task<bool> SetDocumentTextAsync(string filePath, string text) => Task.FromResult(false);

        public Task<bool> RestoreDocumentFromDiskAsync(string filePath) => Task.FromResult(false);

        public Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorDiagnostic>>([]);

        public Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorRange>>([]);

        public Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(
            string filePath, int line, int character, bool includeDeclaration, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorRange>>([]);

        public Task<EditorHover?> GetHoverAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<EditorHover?>(null);

        public Task<IReadOnlyList<EditorSymbol>> GetDocumentSymbolsAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorSymbol>>([]);

        public Task<IReadOnlyList<EditorSymbolLocation>> FindWorkspaceSymbolsAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorSymbolLocation>>([]);

        public Task<IReadOnlyList<EditorRange>> FindImplementationRangesAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorRange>>([]);

        public Task<IReadOnlyList<EditorCallHierarchyItem>> PrepareCallHierarchyAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorCallHierarchyItem>>([]);

        public Task<IReadOnlyList<EditorCall>> GetIncomingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorCall>>([]);

        public Task<IReadOnlyList<EditorCall>> GetOutgoingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EditorCall>>([]);

        public void Dispose() => _disconnected.TrySetResult();
    }
}
