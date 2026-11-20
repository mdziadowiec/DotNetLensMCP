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
