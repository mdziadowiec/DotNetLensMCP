using DotNetLensMcp;

namespace DotNetLensDaemon;

/// <summary>
/// Appends lifecycle events to the daemon's log file. The daemon never writes to stdout, so this
/// file is the only record of what a detached daemon did.
/// </summary>
internal sealed class DaemonLog
{
    private readonly Lock _gate = new();

    public DaemonLog(string pipeName)
    {
        Path = DaemonPaths.LogPathFor(pipeName);
    }

    /// <summary>
    /// The full path of the log file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// The size above which a daemon that starts moves its log aside.
    /// </summary>
    public const long DefaultMaxBytes = 5 * 1024 * 1024;

    /// <summary>
    /// Moves the log to <c>&lt;name&gt;.log.old</c>, replacing any earlier one, when it is larger than
    /// <paramref name="maxBytes"/>, so the next line starts a new log.
    /// </summary>
    /// <remarks>
    /// Best-effort: a log that is missing, in use or cannot be moved stays as it is. Only the daemon
    /// that owns the pipe calls this, at start, so no other daemon is writing a log it moves.
    /// </remarks>
    public void RollOver(long maxBytes)
    {
        lock (_gate)
        {
            try
            {
                var file = new FileInfo(Path);
                if (file.Exists && file.Length > maxBytes)
                    File.Move(Path, Path + ".old", overwrite: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public void Write(string message)
    {
        var line = FormattableString.Invariant($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, line);
            }
            catch (IOException)
            {
                // Logging must never take the daemon down.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
