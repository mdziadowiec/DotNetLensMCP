using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetLensDaemon;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

[Collection("MixedSample")]
public class LocalDaemonHostTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    [Fact]
    public async Task CallTool_HealthCheck_MatchesInProcessJson()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();

        var result = await client.Service.CallToolAsync("roslyn_health_check", "{}");

        using var inProcess = await LoadInProcessAsync();
        var expected = JsonSerializer.SerializeToNode(await inProcess.GetHealthCheckAsync(), ToolJsonOptions)!;
        result.Failure.Should().Be(ToolFailure.None);
        var actual = JsonNode.Parse(result.ResultJson!)!;
        actual["status"]!.GetValue<string>().Should().Be(expected["status"]!.GetValue<string>()).And.Be("Ready");
        actual["solution"]!["projects"]!.GetValue<int>().Should().Be(expected["solution"]!["projects"]!.GetValue<int>());
        actual["serverVersion"]!.GetValue<string>().Should().Be(expected["serverVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task CallTool_MissingArgument_ReturnsInvalidArguments()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();

        var result = await client.Service.CallToolAsync("roslyn_go_to_definition", "{}");

        result.Failure.Should().Be(ToolFailure.InvalidArguments);
        result.ResultJson.Should().BeNull();
        result.Message.Should().Contain("filePath");
    }

    [Fact]
    public async Task CallTool_FileNotInSolution_MatchesInProcess()
    {
        var notInSolution = Path.Combine(Path.GetTempPath(), "NotInSolution.cs");
        var arguments = new JsonObject { ["filePath"] = notInSolution };
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();

        var actual = await client.Service.CallToolAsync("roslyn_get_file_overview", arguments.ToJsonString());

        using var inProcess = await LoadInProcessAsync();
        ToolCallResult expected;
        try
        {
            var handler = new McpToolCallHandler(inProcess);
            var result = await handler.HandleAsync("roslyn_get_file_overview", new ToolArguments(arguments.DeepClone().AsObject()));
            expected = new ToolCallResult(JsonSerializer.Serialize(result, ToolJsonOptions));
        }
        catch (FileNotFoundException ex)
        {
            expected = new ToolCallResult(null, ToolFailure.FileNotFound, ex.Message);
        }

        actual.Should().Be(expected);
    }

    [Fact]
    public async Task SetDocumentText_FromOneClient_VisibleToToolCallFromAnother()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var a = await daemon.ConnectAsync();
        var b = await daemon.ConnectAsync();
        await a.Service.WaitForInitialLoadAsync();

        (await a.Service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, await BrokenTestServiceTextAsync()))
            .Should().BeTrue();
        var result = await b.Service.CallToolAsync("roslyn_get_diagnostics", DiagnosticsArguments());

        result.Failure.Should().Be(ToolFailure.None);
        result.ResultJson.Should().Contain("BC30451");
    }

    [Fact]
    public async Task SetDocumentText_BroadcastsWorkspaceChangedToOtherClients()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var a = await daemon.ConnectAsync();
        await a.Service.WaitForInitialLoadAsync();

        // B connects after the load, so the load's own notification cannot satisfy the test.
        var events = new RecordingDaemonEvents();
        var b = await daemon.ConnectAsync(events);
        await b.Service.GetInfoAsync();
        await a.Service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, await BrokenTestServiceTextAsync());

        (await events.WaitForChangeAsync(EventTimeout)).Should().BeTrue("client B should be told the workspace changed");
    }

    [Fact]
    public async Task SetDocumentText_DoesNotNotifyTheClientThatMadeTheChange()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var loader = await daemon.ConnectAsync();
        await loader.Service.WaitForInitialLoadAsync();

        // Both connect after the load, so the load's own notification cannot reach either.
        var aEvents = new RecordingDaemonEvents();
        var bEvents = new RecordingDaemonEvents();
        var a = await daemon.ConnectAsync(aEvents);
        var b = await daemon.ConnectAsync(bEvents);
        await a.Service.GetInfoAsync();
        await b.Service.GetInfoAsync();
        await a.Service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, await BrokenTestServiceTextAsync());

        // B's notification is sent in the same broadcast as A's would be, so once B has it, A's has had its chance.
        (await bEvents.WaitForChangeAsync(EventTimeout)).Should().BeTrue("client B should be told the workspace changed");
        (await aEvents.WaitForChangeAsync(TimeSpan.FromMilliseconds(500))).Should()
            .BeFalse("client A made the change and must not get its echo");
    }

    [Fact]
    public async Task ConnectionClosed_RestoresDiskTextForItsOverlays()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var a = await daemon.ConnectAsync();
        var b = await daemon.ConnectAsync();
        await a.Service.WaitForInitialLoadAsync();
        await a.Service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, await BrokenTestServiceTextAsync());
        (await ErrorCodesAsync(b.Service)).Should().Contain("BC30451");

        a.Rpc.Dispose();

        var deadline = DateTime.UtcNow + EventTimeout;
        IReadOnlyList<string> codes;
        do
        {
            await Task.Delay(100);
            codes = await ErrorCodesAsync(b.Service);
        }
        while (codes.Count > 0 && DateTime.UtcNow < deadline);

        codes.Should().BeEmpty("closing A should drop the text only A had set");
    }

    [Fact]
    public async Task IdleTimeout_NoClients_CompletesHost()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath, TimeSpan.FromSeconds(1));
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();
        daemon.Host.ConnectedClients.Should().Be(1);

        client.Rpc.Dispose();

        var finished = await Task.WhenAny(daemon.Host.Completion, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(daemon.Host.Completion, "the host should exit once idle with no clients");
        daemon.Host.ConnectedClients.Should().Be(0);
    }

    [Fact]
    public async Task Reload_ReturnsSuccessAndClearsOverlays()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();
        await client.Service.SetDocumentTextAsync(MixedSamplePaths.TestServiceVb, await BrokenTestServiceTextAsync());

        var reload = JsonNode.Parse(await client.Service.ReloadAsync())!;

        reload["success"]!.GetValue<bool>().Should().BeTrue();
        using var inProcess = await LoadInProcessAsync();
        var expected = await inProcess.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb);
        (await client.Service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Reload_SendsDocumentsResetToConnectedClients()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var loader = await daemon.ConnectAsync();
        await loader.Service.WaitForInitialLoadAsync();

        // B connects after the initial load, so only the reload can reset its documents.
        var events = new RecordingDaemonEvents();
        var b = await daemon.ConnectAsync(events);
        await b.Service.GetInfoAsync();
        await loader.Service.ReloadAsync();

        (await events.WaitForDocumentsResetAsync(EventTimeout)).Should()
            .BeTrue("a reload drops every client's buffers, so client B should be told to send them again");
    }

    [Fact]
    public async Task CallTool_LoadSolution_ReloadsOwnSolutionAndRefusesAnother()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);
        var client = await daemon.ConnectAsync();
        await client.Service.WaitForInitialLoadAsync();
        var other = Path.Combine(Path.GetTempPath(), $"dotnet-lens-test-{Guid.NewGuid():N}", "Other.sln");

        var own = await client.Service.CallToolAsync(
            "roslyn_load_solution", new JsonObject { ["solutionPath"] = MixedSamplePaths.SolutionPath }.ToJsonString());
        var refused = await client.Service.CallToolAsync(
            "roslyn_load_solution", new JsonObject { ["solutionPath"] = other }.ToJsonString());

        own.Failure.Should().Be(ToolFailure.None);
        JsonNode.Parse(own.ResultJson!)!["success"]!.GetValue<bool>().Should().BeTrue();
        File.ReadAllLines(DaemonPaths.LogPathFor(daemon.PipeName))
            .Count(line => line.Contains("Load finished: Loaded", StringComparison.Ordinal))
            .Should().Be(2, "loading the daemon's own solution is a reload through the host");
        refused.Failure.Should().Be(ToolFailure.InvalidArguments);
        refused.Message.Should().Contain(other).And.Contain(MixedSamplePaths.SolutionPath);
        (await client.Service.GetInfoAsync()).SolutionPath.Should().Be(MixedSamplePaths.SolutionPath);
    }

    [Fact]
    public async Task Connect_PendingBeforeStart_ServesInitialLoad()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        await using var host = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        var connecting = DaemonConnection.ConnectAsync(pipeName, null, TimeSpan.FromSeconds(10));

        await host.StartAsync();
        var (service, rpc) = await connecting;
        using var _ = rpc;

        JsonNode.Parse(await service.WaitForInitialLoadAsync())!["success"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task AbortedConnects_DoNotStopHost()
    {
        await using var daemon = await DaemonClientFactory.StartAsync(MixedSamplePaths.SolutionPath);

        // Clients that close at once can catch a listener before it waits for a connection, which
        // surfaces as an IOException in the accept loop.
        for (var round = 0; round < 20; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                using var raw = new System.IO.Pipes.NamedPipeClientStream(
                    ".", daemon.PipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                await raw.ConnectAsync(10_000);
            })));
        }

        var client = await daemon.ConnectAsync();
        (await client.Service.GetInfoAsync()).SolutionPath.Should().Be(MixedSamplePaths.SolutionPath);
        daemon.Host.Completion.IsCompleted.Should().BeFalse("aborted connections must not stop the host");
    }

    private static async Task<RoslynService> LoadInProcessAsync()
    {
        var service = new RoslynService();
        var load = JsonSerializer.SerializeToNode(await service.LoadSolutionAsync(MixedSamplePaths.SolutionPath), ToolJsonOptions)!;
        load["success"]!.GetValue<bool>().Should().BeTrue();
        return service;
    }

    private static async Task<string> BrokenTestServiceTextAsync()
    {
        var text = await File.ReadAllTextAsync(MixedSamplePaths.TestServiceVb);
        return text.Replace("Return _value", "Return _valu");
    }

    private static string DiagnosticsArguments() =>
        new JsonObject { ["filePath"] = MixedSamplePaths.TestServiceVb }.ToJsonString();

    private static async Task<IReadOnlyList<string>> ErrorCodesAsync(IDaemonService service) =>
        (await service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb))
            .Where(d => d.Level == EditorDiagnosticLevel.Error)
            .Select(d => d.Code)
            .ToList();
}
