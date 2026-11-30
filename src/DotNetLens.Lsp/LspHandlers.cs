using System.Text.Json;
using DotNetLensLsp.Protocol;
using DotNetLensMcp;
using StreamJsonRpc;

namespace DotNetLensLsp;

/// <summary>
/// JSON-RPC target for the LSP methods this server handles. Every method that touches documents
/// or the workspace runs on one <see cref="RequestQueue"/>, in arrival order, and reaches the
/// workspace only through the solution's daemon.
/// </summary>
/// <remarks>
/// <para>
/// <c>initialized</c> connects to the daemon, or starts it, and waits for its solution load off the
/// queue. A definition or references request that arrives meanwhile waits for the load, up to
/// <see cref="LspServerOptions.LoadWait"/>, and then fails with "still loading", so an empty result
/// always means that nothing was found. When the daemon reports that another
/// client changed the workspace, the open documents are published again. When it reports that a
/// reload dropped this server's buffers, their text is sent again and then published.
/// </para>
/// <para>
/// When the connection is lost, the server goes back to loading and connects again: through
/// <see cref="DaemonConnector.ConnectOrStartAsync(string, IDaemonEvents?, CancellationToken)"/>, or
/// to the same pipe when <see cref="LspServerOptions.PipeName"/> is set. It then sends the text of
/// every open document again and publishes. If that connection fails, the server serves no solution.
/// </para>
/// </remarks>
internal sealed class LspHandlers
{
    internal const string ServerName = "dotnet-lens-lsp";
    private const string PublishDiagnosticsMethod = "textDocument/publishDiagnostics";

    private static readonly string ServerVersion =
        typeof(LspHandlers).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultLoadWait = TimeSpan.FromSeconds(30);

    // LSP 3.17 RequestFailed: the request was valid, and the message says why it failed.
    private const int RequestFailedErrorCode = -32803;

    private readonly RequestQueue _queue = new();
    private readonly OpenDocuments _documents = new();
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _solutionLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private readonly IDaemonEvents _events;
    private readonly string? _solutionPath;
    private readonly string? _pipeName;
    private readonly TimeSpan _loadWait;
    private JsonRpc? _rpc;

    // Completes when the current connection attempt and load end; replaced, on the queue, when a new one starts.
    private TaskCompletionSource _loadDone = NewLoadDone();
    private string? _rootPath;
    private string? _solution;
    private SolutionState _state;

    // Set on the queue under _gate; Stop clears it under _gate.
    private DaemonLink? _daemon;
    private bool _stopped;

    // The workspace changes the daemon reported, and how many of them had arrived when the last
    // publish pass started. _changesPublished is read and written only on the queue.
    private long _changesReceived;
    private long _changesPublished;

    public LspHandlers(LspServerOptions options)
    {
        _solutionPath = options.SolutionPath;
        _pipeName = options.PipeName;
        _loadWait = options.LoadWait ?? DefaultLoadWait;
        _events = new DaemonEvents(this);
    }

    private enum SolutionState
    {
        NotStarted,
        Loading,
        Loaded,
        None,
    }

    public Task ExitRequested => _exit.Task;

    public bool ShutdownRequested { get; private set; }

    /// <summary>
    /// Completes when the first connection to the daemon and its solution load have finished,
    /// successfully or not, or when the server stops.
    /// </summary>
    public Task SolutionLoaded => _solutionLoaded.Task;

    public void Attach(JsonRpc rpc) => _rpc = rpc;

    /// <summary>
    /// Stops the queue and closes the daemon connection, without waiting for a load in progress.
    /// The daemon keeps running for its other clients.
    /// </summary>
    public void Stop()
    {
        DaemonLink? daemon;
        lock (_gate)
        {
            _stopped = true;
            daemon = _daemon;
            _daemon = null;
        }

        _stopping.Cancel();
        _queue.Complete();
        daemon?.Dispose();
        _solutionLoaded.TrySetResult();
        Volatile.Read(ref _loadDone).TrySetResult();
    }

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(JsonElement @params)
    {
        _rootPath = WorkspaceRootOf(@params);
        return new InitializeResult(
            new ServerCapabilities(
                new TextDocumentSyncOptions(OpenClose: true, Change: 1, Save: new SaveOptions(IncludeText: true)),
                DefinitionProvider: true,
                ReferencesProvider: true),
            new ServerInfo(ServerName, ServerVersion));
    }

    [JsonRpcMethod("initialized", UseSingleObjectParameterDeserialization = true)]
    public Task Initialized(JsonElement @params) => _queue.EnqueueAsync(() =>
    {
        if (_state != SolutionState.NotStarted)
            return Task.CompletedTask;

        // A daemon on an explicit pipe serves its own solution, so there is nothing to discover.
        if (_pipeName is null)
        {
            try
            {
                _solution = SolutionLocator.Find(
                    _solutionPath, Environment.GetEnvironmentVariable("DOTNET_SOLUTION_PATH"), _rootPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{ServerName}] Solution discovery failed: {ex.Message}");
            }

            if (_solution is null)
            {
                Console.Error.WriteLine($"[{ServerName}] No solution found (workspace root: {_rootPath ?? "<none>"}).");
                _state = SolutionState.None;
                _solutionLoaded.TrySetResult();
                return Task.CompletedTask;
            }
        }

        StartConnecting();
        return Task.CompletedTask;
    });

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        ShutdownRequested = true;
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => _exit.TrySetResult();

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpen(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var textDocument = @params.GetProperty("textDocument");
        var uri = textDocument.GetProperty("uri").GetString()!;
        var path = FileUri.ToLocalPath(uri);
        var text = textDocument.GetProperty("text").GetString() ?? string.Empty;

        _documents.Open(uri, path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChange(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out var document))
            return;

        var text = OpenDocuments.ApplyChanges(document.Text, @params.GetProperty("contentChanges"));
        _documents.SetText(path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didSave", UseSingleObjectParameterDeserialization = true)]
    public Task DidSave(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out _))
            return;

        // Claude Code sends didSave without text even when includeText is advertised.
        var text = @params.TryGetProperty("text", out var saved) && saved.ValueKind == JsonValueKind.String
            ? saved.GetString()!
            : await ReadDiskTextAsync(path);
        if (text is null)
            return;

        _documents.SetText(path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task DidClose(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out var document))
            return;

        _documents.Close(path);
        await CallDaemonAsync(daemon => daemon.RestoreDocumentFromDiskAsync(path));

        await PublishAsync(document.Uri, []);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/definition", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspLocation[]> Definition(JsonElement @params, CancellationToken cancellationToken)
    {
        await WaitWhileLoadingAsync(cancellationToken);
        return await _queue.EnqueueAsync(async () =>
        {
            if (_state != SolutionState.Loaded)
                return Array.Empty<LspLocation>();

            var (path, line, character) = PositionOf(@params);
            var ranges = await CallDaemonAsync(daemon => daemon.FindDefinitionsAsync(path, line, character, cancellationToken));
            return (ranges ?? []).Select(ToLocation).ToArray();
        }, cancellationToken);
    }

    [JsonRpcMethod("textDocument/references", UseSingleObjectParameterDeserialization = true)]
    public async Task<LspLocation[]> References(JsonElement @params, CancellationToken cancellationToken)
    {
        await WaitWhileLoadingAsync(cancellationToken);
        return await _queue.EnqueueAsync(async () =>
        {
            if (_state != SolutionState.Loaded)
                return Array.Empty<LspLocation>();

            var (path, line, character) = PositionOf(@params);
            var includeDeclaration = @params.TryGetProperty("context", out var context)
                && context.TryGetProperty("includeDeclaration", out var flag)
                && flag.ValueKind == JsonValueKind.True;
            var ranges = await CallDaemonAsync(daemon => daemon.FindReferenceRangesAsync(path, line, character, includeDeclaration, cancellationToken));
            return (ranges ?? []).Select(ToLocation).ToArray();
        }, cancellationToken);
    }

    /// <summary>
    /// Waits, up to <see cref="LspServerOptions.LoadWait"/>, while a connection attempt and solution load are in progress.
    /// </summary>
    /// <remarks>
    /// Runs before the request enqueues its work: the step that ends a load runs on the queue, so
    /// waiting on the queue would block it. The request then enqueues after that step.
    /// </remarks>
    /// <exception cref="LocalRpcException">The load is still running after the wait; the client sees RequestFailed.</exception>
    private async Task WaitWhileLoadingAsync(CancellationToken ct)
    {
        if (_state != SolutionState.Loading)
            return;

        try
        {
            await Volatile.Read(ref _loadDone).Task.WaitAsync(_loadWait, ct);
        }
        catch (TimeoutException)
        {
            throw new LocalRpcException(
                $"{ServerName} is still loading {_solution ?? "the solution"}. Try again when the load has finished.")
            {
                ErrorCode = RequestFailedErrorCode,
            };
        }
    }

    private static TaskCompletionSource NewLoadDone() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // On the queue. The connection and the load run off the queue, so the queue keeps taking
    // document changes meanwhile; definition and references wait for the load in WaitWhileLoadingAsync.
    private void StartConnecting()
    {
        Volatile.Write(ref _loadDone, NewLoadDone());
        _state = SolutionState.Loading;
        _ = Task.Run(ConnectInBackgroundAsync);
    }

    private async Task ConnectInBackgroundAsync()
    {
        var ct = _stopping.Token;
        DaemonLink? daemon = null;
        var adopted = false;
        try
        {
            var loaded = false;
            try
            {
                Console.Error.WriteLine($"[{ServerName}] Connecting to the daemon of {_solution ?? $"pipe {_pipeName}"}");
                daemon = await ConnectAsync(ct);
                await daemon.Service.WaitForInitialLoadAsync().WaitAsync(ct);

                // A load can fail without throwing; the daemon's state says how it ended.
                loaded = (await daemon.Service.GetInfoAsync().WaitAsync(ct)).State == DaemonLoadState.Loaded;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{ServerName}] Daemon connection or solution load failed: {ex.Message}");
            }

            // Back on the queue: switch state, send the text of every open document, then publish
            // their diagnostics. The queue rejects the step once the server is stopping.
            await _queue.EnqueueAsync(async () =>
            {
                adopted = loaded && Adopt(daemon!);
                if (_stopped)
                    return;

                _state = adopted ? SolutionState.Loaded : SolutionState.None;
                if (!adopted)
                    Console.Error.WriteLine($"[{ServerName}] No solution is loaded.");

                foreach (var document in _documents.All.ToList())
                    await ApplyTextAsync(document.Path, document.Text);
                await PublishOpenDocumentsAsync();
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{ServerName}] Post-load step skipped: {ex.Message}");
        }
        finally
        {
            if (!adopted)
                daemon?.Dispose();
            _solutionLoaded.TrySetResult();

            // After the post-load step has run on the queue, so waiting requests enqueue behind it.
            Volatile.Read(ref _loadDone).TrySetResult();
        }
    }

    private async Task<DaemonLink> ConnectAsync(CancellationToken ct)
    {
        if (_pipeName is not null)
        {
            var (service, rpc) = await DaemonConnection.ConnectAsync(_pipeName, _events, PipeConnectTimeout, ct);
            var disconnected = rpc.Completion.ContinueWith(
                static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new DaemonLink(service, disconnected, rpc);
        }

        var handle = await DaemonConnector.ConnectOrStartAsync(_solution!, _events, ct);
        return new DaemonLink(handle.Service, handle.Disconnected, handle);
    }

    // On the queue. Returns false once the server is stopping; the caller then disposes the link.
    private bool Adopt(DaemonLink daemon)
    {
        lock (_gate)
        {
            if (_stopped)
                return false;

            _daemon = daemon;
        }

        _ = daemon.Disconnected.ContinueWith(_ => OnDisconnected(daemon), TaskScheduler.Default);
        return true;
    }

    private void OnDisconnected(DaemonLink daemon) =>
        Observe(_queue.EnqueueAsync(() =>
        {
            lock (_gate)
            {
                // Stop closes the connection itself.
                if (_stopped || !ReferenceEquals(_daemon, daemon))
                    return Task.CompletedTask;

                _daemon = null;
            }

            daemon.Dispose();
            Console.Error.WriteLine($"[{ServerName}] Lost the daemon connection; connecting again.");
            StartConnecting();
            return Task.CompletedTask;
        }));

    // Another client changed the workspace, or a tool replaced the solution. The daemon does not
    // report the changes this server makes itself.
    private void OnWorkspaceChanged()
    {
        var change = Interlocked.Increment(ref _changesReceived);

        // A publish pass that started after this notification arrived already shows the change.
        Observe(_queue.EnqueueAsync(() => change <= _changesPublished ? Task.CompletedTask : PublishOpenDocumentsAsync()));
    }

    // A reload dropped this server's buffers: send the open documents again, then publish. Only this
    // notification resends text; workspaceChanged only republishes, so two editors never answer
    // each other's edits.
    private void OnDocumentsReset() =>
        Observe(_queue.EnqueueAsync(async () =>
        {
            foreach (var document in _documents.All.ToList())
                await ApplyTextAsync(document.Path, document.Text);
            await PublishOpenDocumentsAsync();
        }));

    /// <summary>
    /// Runs one daemon call while a solution is loaded.
    /// </summary>
    /// <returns>The result, or <see langword="default"/> when no solution is loaded or the connection is lost.</returns>
    private async Task<T?> CallDaemonAsync<T>(Func<IDaemonService, Task<T>> call)
    {
        if (_state != SolutionState.Loaded || _daemon is not { } daemon)
            return default;

        try
        {
            return await call(daemon.Service);
        }
        catch (Exception ex) when (ex is ConnectionLostException or ObjectDisposedException or IOException)
        {
            // The reconnect that follows sends the open documents again and publishes.
            return default;
        }
    }

    private Task ApplyTextAsync(string path, string text) =>
        CallDaemonAsync(daemon => daemon.SetDocumentTextAsync(path, text));

    // During the load nothing is published: an early empty list would only be replaced moments
    // later, and the post-load pass publishes every open document.
    private async Task PublishOpenDocumentsAsync()
    {
        if (_state is SolutionState.NotStarted or SolutionState.Loading)
            return;

        _changesPublished = Interlocked.Read(ref _changesReceived);
        foreach (var document in _documents.All.ToList())
        {
            IReadOnlyList<LspDiagnostic> diagnostics = [];
            if (_state == SolutionState.Loaded)
            {
                // A lost connection ends the pass; the reconnect publishes again.
                if (await CallDaemonAsync(daemon => daemon.GetDocumentDiagnosticsAsync(document.Path)) is not { } found)
                    return;

                diagnostics = found.Select(ToLspDiagnostic).ToList();
            }

            await PublishAsync(document.Uri, diagnostics);
        }
    }

    private Task PublishAsync(string uri, IReadOnlyList<LspDiagnostic> diagnostics) =>
        _rpc!.NotifyWithParameterObjectAsync(PublishDiagnosticsMethod, new PublishDiagnosticsParams(uri, diagnostics));

    private static void Observe(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);

    private static async Task<string?> ReadDiskTextAsync(string path) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path) : null;

    private static string PathOf(JsonElement @params) =>
        FileUri.ToLocalPath(@params.GetProperty("textDocument").GetProperty("uri").GetString()!);

    private static (string Path, int Line, int Character) PositionOf(JsonElement @params)
    {
        var position = @params.GetProperty("position");
        return (PathOf(@params), position.GetProperty("line").GetInt32(), position.GetProperty("character").GetInt32());
    }

    private static string? WorkspaceRootOf(JsonElement @params)
    {
        string? uri = null;
        if (@params.TryGetProperty("rootUri", out var rootUri) && rootUri.ValueKind == JsonValueKind.String)
            uri = rootUri.GetString();
        else if (@params.TryGetProperty("workspaceFolders", out var folders)
            && folders.ValueKind == JsonValueKind.Array
            && folders.GetArrayLength() > 0)
            uri = folders[0].GetProperty("uri").GetString();

        try
        {
            return uri is null ? null : FileUri.ToLocalPath(uri);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static LspLocation ToLocation(EditorRange range) =>
        new(FileUri.FromLocalPath(range.FilePath), ToLspRange(range));

    private static LspRange ToLspRange(EditorRange range) =>
        new(new LspPosition(range.StartLine, range.StartCharacter), new LspPosition(range.EndLine, range.EndCharacter));

    private static LspDiagnostic ToLspDiagnostic(EditorDiagnostic diagnostic) =>
        new(
            ToLspRange(diagnostic.Range),
            diagnostic.Level switch
            {
                EditorDiagnosticLevel.Error => 1,
                EditorDiagnosticLevel.Warning => 2,
                _ => 3,
            },
            ServerName,
            diagnostic.Message,
            diagnostic.Code);

    private sealed class DaemonEvents(LspHandlers owner) : IDaemonEvents
    {
        public void WorkspaceChanged() => owner.OnWorkspaceChanged();

        public void DocumentsReset() => owner.OnDocumentsReset();
    }

    /// <summary>
    /// An open daemon connection. Disposing it closes the connection; the daemon keeps running.
    /// </summary>
    private sealed record DaemonLink(IDaemonService Service, Task Disconnected, IDisposable Connection) : IDisposable
    {
        public void Dispose() => Connection.Dispose();
    }
}
