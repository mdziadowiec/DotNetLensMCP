namespace DotNetLensMcp;

/// <summary>
/// The file locations that the daemon and its front-ends agree on.
/// </summary>
public static class DaemonPaths
{
    /// <summary>
    /// The file name of the daemon assembly, which a front-end runs with <c>dotnet</c>.
    /// </summary>
    public const string DaemonAssemblyFileName = "DotNetLensDaemon.dll";

    /// <summary>
    /// Returns the log path of the daemon on <paramref name="pipeName"/>:
    /// <c>%TEMP%/dotnet-lens-daemon/{pipeName}.log</c>.
    /// </summary>
    public static string LogPathFor(string pipeName) =>
        Path.Combine(Path.GetTempPath(), "dotnet-lens-daemon", $"{pipeName}.log");
}
