using System.Globalization;
using System.Runtime.CompilerServices;
using DotNetLensMcp;
using Microsoft.Build.Locator;

namespace DotNetLensDaemon;

/// <summary>
/// The daemon process: <c>--solution &lt;path&gt; [--pipe &lt;name&gt;] [--idle-minutes &lt;n&gt;] [--detach]</c>.
/// </summary>
/// <remarks>
/// One process per pipe name: a second copy finds the mutex taken and exits with code 0. The
/// process exits with code 0 after its idle timeout, 1 when it cannot run, and 2 on bad arguments.
/// <c>--detach</c> starts a detached copy with the other arguments and exits at once.
/// </remarks>
internal static class Program
{
    private const double DefaultIdleMinutes = 10;

    private static int Main(string[] args)
    {
        // The daemon never writes to stdout, whatever code in the process tries.
        Console.SetOut(TextWriter.Null);

        if (!TryParse(args, out var solutionPath, out var pipeName, out var idleMinutes, out var detach, out var error))
        {
            Console.Error.WriteLine($"DotNetLensDaemon: {error}");
            return 2;
        }

        if (detach)
        {
            // The copy runs in another folder, so it gets the absolute solution path.
            string[] extra = idleMinutes is null ? [] : ["--idle-minutes", idleMinutes.Value.ToString(CultureInfo.InvariantCulture)];
            using var copy = DaemonLauncher.StartDaemon(
                Path.Combine(AppContext.BaseDirectory, DaemonPaths.DaemonAssemblyFileName), solutionPath, pipeName, extra);
            return 0;
        }

        var log = new DaemonLog(pipeName);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write($"Unhandled exception: {e.ExceptionObject}");

        using var mutex = new Mutex(initiallyOwned: false, PipeNames.MutexNameFor(pipeName));
        if (!TryAcquire(mutex))
        {
            log.Write($"Another daemon owns pipe {pipeName}; exiting");
            return 0;
        }

        // Only the owner of the pipe rolls the log over, so a copy that lost the mutex, or the
        // --detach launcher, never moves the log of a daemon that is running.
        log.RollOver(DaemonLog.DefaultMaxBytes);

        try
        {
            if (!RegisterMSBuild(log, solutionPath))
                return 1;

            var idle = TimeSpan.FromMinutes(idleMinutes ?? IdleMinutesFromEnvironment());
            RunHostAsync(solutionPath, pipeName, idle).GetAwaiter().GetResult();
            log.Write("Exiting");
            return 0;
        }
        catch (Exception ex)
        {
            log.Write($"Daemon failed: {ex}");
            return 1;
        }
        finally
        {
            // Main never awaits, so this is the thread that acquired the mutex.
            mutex.ReleaseMutex();
        }
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // The previous owner was killed; the mutex is now ours.
            return true;
        }
    }

    // Runs before any Roslyn or MSBuild type is loaded, which RunHostAsync's JIT would do.
    // The same pick as MSBuildLocator.RegisterDefaults(), the first .NET SDK instance, except that
    // global.json is looked up from the solution's folder rather than this process's working
    // directory, which is the daemon's own folder.
    private static bool RegisterMSBuild(DaemonLog log, string solutionPath)
    {
        try
        {
            var solutionDirectory = Path.GetDirectoryName(solutionPath);
            var options = new VisualStudioInstanceQueryOptions
            {
                DiscoveryTypes = DiscoveryType.DotNetSdk,
                WorkingDirectory = Directory.Exists(solutionDirectory) ? solutionDirectory : Environment.CurrentDirectory,
            };
            var instance = MSBuildLocator.QueryVisualStudioInstances(options).FirstOrDefault()
                ?? throw new InvalidOperationException("No instances of MSBuild could be detected.");
            MSBuildLocator.RegisterInstance(instance);
            log.Write($"MSBuild {instance.Version} from {instance.MSBuildPath}");
            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("No instances"))
        {
            log.Write($"No compatible MSBuild/SDK found; DotNetLensDaemon requires .NET 10.0 SDK or later: {ex.Message}");
            Console.Error.WriteLine("Error: No compatible MSBuild/SDK found.");
            Console.Error.WriteLine("DotNetLensDaemon requires .NET 10.0 SDK or later.");
            Console.Error.WriteLine($"Details: {ex.Message}");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunHostAsync(string solutionPath, string pipeName, TimeSpan idleTimeout)
    {
        await using var host = new LocalDaemonHost(solutionPath, pipeName, idleTimeout);
        await host.StartAsync();
        await host.Completion;
    }

    private static double IdleMinutesFromEnvironment() =>
        TryParseMinutes(Environment.GetEnvironmentVariable("DOTNET_LENS_DAEMON_IDLE_MINUTES"), out var minutes)
            ? minutes
            : DefaultIdleMinutes;

    private static bool TryParseMinutes(string? text, out double minutes) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out minutes) && minutes > 0;

    private static bool TryParse(
        string[] args,
        out string solutionPath,
        out string pipeName,
        out double? idleMinutes,
        out bool detach,
        out string error)
    {
        solutionPath = pipeName = error = "";
        idleMinutes = null;
        detach = false;
        string? solution = null;
        string? pipe = null;

        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name == "--detach")
            {
                detach = true;
                continue;
            }

            if (name is not ("--solution" or "--pipe" or "--idle-minutes"))
            {
                error = $"unknown argument '{name}'.";
                return false;
            }

            if (i + 1 >= args.Length)
            {
                error = $"{name} needs a value.";
                return false;
            }

            var value = args[++i];
            switch (name)
            {
                case "--solution":
                    solution = value;
                    break;
                case "--pipe":
                    pipe = value;
                    break;
                default:
                    if (!TryParseMinutes(value, out var minutes))
                    {
                        error = $"--idle-minutes must be a positive number, not '{value}'.";
                        return false;
                    }

                    idleMinutes = minutes;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(solution))
        {
            error = "--solution <path> is required.";
            return false;
        }

        try
        {
            solutionPath = Path.GetFullPath(solution);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"--solution '{solution}' is not a valid path: {ex.Message}";
            return false;
        }

        pipeName = string.IsNullOrWhiteSpace(pipe) ? PipeNames.For(solutionPath) : pipe;
        return true;
    }
}
