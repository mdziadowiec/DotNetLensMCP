using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetLensLsp;
using FluentAssertions;
using StreamJsonRpc;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

[Collection("MixedSample")]
public class LspProtocolTests
{
    private const string ProbeUri = "file:///d%3A/x/A.vb";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Initialize_ReturnsCapabilitiesAndServerInfo()
    {
        await using var client = LspTestClient.Start();

        var result = await client.InitializeAsync("file:///d%3A/x");

        var capabilities = result.GetProperty("capabilities");
        var sync = capabilities.GetProperty("textDocumentSync");
        sync.GetProperty("openClose").GetBoolean().Should().BeTrue();
        sync.GetProperty("change").GetInt32().Should().Be(1);
        sync.GetProperty("save").GetProperty("includeText").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("definitionProvider").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("referencesProvider").GetBoolean().Should().BeTrue();
        capabilities.TryGetProperty("diagnosticProvider", out _).Should().BeFalse();

        var serverInfo = result.GetProperty("serverInfo");
        serverInfo.GetProperty("name").GetString().Should().Be("dotnet-lens-lsp");
        serverInfo.GetProperty("version").GetString().Should().Be("1.0.4");
    }

    [Fact]
    public async Task DidOpen_PublishesSyntheticDiagnosticForSameUri()
    {
        await using var client = LspTestClient.Start();
        await client.InitializeAsync("file:///d%3A/x");

        await client.NotifyAsync("textDocument/didOpen", new
        {
            textDocument = new { uri = ProbeUri, languageId = "vb", version = 1, text = "Module M\nEnd Module\n" }
        });
        AssertSyntheticDiagnostic(await client.NextDiagnosticsAsync(ProbeUri, Wait));

        await client.NotifyAsync("textDocument/didChange", new
        {
            textDocument = new { uri = ProbeUri, version = 2 },
            contentChanges = new[] { new { text = "Module M\n\nEnd Module\n" } }
        });
        AssertSyntheticDiagnostic(await client.NextDiagnosticsAsync(ProbeUri, Wait));

        await client.NotifyAsync("textDocument/didSave", new
        {
            textDocument = new { uri = ProbeUri },
            text = "Module M\n\nEnd Module\n"
        });
        AssertSyntheticDiagnostic(await client.NextDiagnosticsAsync(ProbeUri, Wait));
    }

    [Fact]
    public async Task ShutdownThenExit_CompletesRunAsyncWithZero()
    {
        await using var client = LspTestClient.Start();
        await client.InitializeAsync("file:///d%3A/x");

        await client.RequestAsync("shutdown", new { });
        await client.NotifyAsync("exit", new { });

        (await client.ServerRun.WaitAsync(Wait)).Should().Be(0);
    }

    [Fact]
    public async Task ExitWithoutShutdown_CompletesRunAsyncWithOne()
    {
        await using var client = LspTestClient.Start();
        await client.InitializeAsync("file:///d%3A/x");

        await client.NotifyAsync("exit", new { });

        (await client.ServerRun.WaitAsync(Wait)).Should().Be(1);
    }

    [Fact]
    public async Task MessageLog_RecordsCompleteMessagesBothDirections()
    {
        var logPath = Path.Combine(Path.GetTempPath(), $"dotnet-lens-lsp-test-{Guid.NewGuid():N}.log");
        try
        {
            await using (var client = LspTestClient.Start(new LspServerOptions(LogPath: logPath)))
            {
                await client.InitializeAsync("file:///d%3A/x");

                var unknown = async () => await client.RequestAsync("custom/unknown", new { a = 1 });
                (await unknown.Should().ThrowAsync<RemoteMethodNotFoundException>())
                    .Which.ErrorCode.Should().Be((StreamJsonRpc.Protocol.JsonRpcErrorCode)(-32601));

                await client.NotifyAsync("custom/ping", new { b = 2 });
                await client.RequestAsync("shutdown", new { });
                await client.NotifyAsync("exit", new { });
                await client.ServerRun.WaitAsync(Wait);
            }

            var lines = await File.ReadAllLinesAsync(logPath);
            var linePattern = new Regex(@"^\S+ (<--|-->) (.+)$");
            lines.Should().NotBeEmpty();
            foreach (var line in lines)
            {
                var match = linePattern.Match(line);
                match.Success.Should().BeTrue($"log line should be '<timestamp> <arrow> <json>': {line}");
                var parse = () => JsonDocument.Parse(match.Groups[2].Value).Dispose();
                parse.Should().NotThrow($"log line body should be one complete JSON message: {line}");
            }

            lines.Count(l => l.Contains(" <-- ") && l.Contains("\"initialize\"")).Should().Be(1);
            lines.Count(l => l.Contains(" <-- ") && l.Contains("\"custom/unknown\"")).Should().Be(1);
            lines.Count(l => l.Contains(" <-- ") && l.Contains("\"custom/ping\"")).Should().Be(1);
            lines.Should().Contain(l => l.Contains(" --> ") && l.Contains("\"serverInfo\""));
        }
        finally
        {
            File.Delete(logPath);
        }
    }

    [Fact]
    public async Task FramePump_ReadsSplitHeadersAndMultipleFrames()
    {
        var first = "{\"jsonrpc\":\"2.0\",\"method\":\"a\"}"u8.ToArray();
        var second = "{\"jsonrpc\":\"2.0\",\"method\":\"bé\"}"u8.ToArray();
        var buffer = new MemoryStream();
        foreach (var body in new[] { first, second })
        {
            buffer.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            buffer.Write(body);
        }

        using var source = new OneBytePerReadStream(buffer.ToArray());

        (await FramePump.ReadFrameAsync(source, CancellationToken.None)).Should().Equal(first);
        (await FramePump.ReadFrameAsync(source, CancellationToken.None)).Should().Equal(second);
        (await FramePump.ReadFrameAsync(source, CancellationToken.None)).Should().BeNull();
    }

    private static void AssertSyntheticDiagnostic(JsonElement published)
    {
        published.GetProperty("uri").GetString().Should().Be(ProbeUri);
        var diagnostics = published.GetProperty("diagnostics");
        diagnostics.GetArrayLength().Should().Be(1);

        var diagnostic = diagnostics[0];
        var range = diagnostic.GetProperty("range");
        range.GetProperty("start").GetProperty("line").GetInt32().Should().Be(0);
        range.GetProperty("start").GetProperty("character").GetInt32().Should().Be(0);
        range.GetProperty("end").GetProperty("line").GetInt32().Should().Be(0);
        range.GetProperty("end").GetProperty("character").GetInt32().Should().Be(1);
        diagnostic.GetProperty("severity").GetInt32().Should().Be(1);
        diagnostic.GetProperty("source").GetString().Should().Be("dotnet-lens-lsp");
        diagnostic.GetProperty("message").GetString().Should().Be("dotnet-lens-lsp probe diagnostic");
    }

    /// <summary>A read-only stream that returns at most one byte per read, to exercise split frames.</summary>
    private sealed class OneBytePerReadStream(byte[] data) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, 1), cancellationToken);
    }
}
