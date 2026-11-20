using System.IO.Pipes;
using DotNetLensMcp;

namespace DotNetLensDaemon;

/// <summary>
/// One client connection: a JSON-RPC channel over an accepted pipe, serving
/// <see cref="IDaemonService"/> by forwarding every call to the host.
/// </summary>
/// <remarks>
/// Requests start one at a time, in arrival order, and each one's first act is to enqueue its work
/// on the host's request queue, so the queue order is this connection's arrival order.
/// </remarks>
internal sealed class DaemonSession : IDaemonService, IDisposable
{
    private readonly LocalDaemonHost _host;
    private readonly NamedPipeServerStream _pipe;
    private readonly StreamJsonRpc.JsonRpc _rpc;

    public DaemonSession(LocalDaemonHost host, NamedPipeServerStream pipe, int id)
    {
        _host = host;
        _pipe = pipe;
        Id = id;
        _rpc = DaemonConnection.CreateRpc(pipe);
        _rpc.SynchronizationContext = new Microsoft.VisualStudio.Threading.NonConcurrentSynchronizationContext(sticky: false);
        _rpc.AddLocalRpcTarget<IDaemonService>(this, null);
    }

    /// <summary>
    /// The connection number, for the log.
    /// </summary>
    public int Id { get; }

    /// <summary>
    /// Completes when the client disconnects or the session is disposed.
    /// </summary>
    public Task Completion => _rpc.Completion;

    public void StartListening() => _rpc.StartListening();

    /// <summary>
    /// Sends <c>workspaceChanged</c> without waiting for the client to read it.
    /// </summary>
    public void NotifyWorkspaceChanged() => Notify(DaemonConnection.WorkspaceChangedMethod);

    /// <summary>
    /// Sends <c>documentsReset</c> without waiting for the client to read it.
    /// </summary>
    public void NotifyDocumentsReset() => Notify(DaemonConnection.DocumentsResetMethod);

    private void Notify(string method)
    {
        try
        {
            _ = _rpc.NotifyAsync(method)
                .ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (ObjectDisposedException)
        {
            // The client is already gone; its close handler cleans up.
        }
    }

    public void Dispose()
    {
        _rpc.Dispose();
        _pipe.Dispose();
    }

    public Task<DaemonInfo> GetInfoAsync() => _host.GetInfoAsync();

    public Task<string> WaitForInitialLoadAsync() => _host.WaitForInitialLoadAsync();

    public Task<string> ReloadAsync() => _host.ReloadAsync(this);

    public Task<ToolCallResult> CallToolAsync(string name, string? argumentsJson) =>
        _host.CallToolAsync(this, name, argumentsJson);

    public Task<bool> SetDocumentTextAsync(string filePath, string text) =>
        _host.SetDocumentTextAsync(this, filePath, text);

    public Task<bool> RestoreDocumentFromDiskAsync(string filePath) =>
        _host.RestoreDocumentFromDiskAsync(this, filePath);

    public Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(string filePath) =>
        _host.GetDocumentDiagnosticsAsync(this, filePath);

    public Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(string filePath, int line, int character) =>
        _host.FindDefinitionsAsync(this, filePath, line, character);

    public Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(string filePath, int line, int character, bool includeDeclaration) =>
        _host.FindReferenceRangesAsync(this, filePath, line, character, includeDeclaration);
}
