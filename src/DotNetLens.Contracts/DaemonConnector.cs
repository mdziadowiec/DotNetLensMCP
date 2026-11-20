using System.Diagnostics;
using StreamJsonRpc;

namespace DotNetLensMcp;

/// <summary>
/// Connects a front-end to the daemon of a solution, and starts that daemon when none is running.
/// </summary>
public static class DaemonConnector
{
    // One start, plus relaunches while a daemon at idle exit still holds the mutex.
    private const int MaxStarts = 3;

    private static readonly TimeSpan FirstConnectTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryConnectTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    // GetInfoAsync never waits for the request queue, so a live daemon answers it at once.
    private static readonly TimeSpan InfoTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Connects to the daemon of <paramref name="solutionPath"/>, starting one if nobody answers.
    /// </summary>
    /// <remarks>
    /// A started daemon runs <c>DotNetLensDaemon.dll</c> from <c>DOTNET_LENS_DAEMON_PATH</c> (the
    /// assembly or its folder) when that is set, otherwise from <see cref="AppContext.BaseDirectory"/>.
    /// It is detached, so it outlives the caller. When several callers race to start the same
    /// daemon, one process survives and every caller ends up connected to it.
    /// </remarks>
    /// <param name="solutionPath">The solution the daemon serves.</param>
    /// <param name="events">Receives the daemon's notifications, or <see langword="null"/> to ignore them.</param>
    /// <param name="ct">Cancels the attempt.</param>
    /// <returns>The open connection.</returns>
    /// <exception cref="TimeoutException">No daemon answered within 60 seconds of the start. The message names the daemon log.</exception>
    /// <exception cref="FileNotFoundException">The daemon assembly was not found.</exception>
    /// <exception cref="InvalidOperationException">
    /// The started daemon exited with a nonzero code before it answered (the message names the exit
    /// code and the daemon log), or the daemon on the pipe reports a different contract or server version.
    /// </exception>
    public static Task<DaemonHandle> ConnectOrStartAsync(string solutionPath, IDaemonEvents? events, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(solutionPath);
        return ConnectOrStartAsync(solutionPath, PipeNames.For(solutionPath), [], events, ct);
    }

    /// <summary>
    /// Connects to, or starts, the daemon on an explicit pipe, passing <paramref name="extraArguments"/>
    /// to a daemon this call starts. Tests use it to stay off the real pipe names.
    /// </summary>
    internal static async Task<DaemonHandle> ConnectOrStartAsync(
        string solutionPath, string pipeName, IReadOnlyList<string> extraArguments, IDaemonEvents? events, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(solutionPath);
        var existing = await TryConnectAsync(pipeName, events, FirstConnectTimeout, ct);
        if (existing is not null)
            return existing.ToHandle(startedByThisCall: false);

        var daemonAssembly = FindDaemonAssembly();
        List<LaunchedDaemon> launched = [];
        try
        {
            launched.Add(DaemonLauncher.StartDaemon(daemonAssembly, fullPath, pipeName, extraArguments));
            var elapsed = Stopwatch.StartNew();
            var delay = InitialBackoff;
            while (elapsed.Elapsed < StartTimeout)
            {
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxBackoff.Ticks));

                var connected = await TryConnectAsync(pipeName, events, RetryConnectTimeout, ct);
                if (connected is not null)
                    return connected.ToHandle(launched.Exists(d => d.ProcessId == connected.Info.ProcessId));

                // Exit code 0 before listening means the copy lost the mutex to another daemon.
                // Anything else is a startup failure that a new copy would only repeat.
                var allExited = true;
                foreach (var daemon in launched)
                {
                    if (!daemon.TryGetExitCode(out var exitCode))
                        allExited = false;
                    else if (exitCode != 0)
                        throw StartFailed(pipeName, exitCode);
                }

                // A daemon at idle exit still holds the mutex after it stops listening, so every
                // copy started so far may have lost to it. Start another once that daemon is gone.
                if (allExited && launched.Count < MaxStarts && !MutexExists(pipeName))
                    launched.Add(DaemonLauncher.StartDaemon(daemonAssembly, fullPath, pipeName, extraArguments));
            }
        }
        finally
        {
            foreach (var daemon in launched)
                daemon.Dispose();
        }

        throw new TimeoutException(
            $"No DotNetLens daemon answered on pipe {pipeName} within {StartTimeout.TotalSeconds:F0} seconds. " +
            $"See the daemon log: {DaemonPaths.LogPathFor(pipeName)}");
    }

    private static InvalidOperationException StartFailed(string pipeName, int exitCode)
    {
        var logPath = DaemonPaths.LogPathFor(pipeName);
        var lastLine = LastLogLine(logPath);
        return new InvalidOperationException(
            $"The DotNetLens daemon exited with code {exitCode} before it answered on pipe {pipeName}." +
            (lastLine is null ? "" : $" Its last log line: {lastLine}") +
            $" See the daemon log: {logPath}");
    }

    private static string? LastLogLine(string logPath)
    {
        try
        {
            return File.Exists(logPath) ? File.ReadLines(logPath).LastOrDefault(line => line.Length > 0) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<Connection?> TryConnectAsync(
        string pipeName, IDaemonEvents? events, TimeSpan timeout, CancellationToken ct)
    {
        IDaemonService service;
        JsonRpc rpc;
        try
        {
            (service, rpc) = await DaemonConnection.ConnectAsync(pipeName, events, timeout, ct);
        }
        catch (Exception ex) when (IsRetryable(ex, ct))
        {
            // Nobody listens, or a pipe exists but refuses the connection.
            return null;
        }

        DaemonInfo info;
        try
        {
            info = await service.GetInfoAsync().WaitAsync(InfoTimeout, ct);
        }
        catch (Exception ex) when (IsRetryable(ex, ct))
        {
            // A daemon at idle exit can accept a connection and close it at once.
            rpc.Dispose();
            return null;
        }
        catch
        {
            rpc.Dispose();
            throw;
        }

        if (info.ContractVersion != PipeNames.ContractVersion || info.ServerVersion != PipeNames.ServerVersion)
        {
            rpc.Dispose();
            throw new InvalidOperationException(
                $"The daemon on pipe {pipeName} reports contract {info.ContractVersion}, server {info.ServerVersion}; " +
                $"this front-end expects contract {PipeNames.ContractVersion}, server {PipeNames.ServerVersion}.");
        }

        return new Connection(service, rpc, info);
    }

    private static bool IsRetryable(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && ex is TimeoutException or IOException or UnauthorizedAccessException or ObjectDisposedException or ConnectionLostException;

    private static string FindDaemonAssembly()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_LENS_DAEMON_PATH");
        var path = string.IsNullOrEmpty(configured)
            ? Path.Combine(AppContext.BaseDirectory, DaemonPaths.DaemonAssemblyFileName)
            : Directory.Exists(configured)
                ? Path.Combine(configured, DaemonPaths.DaemonAssemblyFileName)
                : configured;

        return File.Exists(path)
            ? Path.GetFullPath(path)
            : throw new FileNotFoundException($"The DotNetLens daemon was not found at {path}.", path);
    }

    private static bool MutexExists(string pipeName)
    {
        try
        {
            if (!Mutex.TryOpenExisting(PipeNames.MutexNameFor(pipeName), out var mutex))
                return false;

            mutex.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private sealed record Connection(IDaemonService Service, JsonRpc Rpc, DaemonInfo Info)
    {
        public DaemonHandle ToHandle(bool startedByThisCall) => new(Service, Rpc, startedByThisCall);
    }
}

/// <summary>
/// An open connection to a daemon. Disposing it closes the connection; the daemon keeps running.
/// </summary>
public sealed class DaemonHandle : IDisposable
{
    private readonly JsonRpc _rpc;

    internal DaemonHandle(IDaemonService service, JsonRpc rpc, bool startedByThisCall)
    {
        Service = service;
        _rpc = rpc;
        StartedByThisCall = startedByThisCall;
        Disconnected = rpc.Completion.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// The daemon's calls.
    /// </summary>
    public IDaemonService Service { get; }

    /// <summary>
    /// Completes, never faulted, when the connection closes: the daemon exited, or this handle was disposed.
    /// </summary>
    public Task Disconnected { get; }

    /// <summary>
    /// Gets whether the daemon serving this connection is a process this call started.
    /// </summary>
    public bool StartedByThisCall { get; }

    public void Dispose() => _rpc.Dispose();
}
