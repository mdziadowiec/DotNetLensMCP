using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Finds and kills the real daemon processes that a test started on its own pipe name.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DaemonProcesses
{
    /// <summary>
    /// The arguments every test daemon gets. A safety net: a daemon that a failed kill leaves
    /// behind still exits on its own.
    /// </summary>
    public static readonly string[] IdleArguments = ["--idle-minutes", "2"];

    public static string UniquePipeName() => $"dotnet-lens-test-{Guid.NewGuid():N}";

    /// <summary>
    /// Returns the IDs of the daemon processes whose command line names <paramref name="pipeName"/>.
    /// </summary>
    public static List<int> FindIds(string pipeName)
    {
        var ids = new List<int>();
        using var searcher = new ManagementObjectSearcher(
            $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE CommandLine LIKE '%{pipeName}%'");
        using var results = searcher.Get();
        foreach (var process in results)
        {
            using (process)
            {
                if (process["CommandLine"] is string commandLine
                    && commandLine.Contains(DaemonPaths.DaemonAssemblyFileName, StringComparison.OrdinalIgnoreCase))
                {
                    ids.Add(Convert.ToInt32(process["ProcessId"], System.Globalization.CultureInfo.InvariantCulture));
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// Kills every daemon process that runs on <paramref name="pipeName"/> now, with its build
    /// hosts. Nothing else is touched.
    /// </summary>
    /// <remarks>
    /// Only the processes the query reports now are killed: a process ID seen earlier may belong to
    /// another process by now. Each process is opened before the query runs again, and an open
    /// handle keeps Windows from reusing its ID, so a process the second query still reports is the
    /// daemon itself.
    /// </remarks>
    public static void Kill(string pipeName) => Kill(pipeName, static _ => true);

    /// <summary>
    /// Kills the daemon process <paramref name="processId"/>, with its build hosts, if it still runs
    /// on <paramref name="pipeName"/>.
    /// </summary>
    public static void Kill(string pipeName, int processId) => Kill(pipeName, id => id == processId);

    private static void Kill(string pipeName, Func<int, bool> select)
    {
        var opened = new List<Process>();
        try
        {
            foreach (var id in FindIds(pipeName).Where(select))
            {
                try
                {
                    opened.Add(Process.GetProcessById(id));
                }
                catch (ArgumentException)
                {
                    // Already gone.
                }
            }

            var current = FindIds(pipeName).ToHashSet();
            foreach (var process in opened.Where(p => current.Contains(p.Id)))
                Kill(process);
        }
        finally
        {
            foreach (var process in opened)
                process.Dispose();
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (InvalidOperationException)
        {
            // Exited between the query and the kill.
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
