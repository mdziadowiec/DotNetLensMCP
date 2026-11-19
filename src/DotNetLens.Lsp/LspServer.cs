using System.Text.Json;
using System.Text.Json.Serialization;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace DotNetLensLsp;

/// <summary>
/// Options for <see cref="LspServer"/>.
/// </summary>
/// <param name="LogPath">File that receives every message in both directions; <see langword="null"/> disables the log.</param>
public sealed record LspServerOptions(string? LogPath = null);

/// <summary>
/// An LSP server over a pair of byte streams (stdin/stdout in production, a duplex pipe in tests).
/// </summary>
public sealed class LspServer : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly LspServerOptions _options;
    private readonly CancellationTokenSource _disposeCts = new();
    private Task<int>? _run;

    public LspServer(Stream input, Stream output, LspServerOptions options)
    {
        _input = input;
        _output = output;
        _options = options;
    }

    /// <summary>
    /// Serves until the client sends <c>exit</c> or closes the input stream.
    /// </summary>
    /// <returns>0 when <c>shutdown</c> preceded the end of the session; otherwise 1.</returns>
    public Task<int> RunAsync(CancellationToken ct = default) => _run ??= RunCoreAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await _disposeCts.CancelAsync();
        if (_run is not null)
        {
            try
            {
                await _run;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _disposeCts.Dispose();
    }

    private async Task<int> RunCoreAsync(CancellationToken ct)
    {
        using var log = _options.LogPath is { } path ? new MessageLog(path) : null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);

        // StreamJsonRpc talks to one end of an in-memory pipe; the pumps copy whole frames between
        // that pipe and the real streams, so every message is logged exactly once and unbroken.
        var (pumpSide, rpcSide) = FullDuplexStream.CreatePair();
        var handlers = new LspHandlers();
        var formatter = new SystemTextJsonFormatter
        {
            JsonSerializerOptions =
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            },
        };

        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(rpcSide, rpcSide, formatter));
        rpc.AddLocalRpcTarget(handlers);
        handlers.Attach(rpc);
        rpc.StartListening();

        var inbound = CopyFramesAsync(_input, pumpSide, log, fromClient: true, stop.Token);
        var outbound = CopyFramesAsync(pumpSide, _output, log, fromClient: false, stop.Token);
        var stopped = Task.Delay(Timeout.Infinite, stop.Token);

        await Task.WhenAny(handlers.ExitRequested, inbound, rpc.Completion, stopped);

        await stop.CancelAsync();
        rpc.Dispose();
        await pumpSide.DisposeAsync();

        // The inbound read may sit on a stream that ignores cancellation (console stdin), so it is
        // observed but not awaited.
        _ = inbound.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        await Task.WhenAny(outbound, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
        _ = outbound.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);

        return handlers.ShutdownRequested ? 0 : 1;
    }

    private static async Task CopyFramesAsync(Stream from, Stream to, MessageLog? log, bool fromClient, CancellationToken ct)
    {
        while (await FramePump.ReadFrameAsync(from, ct) is { } body)
        {
            log?.Append(fromClient, body);
            await FramePump.WriteFrameAsync(to, body, ct);
        }
    }
}
