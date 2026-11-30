using System.Text.Json;
using DotNetLensDaemon;
using DotNetLensLsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

/// <summary>
/// Hosts one daemon on MixedSample for <see cref="LspRoslynTests"/>; each test connects its own LSP
/// server to it. <see cref="Service"/> is the fixture's own connection to that daemon.
/// </summary>
public sealed class MixedSampleServiceFixture : IAsyncLifetime
{
    private StreamJsonRpc.JsonRpc? _rpc;

    public MixedSampleServiceFixture()
    {
        Host = new LocalDaemonHost(MixedSamplePaths.SolutionPath, PipeName, TimeSpan.FromMinutes(10));
    }

    public string PipeName { get; } = $"dotnet-lens-test-{Guid.NewGuid():N}";

    public LocalDaemonHost Host { get; }

    public IDaemonService Service { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Host.StartAsync();
        (Service, _rpc) = await DaemonConnection.ConnectAsync(PipeName, null, TimeSpan.FromSeconds(10));
        var result = JObject.Parse(await Service.WaitForInitialLoadAsync());
        result["success"]!.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");
    }

    /// <summary>
    /// Waits until the previous test's LSP connection has closed and the daemon has run the overlay
    /// release that follows, so its workspace change cannot reach the next test's server.
    /// </summary>
    public async Task SettleAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Host.ConnectedClients > 1 && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        // The release is queued just after the connection count drops; a queued call runs after it.
        await Task.Delay(50);
        await Service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb);
    }

    public async Task DisposeAsync()
    {
        _rpc?.Dispose();
        await Host.DisposeAsync();
    }
}

[Collection("MixedSample")]
public class LspRoslynTests : IClassFixture<MixedSampleServiceFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly MixedSampleServiceFixture _fixture;
    private readonly string _diskText;
    private readonly string[] _lines;
    private readonly string _uri;

    public LspRoslynTests(MixedSampleServiceFixture fixture)
    {
        _fixture = fixture;
        _diskText = File.ReadAllText(MixedSamplePaths.TestServiceVb);
        _lines = _diskText.ReplaceLineEndings("\n").Split('\n');
        _uri = ClientStyleUri(MixedSamplePaths.TestServiceVb);
    }

    private string BrokenText => _diskText.Replace("Return _value", "Return _valu");

    [Fact]
    public async Task DidOpen_ClientStyleUri_PublishesSameUriString()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, BrokenText);

            var published = await client.NextDiagnosticsAsync(_uri, Wait);

            published.GetProperty("uri").GetString().Should().Be(_uri);
            var diagnostics = published.GetProperty("diagnostics");
            diagnostics.GetArrayLength().Should().Be(1);
            diagnostics[0].GetProperty("code").GetString().Should().Be("BC30451");
            diagnostics[0].GetProperty("severity").GetInt32().Should().Be(1);
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task DidChange_FixingError_PublishesEmptyDiagnostics()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, BrokenText);
            (await client.NextDiagnosticsAsync(_uri, Wait)).GetProperty("diagnostics").GetArrayLength().Should().Be(1);

            await ChangeAsync(client, version: 2, new { text = _diskText });

            (await client.NextDiagnosticsAsync(_uri, Wait)).GetProperty("diagnostics").GetArrayLength().Should().Be(0);
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task DidChange_RangedEvent_AppliesEditToStoredText()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, _diskText);
            await client.NextDiagnosticsAsync(_uri, Wait);
            var line = LineOf("Return _value");
            var start = _lines[line].IndexOf("_value", StringComparison.Ordinal);

            await ChangeAsync(client, version: 2, new
            {
                range = new { start = new { line, character = start }, end = new { line, character = start + 6 } },
                text = "_valu",
            });

            var diagnostics = (await client.NextDiagnosticsAsync(_uri, Wait)).GetProperty("diagnostics");
            diagnostics.GetArrayLength().Should().Be(1);
            diagnostics[0].GetProperty("code").GetString().Should().Be("BC30451");
            diagnostics[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32().Should().Be(line);
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task DidChangeThenDefinition_NotAwaited_AnswersFromNewText()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, _diskText);
            await client.NextDiagnosticsAsync(_uri, Wait);
            var usageLine = LineOf("Console.WriteLine(_value)");
            var character = _lines[usageLine].IndexOf("_value", StringComparison.Ordinal);

            var change = ChangeAsync(client, version: 2, new { text = "\n" + _diskText });
            var definition = client.RequestAsync("textDocument/definition", new
            {
                textDocument = new { uri = _uri },
                position = new { line = usageLine + 1, character },
            });
            await change;

            var locations = await definition;
            locations.GetArrayLength().Should().Be(1);
            locations[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32()
                .Should().Be(LineOf("Private _value As Integer") + 1);
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task Definition_OnFieldUsage_ReturnsLocationInSameFile()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, _diskText);
            var usageLine = LineOf("Console.WriteLine(_value)");

            var locations = await client.RequestAsync("textDocument/definition", new
            {
                textDocument = new { uri = _uri },
                position = new { line = usageLine, character = _lines[usageLine].IndexOf("_value", StringComparison.Ordinal) },
            });

            locations.GetArrayLength().Should().Be(1);
            FileUri.ToLocalPath(locations[0].GetProperty("uri").GetString()!)
                .Should().BeEquivalentTo(MixedSamplePaths.TestServiceVb);
            locations[0].GetProperty("range").GetProperty("start").GetProperty("line").GetInt32()
                .Should().Be(LineOf("Private _value As Integer"));
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task References_IncludeDeclarationFalse_ReturnsThree()
    {
        await using var client = await StartAsync();
        try
        {
            await OpenAsync(client, _diskText);
            var declarationLine = LineOf("Private _value As Integer");

            var locations = await client.RequestAsync("textDocument/references", new
            {
                textDocument = new { uri = _uri },
                position = new { line = declarationLine, character = _lines[declarationLine].IndexOf("_value", StringComparison.Ordinal) },
                context = new { includeDeclaration = false },
            });

            locations.GetArrayLength().Should().Be(3);
        }
        finally
        {
            await CloseAsync(client);
        }
    }

    [Fact]
    public async Task Definition_FileNotInSolution_ReturnsEmptyArray()
    {
        await using var client = await StartAsync();

        var locations = await client.RequestAsync("textDocument/definition", new
        {
            textDocument = new { uri = ClientStyleUri(Path.Combine(Path.GetTempPath(), "NotInSolution.vb")) },
            position = new { line = 0, character = 0 },
        });

        locations.ValueKind.Should().Be(JsonValueKind.Array);
        locations.GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task DidClose_AfterBrokenEdit_RestoresDiskTextAndClears()
    {
        await using var client = await StartAsync();
        await OpenAsync(client, BrokenText);
        (await client.NextDiagnosticsAsync(_uri, Wait)).GetProperty("diagnostics").GetArrayLength().Should().Be(1);

        await CloseAsync(client);

        (await client.NextDiagnosticsAsync(_uri, Wait)).GetProperty("diagnostics").GetArrayLength().Should().Be(0);
        (await _fixture.Service.GetDocumentDiagnosticsAsync(MixedSamplePaths.TestServiceVb)).Should().BeEmpty();
    }

    [Fact]
    public async Task DidOpen_BeforeLoad_PublishesAfterLoad()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        await using var daemon = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        await daemon.StartAsync();
        await using var client = LspTestClient.Start(new LspServerOptions(PipeName: pipeName));

        await client.InitializeAsync(ClientStyleUri(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
        client.Server.SolutionLoaded.IsCompleted.Should().BeFalse("initialize must not wait for the solution load");

        await OpenAsync(client, BrokenText);
        var usageLine = LineOf("Console.WriteLine(_value)");
        var early = await client.RequestAsync("textDocument/definition", new
        {
            textDocument = new { uri = _uri },
            position = new { line = usageLine, character = _lines[usageLine].IndexOf("_value", StringComparison.Ordinal) },
        });
        client.Server.SolutionLoaded.IsCompleted.Should().BeTrue("a request made during the load waits for it");
        early.GetArrayLength().Should().Be(1, "after the load, the definition is found, not reported as missing");

        var published = await client.NextDiagnosticsAsync(_uri, Wait);
        published.GetProperty("diagnostics").EnumerateArray()
            .Select(d => d.GetProperty("code").GetString())
            .Should().Contain("BC30451");
    }

    [Fact]
    public async Task Definition_LoadOutlastsTheWait_FailsWithStillLoading()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        await using var daemon = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        await daemon.StartAsync();
        await using var client = LspTestClient.Start(new LspServerOptions(PipeName: pipeName, LoadWait: TimeSpan.Zero));
        await client.InitializeAsync(ClientStyleUri(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
        await OpenAsync(client, _diskText);

        var request = () => client.RequestAsync("textDocument/definition", new
        {
            textDocument = new { uri = _uri },
            position = new { line = 0, character = 0 },
        });

        client.Server.SolutionLoaded.IsCompleted.Should().BeFalse("the load takes seconds");
        var failure = await request.Should().ThrowAsync<RemoteInvocationException>();
        failure.Which.ErrorCode.Should().Be(-32803, "RequestFailed tells the client the answer is not 'nothing found'");
        failure.Which.Message.Should().Contain("still loading");
        await client.Server.SolutionLoaded.WaitAsync(TimeSpan.FromMinutes(2));
    }

    private async Task<LspTestClient> StartAsync()
    {
        await _fixture.SettleAsync();
        var client = LspTestClient.Start(new LspServerOptions(PipeName: _fixture.PipeName));
        await client.InitializeAsync(ClientStyleUri(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));

        // The daemon has loaded already; connecting to it and taking over its state is quick.
        await client.Server.SolutionLoaded.WaitAsync(TimeSpan.FromSeconds(30));
        return client;
    }

    private Task OpenAsync(LspTestClient client, string text) =>
        client.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = _uri, languageId = "vb", version = 1, text },
        });

    private Task ChangeAsync(LspTestClient client, int version, object change) =>
        client.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri = _uri, version },
            contentChanges = new[] { change },
        });

    private Task CloseAsync(LspTestClient client) =>
        client.NotifyAsync("textDocument/didClose", new { textDocument = new { uri = _uri } });

    private int LineOf(string text) =>
        Array.FindIndex(_lines, l => l.Contains(text, StringComparison.Ordinal));

    /// <summary>Spells a path the way VS Code-style clients do: <c>file:///d%3A/dir/file.vb</c>.</summary>
    private static string ClientStyleUri(string path)
    {
        var full = Path.GetFullPath(path);
        var rest = string.Join('/', full[2..].Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
        return $"file:///{char.ToLowerInvariant(full[0])}%3A{rest}";
    }
}
