using System.Runtime.CompilerServices;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Deletes the daemon logs that earlier test runs left in <c>%TEMP%/dotnet-lens-daemon</c>.
/// </summary>
/// <remarks>
/// Every test daemon runs on its own pipe name, <c>dotnet-lens-test-{guid}</c>, so each writes a
/// log of its own, and a test cannot delete it while the daemon may still write. Logs that have
/// not changed for an hour are left over from earlier runs; newer ones can belong to a run that is
/// still going, for example in another worktree. Real daemons' logs have other names.
/// </remarks>
internal static class TestLogCleanup
{
    private static readonly TimeSpan MinimumAge = TimeSpan.FromHours(1);

    [ModuleInitializer]
    internal static void DeleteOldTestLogs()
    {
        var folder = Path.GetDirectoryName(DaemonPaths.LogPathFor("x"))!;
        if (!Directory.Exists(folder))
            return;

        var cutoff = DateTime.UtcNow - MinimumAge;
        foreach (var file in Directory.EnumerateFiles(folder, "dotnet-lens-test-*.log*"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or protected: the next run tries again.
            }
        }
    }
}
