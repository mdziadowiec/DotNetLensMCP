using System.IO.Pipes;
using System.Text.Json;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace DotNetLensMcp;

/// <summary>
/// Opens a client connection to a running daemon, and builds the JSON-RPC channel that both ends
/// of the pipe use.
/// </summary>
public static class DaemonConnection
{
    /// <summary>
    /// The JSON-RPC notification that carries <see cref="IDaemonEvents.WorkspaceChanged"/>.
    /// </summary>
    public const string WorkspaceChangedMethod = "workspaceChanged";

    /// <summary>
    /// The JSON-RPC notification that carries <see cref="IDaemonEvents.DocumentsReset"/>.
    /// </summary>
    public const string DocumentsResetMethod = "documentsReset";

    /// <summary>
    /// The JSON-RPC error code of a failed solution load. Its error data is the
    /// <see cref="ToolCallResult"/>, which a client reads from
    /// <see cref="RemoteInvocationException.ErrorData"/>.
    /// </summary>
    /// <remarks>Outside the -32768 to -32000 range that JSON-RPC and StreamJsonRpc reserve.</remarks>
    public const int ToolFailureErrorCode = -31900;

    /// <summary>
    /// Connects to the daemon listening on <paramref name="pipeName"/>.
    /// </summary>
    /// <param name="pipeName">The pipe name, as <see cref="PipeNames.For(string)"/> builds it.</param>
    /// <param name="events">Receives the daemon's notifications, or <see langword="null"/> to ignore them.</param>
    /// <param name="timeout">How long to wait for the daemon to accept the connection.</param>
    /// <param name="ct">Cancels the connection attempt.</param>
    /// <returns>
    /// The daemon proxy and the channel behind it. Dispose the channel to close the connection;
    /// <see cref="JsonRpc.Completion"/> completes when the daemon goes away.
    /// </returns>
    /// <exception cref="TimeoutException">No daemon accepted the connection within <paramref name="timeout"/>.</exception>
    public static async Task<(IDaemonService Service, JsonRpc Rpc)> ConnectAsync(
        string pipeName, IDaemonEvents? events, TimeSpan timeout, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout, ct);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        var rpc = CreateRpc(pipe);
        if (events is not null)
        {
            rpc.AddLocalRpcMethod(WorkspaceChangedMethod, new Action(events.WorkspaceChanged));
            rpc.AddLocalRpcMethod(DocumentsResetMethod, new Action(events.DocumentsReset));
        }
        // The dynamic proxy is enough here; JsonRpcContractAttribute would switch to source-generated
        // proxies, which need interceptors enabled in every consuming project.
#pragma warning disable StreamJsonRpc0003
        var service = rpc.Attach<IDaemonService>();
#pragma warning restore StreamJsonRpc0003
        rpc.StartListening();
        return (service, rpc);
    }

    /// <summary>
    /// Builds an unstarted JSON-RPC channel over <paramref name="stream"/> with the framing and
    /// serializer settings the daemon contract uses. Disposing the channel disposes the stream.
    /// </summary>
    public static JsonRpc CreateRpc(Stream stream)
    {
        var formatter = new SystemTextJsonFormatter
        {
            JsonSerializerOptions = { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
        };
        return new DaemonJsonRpc(new HeaderDelimitedMessageHandler(stream, stream, formatter));
    }

    // Without this, the error data of every remote error is read as CommonErrorData, which drops
    // the failure kind.
    private sealed class DaemonJsonRpc(IJsonRpcMessageHandler messageHandler) : JsonRpc(messageHandler)
    {
        protected override Type? GetErrorDetailsDataType(JsonRpcError error) =>
            error.Error?.Code == (JsonRpcErrorCode)ToolFailureErrorCode
                ? typeof(ToolCallResult)
                : base.GetErrorDetailsDataType(error);
    }
}
