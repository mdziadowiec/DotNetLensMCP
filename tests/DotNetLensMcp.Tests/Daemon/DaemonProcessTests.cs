using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// Runs the real <c>DotNetLensDaemon.dll</c> from the test output folder as detached processes.
/// Every test uses its own pipe name and kills every daemon process it saw.
/// </summary>
[Collection("MixedSample")]
[SupportedOSPlatform("windows")]
public class DaemonProcessTests
{
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    // A safety net: a daemon that a failed kill leaves behind still exits on its own.
    private static readonly string[] IdleArguments = ["--idle-minutes", "2"];

    private static string DaemonAssembly { get; } = Path.Combine(AppContext.BaseDirectory, DaemonPaths.DaemonAssemblyFileName);

    [Fact]
    public async Task ConnectOrStart_NoDaemon_StartsOneAndLoads()
    {
        var pipeName = UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var handle = await DaemonConnector.ConnectOrStartAsync(
                MixedSamplePaths.SolutionPath, pipeName, IdleArguments, null, CancellationToken.None);
            seen.Add((await handle.Service.GetInfoAsync()).ProcessId);

            var load = JsonNode.Parse(await handle.Service.WaitForInitialLoadAsync().WaitAsync(LoadTimeout))!;

            handle.StartedByThisCall.Should().BeTrue();
            load["success"]!.GetValue<bool>().Should().BeTrue();
            (await handle.Service.GetInfoAsync()).State.Should().Be(DaemonLoadState.Loaded);
        }
        finally
        {
            KillDaemons(pipeName, seen);
        }
    }

    [Fact]
    public async Task ConnectOrStart_TwoClientsInParallel_ShareOneDaemon()
    {
        var pipeName = UniquePipeName();
        var seen = new HashSet<int>();
        var handles = new List<DaemonHandle>();
        try
        {
            var first = DaemonConnector.ConnectOrStartAsync(
                MixedSamplePaths.SolutionPath, pipeName, IdleArguments, null, CancellationToken.None);
            var second = DaemonConnector.ConnectOrStartAsync(
                MixedSamplePaths.SolutionPath, pipeName, IdleArguments, null, CancellationToken.None);
            handles.AddRange(await Task.WhenAll(first, second));
            var a = await handles[0].Service.GetInfoAsync();
            var b = await handles[1].Service.GetInfoAsync();
            seen.UnionWith([a.ProcessId, b.ProcessId]);

            // The copy that lost the mutex must be gone by now.
            await Task.Delay(TimeSpan.FromSeconds(3));

            b.ProcessId.Should().Be(a.ProcessId);
            handles.Count(h => h.StartedByThisCall).Should().Be(1, "exactly one call started the daemon that won");
            FindDaemonProcessIds(pipeName).Should().Equal(a.ProcessId);
        }
        finally
        {
            foreach (var handle in handles)
                handle.Dispose();
            KillDaemons(pipeName, seen);
        }
    }

    [Fact]
    public async Task Daemon_SecondInstance_ExitsWithZero()
    {
        var pipeName = UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var handle = await DaemonConnector.ConnectOrStartAsync(
                MixedSamplePaths.SolutionPath, pipeName, IdleArguments, null, CancellationToken.None);
            var owner = (await handle.Service.GetInfoAsync()).ProcessId;
            seen.Add(owner);

            using var secondInstance = StartDaemonProcess("--solution", MixedSamplePaths.SolutionPath, "--pipe", pipeName);
            var stdout = secondInstance.StandardOutput.ReadToEndAsync();
            var stderr = secondInstance.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await secondInstance.WaitForExitAsync(timeout.Token);

            secondInstance.ExitCode.Should().Be(0, $"stderr: {await stderr}");
            (await stdout).Should().BeEmpty("the daemon never writes to stdout");
            (await handle.Service.GetInfoAsync()).ProcessId.Should().Be(owner, "the first daemon keeps serving");
        }
        finally
        {
            KillDaemons(pipeName, seen);
        }
    }

    [Fact]
    public async Task Daemon_DoesNotInheritCallerStdout()
    {
        var pipeName = UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var launcher = StartDaemonProcess(
                ["--detach", "--solution", MixedSamplePaths.SolutionPath, "--pipe", pipeName, .. IdleArguments]);
            var stdout = launcher.StandardOutput.ReadToEndAsync();
            var stderr = launcher.StandardError.ReadToEndAsync();

            // End-of-stream on both pipes means no process holds their write ends any more.
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5));
            await launcher.WaitForExitAsync();
            launcher.ExitCode.Should().Be(0, $"stderr: {await stderr}");
            (await stdout).Should().BeEmpty();

            var (service, rpc) = await DaemonConnection.ConnectAsync(pipeName, null, ConnectTimeout);
            using (rpc)
            {
                var info = await service.GetInfoAsync();
                seen.Add(info.ProcessId);

                info.SolutionPath.Should().Be(Path.GetFullPath(MixedSamplePaths.SolutionPath));
                info.ProcessId.Should().NotBe(launcher.Id, "the detached copy serves the pipe");
            }
        }
        finally
        {
            KillDaemons(pipeName, seen);
        }
    }

    [Fact]
    public async Task ConnectOrStart_DaemonFailsAtStartup_ThrowsWithoutRelaunching()
    {
        var pipeName = UniquePipeName();
        try
        {
            // An invalid argument makes the daemon exit with code 2 before it listens.
            var stopwatch = Stopwatch.StartNew();
            var connect = () => DaemonConnector.ConnectOrStartAsync(
                MixedSamplePaths.SolutionPath, pipeName, ["--idle-minutes", "0"], null, CancellationToken.None);

            var thrown = await connect.Should().ThrowAsync<InvalidOperationException>();

            stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "a failed start must not be retried until the timeout");
            thrown.Which.Message.Should().Contain("code 2").And.Contain(DaemonPaths.LogPathFor(pipeName));
        }
        finally
        {
            KillDaemons(pipeName, []);
        }
    }

    [Fact]
    public async Task ConnectOrStart_RunningDaemon_DoesNotLockTheSolutionFolder()
    {
        // The solution file does not exist, so the load holds no file in the folder; only the
        // daemon's working directory could keep the folder from being renamed.
        var folder = Path.Combine(Path.GetTempPath(), $"dotnet-lens-test-{Guid.NewGuid():N}");
        var renamed = folder + "-renamed";
        Directory.CreateDirectory(folder);
        var pipeName = UniquePipeName();
        var seen = new HashSet<int>();
        try
        {
            using var handle = await DaemonConnector.ConnectOrStartAsync(
                Path.Combine(folder, "Missing.sln"), pipeName, IdleArguments, null, CancellationToken.None);
            seen.Add((await handle.Service.GetInfoAsync()).ProcessId);

            var rename = () => Directory.Move(folder, renamed);

            rename.Should().NotThrow("the daemon must not run in the solution folder");
            (await handle.Service.GetInfoAsync()).ProcessId.Should().BeOneOf(seen, "the daemon is still running");
        }
        finally
        {
            KillDaemons(pipeName, seen);
            foreach (var path in new[] { folder, renamed })
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
        }
    }

    private static string UniquePipeName() => $"dotnet-lens-test-{Guid.NewGuid():N}";

    private static Process StartDaemonProcess(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(DaemonLauncher.FindDotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        startInfo.ArgumentList.Add(DaemonAssembly);
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the daemon.");
    }

    /// <summary>
    /// Returns the IDs of the daemon processes whose command line names <paramref name="pipeName"/>.
    /// </summary>
    private static List<int> FindDaemonProcessIds(string pipeName)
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
    private static void KillDaemons(string pipeName, IEnumerable<int> seen)
    {
        foreach (var id in seen.Union(FindDaemonProcessIds(pipeName)))
        {
            try
            {
                using var process = Process.GetProcessById(id);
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
}
