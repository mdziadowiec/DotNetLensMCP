using DotNetLensDaemon;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Starts an in-process <see cref="LocalDaemonHost"/> on a unique pipe and connects clients to it.
/// Disposing closes every client, then the host.
/// </summary>
internal sealed class DaemonClientFactory : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly List<StreamJsonRpc.JsonRpc> _clients = [];

    private DaemonClientFactory(LocalDaemonHost host, string pipeName)
    {
        Host = host;
        PipeName = pipeName;
    }

    public LocalDaemonHost Host { get; }

    public string PipeName { get; }

    /// <summary>
    /// Starts a host for <paramref name="solutionPath"/>. Without <paramref name="idleTimeout"/>, the
    /// host never exits on its own during a test.
    /// </summary>
    public static async Task<DaemonClientFactory> StartAsync(string solutionPath, TimeSpan? idleTimeout = null)
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        var host = new LocalDaemonHost(solutionPath, pipeName, idleTimeout ?? TimeSpan.FromMinutes(5));
        await host.StartAsync();
        return new DaemonClientFactory(host, pipeName);
    }

    public async Task<DaemonClient> ConnectAsync(IDaemonEvents? events = null)
    {
        var (service, rpc) = await DaemonConnection.ConnectAsync(PipeName, events, ConnectTimeout);
        _clients.Add(rpc);
        return new DaemonClient(service, rpc);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            client.Dispose();
        await Host.DisposeAsync();
    }
}

/// <summary>
/// One connection to a daemon. Disposing <see cref="Rpc"/> closes the connection.
/// </summary>
internal sealed record DaemonClient(IDaemonService Service, StreamJsonRpc.JsonRpc Rpc);

/// <summary>
/// Counts <c>workspaceChanged</c> and <c>documentsReset</c> notifications and lets a test wait for
/// the next one of each.
/// </summary>
internal sealed class RecordingDaemonEvents : IDaemonEvents
{
    private readonly SemaphoreSlim _changes = new(0);
    private readonly SemaphoreSlim _resets = new(0);

    public void WorkspaceChanged() => _changes.Release();

    public void DocumentsReset() => _resets.Release();

    public Task<bool> WaitForChangeAsync(TimeSpan timeout) => _changes.WaitAsync(timeout);

    public Task<bool> WaitForDocumentsResetAsync(TimeSpan timeout) => _resets.WaitAsync(timeout);
}
