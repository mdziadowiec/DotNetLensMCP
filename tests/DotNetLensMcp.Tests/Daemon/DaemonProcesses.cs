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
    /// Kills the daemons in <paramref name="seen"/> and every other process whose command line runs
    /// the daemon on <paramref name="pipeName"/>, with their build hosts. Nothing else is touched.
    /// </summary>
    public static void Kill(string pipeName, IEnumerable<int> seen)
    {
        foreach (var id in seen.Union(FindIds(pipeName)))
            Kill(id);
    }

    /// <summary>
    /// Kills one daemon process and its build hosts, and waits for it to exit.
    /// </summary>
    public static void Kill(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
        catch (InvalidOperationException)
        {
        }
    }
}
