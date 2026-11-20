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
/// uses its own pipe name and kills every daemon process it saw.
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
            DaemonProcesses.Kill(pipeName, seen);
        }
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
            DaemonProcesses.Kill(pipeName, []);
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
            ReadLog(pipeName).Count(line => line.Contains("Load finished: Loaded", StringComparison.Ordinal))
                .Should().Be(2, "the second load must reload, not return the first load's result");
        }
        finally
        {
            DaemonProcesses.Kill(pipeName, seen);
        }
    }

    [Fact]
    public async Task DaemonToolHost_DaemonKilled_ReconnectsAndRetriesOnce()
    {
        var pipeName = DaemonProcesses.UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var host = CreateHost(pipeName);
            using var server = new McpServer(host);
            await server.HandleRequestAsync(
                ToolCall(1, "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }));
            var killed = (await host.GetDaemonInfoAsync())!.ProcessId;
            seen.Add(killed);

            DaemonProcesses.Kill(killed);
            var structure = Serialize(await server.HandleRequestAsync(ToolCall(2, "roslyn_get_project_structure", new JsonObject())));
            var replacement = (await host.GetDaemonInfoAsync())!.ProcessId;
            seen.Add(replacement);

            ResultText(structure)["success"]!.GetValue<bool>().Should().BeTrue(structure);
            replacement.Should().NotBe(killed);
        }
        finally
        {
            DaemonProcesses.Kill(pipeName, seen);
        }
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
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// A host whose daemons run the real exe on <paramref name="pipeName"/>, so they never meet a
    /// real front-end's daemon.
    /// </summary>
    private static DaemonToolHost CreateHost(string pipeName) =>
        new(async (solutionPath, ct) => DaemonLink.From(await DaemonConnector.ConnectOrStartAsync(
            solutionPath, pipeName, DaemonProcesses.IdleArguments, null, ct)));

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

    private static List<string> ReadLog(string pipeName)
    {
        using var stream = new FileStream(
            DaemonPaths.LogPathFor(pipeName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }
}
