namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Reads the log of the daemon on a pipe while the daemon may still write to it.
/// </summary>
internal static class DaemonLogFile
{
    public static List<string> ReadLines(string pipeName)
    {
        using var stream = new FileStream(
            DaemonPaths.LogPathFor(pipeName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    /// <summary>
    /// Returns how many loads, the initial one and every reload, the daemon on the pipe finished.
    /// </summary>
    public static int CountFinishedLoads(string pipeName) =>
        ReadLines(pipeName).Count(line => line.Contains("Load finished: ", StringComparison.Ordinal));
}
