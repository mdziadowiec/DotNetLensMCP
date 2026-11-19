using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using DotNetLensLsp;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace DotNetLensMcp.Tests.Lsp;

/// <summary>
/// An in-process LSP client connected to an <see cref="LspServer"/> over a duplex stream pair.
/// </summary>
internal sealed class LspTestClient : IAsyncDisposable
{
    private readonly StreamJsonRpc.JsonRpc _rpc;
    private readonly ConcurrentDictionary<string, Channel<JsonElement>> _diagnostics = new(StringComparer.Ordinal);

    private LspTestClient(LspServer server, Stream clientStream)
    {
        Server = server;
        ServerRun = server.RunAsync();

        var formatter = new SystemTextJsonFormatter();
        _rpc = new StreamJsonRpc.JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        _rpc.AddLocalRpcTarget(new ClientTarget(this));
        _rpc.StartListening();
    }

    public LspServer Server { get; }

    public Task<int> ServerRun { get; }

    public static LspTestClient Start(LspServerOptions? options = null)
    {
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        var server = new LspServer(serverStream, serverStream, options ?? new LspServerOptions());
        return new LspTestClient(server, clientStream);
    }

    /// <summary>Sends <c>initialize</c> and then <c>initialized</c>, as a real client does.</summary>
    public async Task<JsonElement> InitializeAsync(string rootUri)
    {
        var result = await RequestAsync("initialize", new { processId = (int?)null, rootUri, capabilities = new { } });
        await NotifyAsync("initialized", new { });
        return result;
    }

    public Task NotifyAsync(string method, object @params) =>
        _rpc.NotifyWithParameterObjectAsync(method, @params);

    public Task<JsonElement> RequestAsync(string method, object @params) =>
        _rpc.InvokeWithParameterObjectAsync<JsonElement>(method, @params);

    /// <summary>Waits for the next <c>textDocument/publishDiagnostics</c> whose <c>uri</c> equals <paramref name="uri"/>.</summary>
    public async Task<JsonElement> NextDiagnosticsAsync(string uri, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await ChannelFor(uri).Reader.ReadAsync(cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _rpc.Dispose();
        await Server.DisposeAsync();
    }

    private Channel<JsonElement> ChannelFor(string uri) =>
        _diagnostics.GetOrAdd(uri, _ => Channel.CreateUnbounded<JsonElement>());

    private sealed class ClientTarget(LspTestClient owner)
    {
        [JsonRpcMethod("textDocument/publishDiagnostics", UseSingleObjectParameterDeserialization = true)]
        public void PublishDiagnostics(JsonElement @params)
        {
            var uri = @params.GetProperty("uri").GetString()!;
            owner.ChannelFor(uri).Writer.TryWrite(@params.Clone());
        }
    }
}
