using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using StreamJsonRpc;

namespace DotNetLensMcp;

/// <summary>
/// Runs tool calls on the shared daemon of the loaded solution, so that every front-end of that
/// solution uses one Roslyn workspace.
/// </summary>
/// <remarks>
/// <para>
/// <c>roslyn_load_solution</c> connects to the solution's daemon, starting it if none runs, and
/// that daemon serves every later call. A daemon that was already running is not reloaded: this
/// host attaches to its workspace, which other front-ends may be using. Only a repeat load of the
/// solution this host already uses reloads it. Before any load, calls run in this process and
/// give the same no-solution answers as an in-process server; no daemon starts for them.
/// </para>
/// <para>
/// A daemon failure comes back as the exception an in-process call throws, so the MCP response is
/// the same. If the daemon has gone away before a call, the call starts or finds a new one, waits
/// for its load and runs there. A call that loses its connection while it runs is not run again,
/// because it may already have changed files: it fails with an unknown outcome, and the host
/// reconnects for the next call.
/// </para>
/// <para>
/// Calls must not overlap; the MCP server runs one request at a time.
/// </para>
/// </remarks>
internal sealed class DaemonToolHost : IToolHost
{
    private const string LoadTool = "roslyn_load_solution";

    // The tool arguments that name a file relative to the working directory (ToolCatalog schemas).
    private static readonly string[] WorkingDirectoryPathArguments = ["filePath", "contextFilePath"];

    private static readonly TimeSpan PipeConnectTimeout = TimeSpan.FromSeconds(10);

    // A call that fails on a broken pipe can see the exception before the connection reports closed.
    private static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(5);

    // The daemon contract's serializer settings (DaemonConnection.CreateRpc).
    private static readonly JsonSerializerOptions ContractJsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Func<string, CancellationToken, Task<DaemonLink>> _connect;
    private InProcessToolHost? _inProcess;
    private DaemonLink? _daemon;
    private string? _solutionPath;

    // Whether the current binding comes from the auto-load, which no client asked for. The first
    // explicit load of that solution attaches, and clears it.
    private bool _boundByAutoLoad;

    /// <summary>
    /// Creates a host that connects to, or starts, the daemon of each solution it loads.
    /// </summary>
    public DaemonToolHost()
        : this(async (solutionPath, ct) => DaemonLink.From(await DaemonConnector.ConnectOrStartAsync(solutionPath, null, ct)))
    {
    }

    /// <summary>
    /// Creates a host that gets its daemon connections from <paramref name="connect"/>, which
    /// takes the full solution path.
    /// </summary>
    internal DaemonToolHost(Func<string, CancellationToken, Task<DaemonLink>> connect)
    {
        _connect = connect;
    }

    /// <summary>
    /// Creates a host bound to a daemon that already listens on <paramref name="pipeName"/>. It never
    /// starts a daemon, and every load uses that daemon's own solution: the first one attaches to
    /// it, and a repeat load of the same path reloads it.
    /// </summary>
    internal static DaemonToolHost ForPipe(string pipeName) => new((_, ct) => ConnectToPipeAsync(pipeName, ct));

    private InProcessToolHost InProcess => _inProcess ??= new InProcessToolHost(new RoslynService());

    /// <summary>
    /// Returns what the current daemon reports about itself, or <see langword="null"/> before the
    /// first load.
    /// </summary>
    internal async Task<DaemonInfo?> GetDaemonInfoAsync() =>
        _daemon is { } daemon ? await daemon.Service.GetInfoAsync() : null;

    public async Task<object> CallToolAsync(string name, ToolArguments arguments, CancellationToken ct = default)
    {
        // A load is not canceled: it decides which daemon later calls go to.
        if (name == LoadTool)
            return await LoadAsync(arguments);

        if (_daemon is null)
            return await InProcess.CallToolAsync(name, arguments, ct);

        return await CallDaemonAsync(name, ResolvePathArguments(arguments.ToJsonString(), Environment.CurrentDirectory), ct);
    }

    /// <summary>
    /// Makes each relative file path argument that names a file in <paramref name="workingDirectory"/>
    /// absolute, so that the daemon, which runs in another folder, opens the file an in-process call would.
    /// </summary>
    /// <remarks>
    /// Only <c>filePath</c> and <c>contextFilePath</c> resolve against the working directory. A
    /// relative path that names no file there stays relative: the daemon then tries it against the
    /// solution folder, as an in-process call does, since tool results give paths relative to it.
    /// The other path arguments resolve the same way in every process: <c>filePaths</c> and
    /// <c>projectPath</c> against the solution folder, and a <c>file:</c> scope by suffix.
    /// Absolute paths, empty strings, values that are not strings and paths that are not valid are
    /// left as they are, so the daemon reports them as an in-process call does.
    /// </remarks>
    internal static string? ResolvePathArguments(string? argumentsJson, string workingDirectory)
    {
        if (argumentsJson is null)
            return null;

        JsonObject? arguments;
        try
        {
            arguments = JsonNode.Parse(argumentsJson) as JsonObject;
        }
        catch (JsonException)
        {
            return argumentsJson;
        }

        if (arguments is null)
            return argumentsJson;

        var changed = false;
        foreach (var name in WorkingDirectoryPathArguments)
        {
            if (arguments[name] is not JsonValue value
                || !value.TryGetValue<string>(out var path)
                || path.Length == 0
                || Path.IsPathFullyQualified(path))
            {
                continue;
            }

            try
            {
                var fullPath = Path.GetFullPath(path, workingDirectory);
                if (File.Exists(fullPath))
                {
                    arguments[name] = fullPath;
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return changed ? arguments.ToJsonString() : argumentsJson;
    }

    public void Dispose()
    {
        _daemon?.Dispose();
        _inProcess?.Dispose();
    }

    private async Task<object> LoadAsync(ToolArguments arguments)
    {
        var solutionPath = TryLocateSolution(arguments);
        if (solutionPath is null)
        {
            // Bad arguments or no such solution: the in-process handler gives today's answer, the
            // current daemon stays, and no daemon starts.
            return await InProcess.CallToolAsync(LoadTool, arguments);
        }

        // The auto-load binds the host, but no client asked for it: the first explicit load after
        // it is the session's first deliberate load, so it attaches like a first load does.
        var afterAutoLoad = _boundByAutoLoad && !arguments.IsAutoLoad && IsBoundTo(solutionPath);
        _boundByAutoLoad = false;
        if (afterAutoLoad)
            return ParseResult(await AttachAsync(_daemon!));

        if (!arguments.IsAutoLoad && IsBoundTo(solutionPath))
        {
            // A repeat load of the solution this host already uses: reload it from disk.
            return ParseResult(await InvokeAsync(_daemon!.Service.ReloadAsync));
        }

        var result = ParseResult(await AttachAsync(await ConnectAsync(solutionPath)));
        _boundByAutoLoad = arguments.IsAutoLoad;
        return result;
    }

    /// <summary>
    /// Returns the load result of a daemon this host has just connected to, without reloading a
    /// workspace that is already loaded.
    /// </summary>
    /// <remarks>
    /// A daemon that this connection started is loading the solution for this call, so its initial
    /// load is the answer. A daemon that was already running keeps its workspace, and every other
    /// client keeps its buffers. Only when that daemon's workspace is not loaded, after a failed
    /// load, is the solution loaded again.
    /// </remarks>
    private static async Task<string> AttachAsync(DaemonLink daemon)
    {
        if (daemon.StartedByThisCall)
            return await InvokeAsync(daemon.Service.WaitForInitialLoadAsync);

        try
        {
            var json = await InvokeAsync(daemon.Service.WaitForInitialLoadAsync);

            // The initial load succeeded, but a later reload can have failed.
            if ((await daemon.Service.GetInfoAsync()).State == DaemonLoadState.Loaded)
                return json;
        }
        catch (Exception ex) when (!IsConnectionLoss(ex))
        {
            // The initial load failed; the reload below gives this call its own answer.
        }

        return await InvokeAsync(daemon.Service.ReloadAsync);
    }

    private static bool IsConnectionLoss(Exception ex) =>
        ex is ConnectionLostException or ObjectDisposedException or IOException and not FileNotFoundException;

    // The same normalization as PipeNames.For: a full path, case-insensitive on Windows.
    private bool IsBoundTo(string solutionPath) =>
        _daemon is { Disconnected.IsCompleted: false }
        && string.Equals(
            _solutionPath,
            solutionPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task<DaemonLink> ConnectToPipeAsync(string pipeName, CancellationToken ct)
    {
        var (service, rpc) = await DaemonConnection.ConnectAsync(pipeName, null, PipeConnectTimeout, ct);
        var disconnected = rpc.Completion.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new DaemonLink(service, disconnected, StartedByThisCall: false, rpc);
    }

    private static string? TryLocateSolution(ToolArguments arguments)
    {
        try
        {
            return SolutionLocator.Find(arguments.RequiredString("solutionPath"), null, null);
        }
        catch (Exception ex) when (ex is ToolArgumentException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<object> CallDaemonAsync(string name, string? argumentsJson, CancellationToken ct)
    {
        var daemon = _daemon!;
        if (daemon.Disconnected.IsCompleted)
        {
            // The daemon went away before this call was sent, so the call never ran: run it on a
            // daemon that has loaded the same solution.
            daemon = await ReconnectAsync();
        }

        ToolCallResult? result;
        try
        {
            result = await InvokeAsync(() => daemon.Service.CallToolAsync(name, argumentsJson, ct));
        }
        catch (Exception ex) when (IsConnectionLoss(ex))
        {
            await Task.WhenAny(daemon.Disconnected, Task.Delay(DisconnectGrace));
            if (!daemon.Disconnected.IsCompleted)
                throw;

            // The call may have run, and a tool that writes files may have written them, so it is
            // not run again. The next call goes to the new daemon.
            throw await ConnectionLostDuringCallAsync(name, ex);
        }

        return result.Failure == ToolFailure.None
            ? ParseResult(result.ResultJson!)
            : throw ToException(result.Failure, result.Message);
    }

    /// <summary>
    /// Reconnects after a call that lost its connection, and returns the exception that reports the
    /// unknown outcome of that call.
    /// </summary>
    private async Task<Exception> ConnectionLostDuringCallAsync(string name, Exception lost)
    {
        const string LostMessage = "The connection to the DotNetLens daemon was lost during {0}, so its outcome is unknown. " +
            "Check the state of the solution before you retry.";
        try
        {
            await ReconnectAsync();
        }
        catch (Exception reconnect)
        {
            return new InvalidOperationException(
                string.Format(CultureInfo.InvariantCulture, LostMessage, name) + $" Reconnecting to the daemon failed: {reconnect.Message}",
                reconnect);
        }

        return new InvalidOperationException(string.Format(CultureInfo.InvariantCulture, LostMessage, name), lost);
    }

    private async Task<DaemonLink> ReconnectAsync()
    {
        var daemon = await ConnectAsync(_solutionPath!);

        // A daemon this call started loads the solution at start; one that another front-end
        // started has loaded it already. Either way, its initial load is the current one.
        await InvokeAsync(daemon.Service.WaitForInitialLoadAsync);
        return daemon;
    }

    /// <summary>
    /// Connects to the daemon of <paramref name="solutionPath"/>, which becomes the current one.
    /// </summary>
    private async Task<DaemonLink> ConnectAsync(string solutionPath)
    {
        DaemonLink daemon;
        try
        {
            daemon = await _connect(solutionPath, CancellationToken.None);
        }
        catch (FileNotFoundException ex)
        {
            // The missing file is the daemon itself; as a FileNotFoundException, the response would
            // read as if a file the tool was given did not exist.
            throw new InvalidOperationException(
                $"{ex.Message} Set DOTNET_LENS_IN_PROCESS=1 to run tools in the MCP server process instead.", ex);
        }

        var previous = _daemon;
        _daemon = daemon;
        _solutionPath = solutionPath;
        previous?.Dispose();
        return daemon;
    }

    // The result is the daemon's JSON, which the MCP server serializes again to the same text.
    private static object ParseResult(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static async Task<T> InvokeAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (RemoteInvocationException ex)
        {
            // A failed load carries its ToolCallResult as the error data.
            var failure = ToFailure(ex.ErrorData) ?? ToFailure(ex.DeserializedErrorData);
            throw failure is null ? new DaemonToolException(ex.Message, ex) : ToException(failure.Failure, failure.Message ?? ex.Message);
        }
    }

    private static ToolCallResult? ToFailure(object? errorData)
    {
        var result = errorData switch
        {
            ToolCallResult typed => typed,
            JsonElement { ValueKind: JsonValueKind.Object } element => TryDeserialize(element),
            _ => null,
        };
        return result is { Failure: not ToolFailure.None } ? result : null;
    }

    private static ToolCallResult? TryDeserialize(JsonElement element)
    {
        try
        {
            return element.Deserialize<ToolCallResult>(ContractJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the exception an in-process call would have thrown for <paramref name="failure"/>, so
    /// the MCP server's error handling gives the same response.
    /// </summary>
    private static Exception ToException(ToolFailure failure, string? message) => failure switch
    {
        ToolFailure.FileNotFound => new FileNotFoundException(message),
        ToolFailure.InvalidArguments => new ToolArgumentException(message ?? ""),
        ToolFailure.Timeout => new OperationCanceledException(message),
        _ => new DaemonToolException(message ?? "", null),
    };

    /// <summary>
    /// A tool failure in the daemon that is none of the specific kinds. It carries the original message.
    /// </summary>
    private sealed class DaemonToolException(string message, Exception? innerException) : Exception(message, innerException);
}

/// <summary>
/// An open connection to a daemon, however it was made. Disposing it closes the connection; the
/// daemon keeps running.
/// </summary>
/// <param name="Service">The daemon's calls.</param>
/// <param name="Disconnected">Completes, never faulted, when the connection closes.</param>
/// <param name="StartedByThisCall">Whether the connection attempt started the daemon.</param>
/// <param name="Connection">Closes the connection when disposed.</param>
internal sealed record DaemonLink(IDaemonService Service, Task Disconnected, bool StartedByThisCall, IDisposable Connection) : IDisposable
{
    public static DaemonLink From(DaemonHandle handle) =>
        new(handle.Service, handle.Disconnected, handle.StartedByThisCall, handle);

    public void Dispose() => Connection.Dispose();
}
