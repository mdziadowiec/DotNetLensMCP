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

        // A client that disconnects gives up its calls, so they leave the queue instead of holding it.
        _rpc.CancelLocallyInvokedMethodsWhenConnectionIsClosed = true;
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

    public Task<ToolCallResult> CallToolAsync(string name, string? argumentsJson, CancellationToken cancellationToken = default) =>
        _host.CallToolAsync(this, name, argumentsJson, cancellationToken);

    public Task<bool> SetDocumentTextAsync(string filePath, string text) =>
        _host.SetDocumentTextAsync(this, filePath, text);

    public Task<bool> RestoreDocumentFromDiskAsync(string filePath) =>
        _host.RestoreDocumentFromDiskAsync(this, filePath);

    public Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(string filePath, CancellationToken cancellationToken = default) =>
        _host.GetDocumentDiagnosticsAsync(this, filePath, cancellationToken);

    public Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(
        string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.FindDefinitionsAsync(this, filePath, line, character, cancellationToken);

    public Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(
        string filePath, int line, int character, bool includeDeclaration, CancellationToken cancellationToken = default) =>
        _host.FindReferenceRangesAsync(this, filePath, line, character, includeDeclaration, cancellationToken);

    public Task<EditorHover?> GetHoverAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.GetHoverAsync(filePath, line, character, cancellationToken), null, cancellationToken);

    public Task<IReadOnlyList<EditorSymbol>> GetDocumentSymbolsAsync(string filePath, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.GetDocumentSymbolsAsync(filePath, cancellationToken), [], cancellationToken);

    public Task<IReadOnlyList<EditorSymbolLocation>> FindWorkspaceSymbolsAsync(string query, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.FindWorkspaceSymbolsAsync(query, cancellationToken), [], cancellationToken);

    public Task<IReadOnlyList<EditorRange>> FindImplementationRangesAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.FindImplementationRangesAsync(filePath, line, character, cancellationToken), [], cancellationToken);

    public Task<IReadOnlyList<EditorCallHierarchyItem>> PrepareCallHierarchyAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.PrepareCallHierarchyAsync(filePath, line, character, cancellationToken), [], cancellationToken);

    public Task<IReadOnlyList<EditorCall>> GetIncomingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.GetIncomingCallSitesAsync(filePath, line, character, cancellationToken), [], cancellationToken);

    public Task<IReadOnlyList<EditorCall>> GetOutgoingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default) =>
        _host.RunEditorReadAsync(this, s => s.GetOutgoingCallSitesAsync(filePath, line, character, cancellationToken), [], cancellationToken);
}
