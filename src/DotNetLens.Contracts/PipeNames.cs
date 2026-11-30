using System.Security.Cryptography;
using System.Text;

namespace DotNetLensMcp;

/// <summary>
/// Builds the named-pipe name that identifies one daemon: one solution, one contract version,
/// one server version.
/// </summary>
public static class PipeNames
{
    /// <summary>
    /// The version of the front-end/daemon contract. Raise it when a change to <see cref="IDaemonService"/>
    /// or <see cref="IDaemonEvents"/> breaks older peers.
    /// </summary>
    /// <remarks>
    /// 2: the editor calls for hover, document and workspace symbols, implementations and call
    /// hierarchy; a front-end that makes them cannot use a daemon of version 1.
    /// </remarks>
    public const int ContractVersion = 2;

    /// <summary>
    /// The version of this build, as <c>major.minor.patch</c>. A daemon left running from an older
    /// build gets a different pipe name, so a newer front-end never talks to it.
    /// </summary>
    public static string ServerVersion { get; } =
        typeof(PipeNames).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// Returns the pipe name for <paramref name="solutionPath"/> and the current <see cref="ServerVersion"/>.
    /// </summary>
    public static string For(string solutionPath) => For(solutionPath, ServerVersion);

    /// <summary>
    /// Returns the name of the mutex that the one daemon on <paramref name="pipeName"/> holds for
    /// its lifetime: <c>Local\{pipeName}</c>.
    /// </summary>
    public static string MutexNameFor(string pipeName) => $@"Local\{pipeName}";

    /// <summary>
    /// Returns the pipe name for <paramref name="solutionPath"/> and <paramref name="serverVersion"/>.
    /// </summary>
    /// <remarks>
    /// The path is made absolute and, on Windows only, upper-cased, so spellings of the same file
    /// give the same name.
    /// </remarks>
    public static string For(string solutionPath, string serverVersion)
    {
        var normalized = Path.GetFullPath(solutionPath);
        if (OperatingSystem.IsWindows())
            normalized = normalized.ToUpperInvariant();

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return $"dotnet-lens-{hex}-c{ContractVersion}-v{serverVersion}";
    }
}
