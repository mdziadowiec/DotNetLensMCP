using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetLensMcp;
using StreamJsonRpc;

namespace DotNetLensDaemon;

/// <summary>
/// Hosts one Roslyn workspace for one solution and serves it to any number of clients over a
/// named pipe.
/// </summary>
/// <remarks>
/// Every operation that touches the workspace, from every connection, runs on one FIFO
/// <see cref="RequestQueue"/>. After each one, when the solution snapshot changed, every client is
/// told, except the one whose call made the change: it already knows. The host does not register
/// MSBuild; its process must do that first.
/// </remarks>
public sealed class LocalDaemonHost : IAsyncDisposable
{
    private const string LoadTool = "roslyn_load_solution";

    // Identical to the MCP server's options, so a tool result serializes to the same bytes.
    private static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly string _solutionPath;
    private readonly string _pipeName;
    private readonly TimeSpan _idleTimeout;
    private readonly RoslynService _service = new();
    private readonly McpToolCallHandler _tools;
    private readonly RequestQueue _queue = new();
    private readonly OverlayTracker _overlays = new();
    private readonly DaemonLog _log;
    private readonly Lock _gate = new();
    private readonly List<DaemonSession> _sessions = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ToolCallResult>? _initialLoad;
    private Task? _acceptLoop;
    private CancellationTokenSource? _idleCts;
    private volatile DaemonLoadState _state = DaemonLoadState.Loading;
    private int _lastSessionId;
    private bool _stopped;

    /// <summary>
    /// Creates a host. Nothing starts until <see cref="StartAsync"/>.
    /// </summary>
    /// <param name="solutionPath">The solution to load.</param>
    /// <param name="pipeName">The pipe to listen on.</param>
    /// <param name="idleTimeout">How long the host waits with no connected client before it exits.</param>
    public LocalDaemonHost(string solutionPath, string pipeName, TimeSpan idleTimeout)
    {
        _solutionPath = Path.GetFullPath(solutionPath);
        _pipeName = pipeName;
        _idleTimeout = idleTimeout;
        _tools = new McpToolCallHandler(_service);
        _log = new DaemonLog(pipeName);
    }

    /// <summary>
    /// Completes when the host has stopped, after an idle exit or <see cref="DisposeAsync"/>.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <summary>
    /// Waits for a client on a listener. A test seam: the default waits on the pipe.
    /// </summary>
    internal Func<NamedPipeServerStream, CancellationToken, Task> WaitForConnection { get; init; } =
        static (listener, ct) => listener.WaitForConnectionAsync(ct);

    /// <summary>
    /// Paces the listener after failed waits for a client. A test seam.
    /// </summary>
    internal AcceptBackoff AcceptBackoff { get; init; } = AcceptBackoff.CreateDefault();

    /// <summary>
    /// Gets the number of open client connections.
    /// </summary>
    public int ConnectedClients
    {
        get
        {
            lock (_gate)
                return _sessions.Count;
        }
    }

    /// <summary>
    /// Starts listening on the pipe, then starts the solution load in the background.
    /// </summary>
    /// <remarks>
    /// The pipe accepts connections as soon as this returns. The idle timer starts too, so a host
    /// that no client ever connects to still exits.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The host was already started.</exception>
    public Task StartAsync()
    {
        if (_initialLoad is not null)
            throw new InvalidOperationException("The daemon host is already started.");

        _log.Write($"Starting: solution {_solutionPath}, pipe {_pipeName}, idle timeout {_idleTimeout}");

        // The load and idle timer exist before the first listener: a client already waiting can be
        // accepted, and send requests, before AcceptLoopAsync returns.
        _initialLoad = RunOnQueueAsync(LoadAsync);
        lock (_gate)
            ArmIdleTimer();
        _acceptLoop = AcceptLoopAsync(CreateListener(), _stopping.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops listening, closes every connection and completes <see cref="Completion"/>.
    /// </summary>
    /// <remarks>
    /// Never waits for a load in progress, which can take minutes: the workspace is disposed once
    /// the work already queued has finished.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        await StopAsync("disposed");
        await _completion.Task;
        _stopping.Dispose();
    }

    internal Task<DaemonInfo> GetInfoAsync() =>
        Task.FromResult(new DaemonInfo(
            PipeNames.ContractVersion, PipeNames.ServerVersion, _solutionPath, Environment.ProcessId, _state));

    internal async Task<string> WaitForInitialLoadAsync()
    {
        var load = _initialLoad ?? throw new InvalidOperationException("The daemon host is not started.");
        return ToLoadResponse(await load);
    }

    internal Task<string> ReloadAsync(DaemonSession origin) =>
        RunOnQueueAsync(async () => ToLoadResponse(await ReloadOnQueueAsync()), origin);

    internal Task<ToolCallResult> CallToolAsync(DaemonSession origin, string name, string? argumentsJson, CancellationToken ct)
    {
        if (name != LoadTool)
            return RunOnQueueAsync(() => InvokeToolAsync(name, argumentsJson, ct), origin, ct);

        // One daemon serves one solution. Loading it again is a reload through LoadAsync, which also
        // clears the overlays and updates the state; loading another would repoint every client.
        var refusal = RefuseOtherSolution(argumentsJson);
        return refusal is null ? RunOnQueueAsync(ReloadOnQueueAsync, origin) : Task.FromResult(refusal);
    }

    internal Task<bool> SetDocumentTextAsync(DaemonSession session, string filePath, string text)
    {
        if (_state != DaemonLoadState.Loaded)
            return Task.FromResult(false);

        return RunOnQueueAsync(async () =>
        {
            var applied = await _service.SetDocumentTextAsync(filePath, text);
            if (applied)
                _overlays.Add(session, filePath);
            return applied;
        }, session);
    }

    internal Task<bool> RestoreDocumentFromDiskAsync(DaemonSession origin, string filePath) =>
        _state == DaemonLoadState.Loaded ? RunOnQueueAsync(() => RestoreFromDiskAsync(filePath), origin) : Task.FromResult(false);

    internal Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(DaemonSession origin, string filePath, CancellationToken ct) =>
        _state == DaemonLoadState.Loaded
            ? RunOnQueueAsync(() => _service.GetDocumentDiagnosticsAsync(filePath, ct), origin, ct)
            : Task.FromResult<IReadOnlyList<EditorDiagnostic>>([]);

    internal Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(
        DaemonSession origin, string filePath, int line, int character, CancellationToken ct) =>
        _state == DaemonLoadState.Loaded
            ? RunOnQueueAsync(() => _service.FindDefinitionsAsync(filePath, line, character, ct), origin, ct)
            : Task.FromResult<IReadOnlyList<EditorRange>>([]);

    internal Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(
        DaemonSession origin, string filePath, int line, int character, bool includeDeclaration, CancellationToken ct) =>
        _state == DaemonLoadState.Loaded
            ? RunOnQueueAsync(() => _service.FindReferenceRangesAsync(filePath, line, character, includeDeclaration, ct), origin, ct)
            : Task.FromResult<IReadOnlyList<EditorRange>>([]);

    /// <summary>
    /// Runs one editor read on the queue while the solution is loaded; otherwise returns <paramref name="whenNotLoaded"/>.
    /// </summary>
    internal Task<T> RunEditorReadAsync<T>(DaemonSession origin, Func<RoslynService, Task<T>> read, T whenNotLoaded, CancellationToken ct) =>
        _state == DaemonLoadState.Loaded
            ? RunOnQueueAsync(() => read(_service), origin, ct)
            : Task.FromResult(whenNotLoaded);

    // A failed load reaches the client as a RemoteInvocationException with the original message;
    // its ErrorData is the ToolCallResult, so the front-end can rethrow the matching exception type.
    private static string ToLoadResponse(ToolCallResult result) =>
        result.Failure == ToolFailure.None
            ? result.ResultJson!
            : throw new LocalRpcException(result.Message) { ErrorCode = DaemonConnection.ToolFailureErrorCode, ErrorData = result };

    private static JsonObject? ParseArguments(string? argumentsJson)
    {
        if (argumentsJson is null)
            return null;

        try
        {
            return JsonNode.Parse(argumentsJson)?.AsObject();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw ToolArgumentException.Invalid("arguments", typeof(JsonObject), ex);
        }
    }

    private ToolCallResult? RefuseOtherSolution(string? argumentsJson)
    {
        string requested;
        try
        {
            requested = new ToolArguments(ParseArguments(argumentsJson)).RequiredString("solutionPath");
        }
        catch (ToolArgumentException ex)
        {
            return new ToolCallResult(null, ToolFailure.InvalidArguments, ex.Message);
        }

        return IsOwnSolution(requested)
            ? null
            : new ToolCallResult(
                null,
                ToolFailure.InvalidArguments,
                $"Invalid params: this daemon serves {_solutionPath} and cannot load {requested}. Use the daemon of that solution instead.");
    }

    // The same normalization as PipeNames.For: a full path, case-insensitive on Windows.
    private bool IsOwnSolution(string path)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(path), _solutionPath, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private NamedPipeServerStream CreateListener() =>
        new(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptLoopAsync(NamedPipeServerStream listener, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try
                {
                    await WaitForConnection(listener, ct);
                }
                catch (IOException ex)
                {
                    // A client that opened this instance and closed it before the wait began
                    // (a killed client, a probe) breaks only this instance. Failures in a row wait
                    // longer each time, and too many stop the daemon.
                    await listener.DisposeAsync();
                    _log.Write($"Discarded a connection that closed before it was accepted: {ex.Message}");
                    var delay = AcceptBackoff.Failed()
                        ?? throw new IOException("Waiting for a client failed too many times in a row.", ex);

                    // The new instance keeps the pipe name in place during the wait, so a front-end
                    // that connects meanwhile does not start a second daemon.
                    listener = CreateListener();
                    try
                    {
                        await Task.Delay(delay, ct);
                    }
                    catch
                    {
                        await listener.DisposeAsync();
                        throw;
                    }

                    continue;
                }
                catch
                {
                    await listener.DisposeAsync();
                    throw;
                }

                AcceptBackoff.Succeeded();
                var accepted = listener;
                try
                {
                    listener = CreateListener();
                }
                catch
                {
                    await accepted.DisposeAsync();
                    throw;
                }

                Accept(accepted);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Write($"Listener failed, stopping: {ex}");
            _ = StopAsync("listener failed");
        }
    }

    private void Accept(NamedPipeServerStream pipe)
    {
        DaemonSession session;
        int connected;
        lock (_gate)
        {
            if (_stopped)
            {
                pipe.Dispose();
                return;
            }

            session = new DaemonSession(this, pipe, ++_lastSessionId);
            _sessions.Add(session);
            connected = _sessions.Count;
            CancelIdleTimer();
        }

        _log.Write($"Client {session.Id} connected ({connected} connected)");
        _ = session.Completion.ContinueWith(
            t =>
            {
                _ = t.Exception;
                OnSessionClosed(session);
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        session.StartListening();
    }

    private void OnSessionClosed(DaemonSession session)
    {
        int connected;
        lock (_gate)
        {
            // A session missing from the list was closed by StopAsync, which handles it.
            if (!_sessions.Remove(session))
                return;

            connected = _sessions.Count;
            if (connected == 0)
                ArmIdleTimer();
        }

        session.Dispose();
        _log.Write($"Client {session.Id} disconnected ({connected} connected)");
        _ = RunOnQueueAsync(() => ReleaseOverlaysAsync(session))
            .ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
    }

    // Caller holds _gate.
    private void ArmIdleTimer()
    {
        CancelIdleTimer();
        var idle = _idleCts = new CancellationTokenSource();
        _ = Task.Delay(_idleTimeout, idle.Token).ContinueWith(
            _ => OnIdle(idle),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    // Caller holds _gate.
    private void CancelIdleTimer()
    {
        _idleCts?.Cancel();
        _idleCts?.Dispose();
        _idleCts = null;
    }

    private void OnIdle(CancellationTokenSource idle)
    {
        lock (_gate)
        {
            // Cancellation happens under the same lock, so a connect that won the race is seen here.
            if (idle.IsCancellationRequested || _sessions.Count > 0 || _stopped)
                return;
        }

        _ = StopAsync($"idle for {_idleTimeout} with no clients");
    }

    private async Task StopAsync(string reason)
    {
        List<DaemonSession> sessions;
        lock (_gate)
        {
            if (_stopped)
                return;

            _stopped = true;
            sessions = [.. _sessions];
            _sessions.Clear();
            CancelIdleTimer();
        }

        _log.Write($"Stopping: {reason}");
        await _stopping.CancelAsync();
        if (_acceptLoop is not null)
            await _acceptLoop;

        foreach (var session in sessions)
            session.Dispose();

        // Queued after everything already accepted, including a load in progress.
        _ = _queue.EnqueueAsync(() =>
        {
            try
            {
                _service.Dispose();
            }
            catch (Exception ex)
            {
                _log.Write($"Workspace disposal failed: {ex.Message}");
            }

            return Task.CompletedTask;
        });
        _queue.Complete();

        _log.Write("Stopped");
        _completion.TrySetResult();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the queue, then tells every client except
    /// <paramref name="origin"/> if it replaced the solution snapshot.
    /// </summary>
    /// <remarks>
    /// The client that made the change gets its answer instead. Told too, it could not match the
    /// notification to its own call, because the two can arrive in either order.
    /// <paramref name="ct"/> skips work that has not started and becomes the service's
    /// <see cref="RoslynService.CallCancellation"/> while the work runs.
    /// </remarks>
    private Task<T> RunOnQueueAsync<T>(Func<Task<T>> work, DaemonSession? origin = null, CancellationToken ct = default) => _queue.EnqueueAsync(async () =>
    {
        // Set here, on the queue's flow: a value set before EnqueueAsync would not reach the work.
        _service.CallCancellation = ct;
        var before = _service.CurrentSolution;
        try
        {
            return await work();
        }
        finally
        {
            if (!ReferenceEquals(before, _service.CurrentSolution))
                BroadcastWorkspaceChanged(origin);
        }
    }, ct);

    private void BroadcastWorkspaceChanged(DaemonSession? origin)
    {
        List<DaemonSession> sessions;
        lock (_gate)
            sessions = [.. _sessions];

        foreach (var session in sessions)
        {
            if (!ReferenceEquals(session, origin))
                session.NotifyWorkspaceChanged();
        }
    }

    // A reload drops every client's buffers (LoadAsync clears the overlays), so every client,
    // including the one that asked, is told to send its open documents again. The buffers are not
    // re-applied here: a reload means the disk text, and each editor sends its own buffers.
    private async Task<ToolCallResult> ReloadOnQueueAsync()
    {
        var result = await LoadAsync();
        BroadcastDocumentsReset();
        return result;
    }

    private void BroadcastDocumentsReset()
    {
        List<DaemonSession> sessions;
        lock (_gate)
            sessions = [.. _sessions];

        foreach (var session in sessions)
            session.NotifyDocumentsReset();
    }

    private async Task<ToolCallResult> LoadAsync()
    {
        _log.Write($"Loading {_solutionPath}");
        var started = Stopwatch.GetTimestamp();
        var arguments = new JsonObject { ["solutionPath"] = _solutionPath };
        var result = await InvokeToolAsync(LoadTool, arguments.ToJsonString());

        // The workspace now holds the disk text, so no connection's overlay survives.
        _overlays.Clear();
        _state = _service.IsSolutionLoaded ? DaemonLoadState.Loaded : DaemonLoadState.Failed;

        var outcome = result.Failure == ToolFailure.None ? result.ResultJson : $"{result.Failure}: {result.Message}";
        _log.Write(FormattableString.Invariant($"Load finished: {_state} in {Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s: {outcome}"));
        return result;
    }

    private async Task<ToolCallResult> InvokeToolAsync(string name, string? argumentsJson, CancellationToken ct = default)
    {
        try
        {
            var arguments = new ToolArguments(ParseArguments(argumentsJson));
            var result = await _tools.HandleAsync(name, arguments);
            return new ToolCallResult(JsonSerializer.Serialize(result, ToolJsonOptions));
        }
        catch (FileNotFoundException ex)
        {
            return new ToolCallResult(null, ToolFailure.FileNotFound, ex.Message);
        }
        catch (ToolArgumentException ex)
        {
            return new ToolCallResult(null, ToolFailure.InvalidArguments, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client gave up; the queue reports the call as canceled, not as timed out.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            return new ToolCallResult(null, ToolFailure.Timeout, ex.Message);
        }
        catch (Exception ex)
        {
            _log.Write($"Tool {name} failed: {ex}");
            return new ToolCallResult(null, ToolFailure.Other, ex.Message);
        }
    }

    private async Task<bool> RestoreFromDiskAsync(string filePath)
    {
        _overlays.Remove(filePath);
        if (!File.Exists(filePath))
            return false;

        var text = await File.ReadAllTextAsync(filePath);
        return await _service.SetDocumentTextAsync(filePath, text);
    }

    private async Task<bool> ReleaseOverlaysAsync(DaemonSession session)
    {
        var paths = _overlays.Release(session);
        foreach (var path in paths)
            await RestoreFromDiskAsync(path);

        if (paths.Count > 0)
            _log.Write($"Client {session.Id}: restored {paths.Count} document(s) from disk");
        return true;
    }
}
