using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DotNetLensMcp;

/// <summary>
/// Starts a daemon process that outlives its caller and shares none of the caller's standard streams.
/// </summary>
/// <remarks>
/// A front-end's stdout is its protocol channel. A daemon that inherited it would keep the pipe
/// open after the front-end exits, so the front-end's client would never see end-of-stream.
/// </remarks>
public static class DaemonLauncher
{
    private const uint DetachedProcess = 0x00000008;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;

    /// <summary>
    /// Starts <c>dotnet {daemonAssembly} --solution {solutionPath} --pipe {pipeName} {extraArguments}</c>
    /// detached: no console, no inherited handles, its own process group, and the caller's environment.
    /// </summary>
    /// <remarks>
    /// The daemon runs in the solution's folder, so MSBuild resolves the SDK through the solution's
    /// <c>global.json</c> whichever front-end started it. It falls back to the daemon's own folder
    /// when the solution folder does not exist.
    /// </remarks>
    /// <param name="daemonAssembly">The full path of <c>DotNetLensDaemon.dll</c>.</param>
    /// <param name="solutionPath">The full path of the solution.</param>
    /// <param name="pipeName">The pipe the daemon listens on.</param>
    /// <param name="extraArguments">More daemon arguments, for example <c>--idle-minutes 1</c>.</param>
    /// <returns>The process ID of the daemon.</returns>
    /// <exception cref="Win32Exception">The process could not be started.</exception>
    public static int StartDaemon(string daemonAssembly, string solutionPath, string pipeName, IEnumerable<string> extraArguments)
    {
        ArgumentNullException.ThrowIfNull(daemonAssembly);
        ArgumentNullException.ThrowIfNull(solutionPath);
        ArgumentNullException.ThrowIfNull(pipeName);
        ArgumentNullException.ThrowIfNull(extraArguments);

        var solutionDirectory = Path.GetDirectoryName(solutionPath);
        var workingDirectory = Directory.Exists(solutionDirectory)
            ? solutionDirectory
            : Path.GetDirectoryName(daemonAssembly) ?? AppContext.BaseDirectory;

        string[] arguments = [daemonAssembly, "--solution", solutionPath, "--pipe", pipeName, .. extraArguments];
        return OperatingSystem.IsWindows()
            ? StartDetachedWindows(FindDotnetHost(), arguments, workingDirectory)
            : StartDetachedOther(FindDotnetHost(), arguments, workingDirectory);
    }

    /// <summary>
    /// Returns the <c>dotnet</c> host to run a framework-dependent assembly with.
    /// </summary>
    /// <remarks>
    /// The current process when it is itself the <c>dotnet</c> host, then <c>DOTNET_HOST_PATH</c>,
    /// then the first <c>dotnet</c> on <c>PATH</c>. Falls back to the bare name <c>dotnet</c>.
    /// </remarks>
    internal static string FindDotnetHost()
    {
        var hostFileName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

        var current = Environment.ProcessPath;
        if (current is not null && string.Equals(Path.GetFileName(current), hostFileName, StringComparison.OrdinalIgnoreCase))
            return current;

        var fromSdk = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(fromSdk) && File.Exists(fromSdk))
            return fromSdk;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), hostFileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return "dotnet";
    }

    // Builds a CreateProcessW command line whose arguments the C runtime splits back into
    // exactly the given arguments.
    private static string BuildCommandLine(string fileName, IReadOnlyList<string> arguments)
    {
        // The program name is parsed without backslash escapes; a path cannot contain a quote.
        var line = new StringBuilder().Append('"').Append(fileName).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ');
            AppendQuoted(line, argument);
        }

        return line.ToString();
    }

    // The MSVCRT rules: backslashes are literal unless they precede a quote, so the backslashes
    // before an embedded quote, and before the closing quote, are doubled.
    private static void AppendQuoted(StringBuilder line, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            line.Append(argument);
            return;
        }

        line.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
                line.Append('\\', (backslashes * 2) + 1);
            else
                line.Append('\\', backslashes);

            backslashes = 0;
            line.Append(c);
        }

        line.Append('\\', backslashes * 2).Append('"');
    }

    private static int StartDetachedWindows(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var commandLine = (BuildCommandLine(fileName, arguments) + '\0').ToCharArray();

        // Null standard handles: without STARTF_USESTDHANDLES the child would be handed the
        // caller's handle values, which are meaningless in a process that inherits no handles.
        var startup = new StartupInfo
        {
            cb = Marshal.SizeOf<StartupInfo>(),
            dwFlags = StartfUseStdHandles,
        };

        // A full path goes in lpApplicationName so no search order applies; the bare-name fallback
        // must be searched for on PATH.
        var applicationName = Path.IsPathFullyQualified(fileName) ? fileName : null;

        // lpEnvironment = null: the child gets this process's environment block.
        if (!CreateProcessW(
                applicationName,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                DetachedProcess | CreateNewProcessGroup | CreateNoWindow,
                IntPtr.Zero,
                workingDirectory,
                ref startup,
                out var info))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not start {fileName}.");
        }

        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        return info.dwProcessId;
    }

    private static int StartDetachedOther(string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(startInfo) ?? throw new Win32Exception($"Could not start {fileName}.");
        process.StandardInput.Close();
        process.StandardOutput.Close();
        process.StandardError.Close();
        return process.Id;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        char[] lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }
}
