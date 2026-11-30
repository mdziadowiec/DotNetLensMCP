using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

/// <summary>
/// A canceled call leaves the request queue without holding it, and the service's timed operations
/// stop when the call that runs them is canceled.
/// </summary>
public class RequestQueueCancellationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // The daemon and the LSP front-end each have the same queue class.
    public static TheoryData<string> Queues => new() { "daemon", "lsp" };

    [Theory]
    [MemberData(nameof(Queues))]
    public async Task CanceledBeforeStart_IsSkippedAndItsCallerReturnsAtOnce(string queueKind)
    {
        var enqueue = CreateQueue(queueKind);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = enqueue(async () => { await gate.Task; return 1; }, default);
        using var cts = new CancellationTokenSource();
        var ran = false;
        var skipped = enqueue(() => { ran = true; return Task.FromResult(2); }, cts.Token);
        var after = enqueue(() => Task.FromResult(3), default);

        cts.Cancel();

        await FluentActions.Awaiting(() => skipped.WaitAsync(Timeout)).Should().ThrowAsync<OperationCanceledException>();
        blocker.IsCompleted.Should().BeFalse("the canceled caller must not wait for the item ahead of it");
        gate.SetResult();
        (await after.WaitAsync(Timeout)).Should().Be(3);
        ran.Should().BeFalse("an item canceled before it started is skipped");
    }

    [Theory]
    [MemberData(nameof(Queues))]
    public async Task CanceledWhileRunning_WorkThatWatchesTheTokenEndsAndTheQueueMovesOn(string queueKind)
    {
        var enqueue = CreateQueue(queueKind);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = enqueue(async () =>
        {
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, cts.Token);
            return 1;
        }, cts.Token);
        var next = enqueue(() => Task.FromResult(2), default);
        await started.Task.WaitAsync(Timeout);

        cts.Cancel();

        await FluentActions.Awaiting(() => running.WaitAsync(Timeout)).Should().ThrowAsync<OperationCanceledException>();
        (await next.WaitAsync(Timeout)).Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(Queues))]
    public async Task NotCanceled_RunsAsBefore(string queueKind)
    {
        var enqueue = CreateQueue(queueKind);
        using var cts = new CancellationTokenSource();

        (await enqueue(() => Task.FromResult(7), cts.Token).WaitAsync(Timeout)).Should().Be(7);
    }

    private static Func<Func<Task<int>>, CancellationToken, Task<int>> CreateQueue(string kind)
    {
        if (kind == "daemon")
        {
            var queue = new DotNetLensDaemon.RequestQueue();
            return queue.EnqueueAsync;
        }

        var lspQueue = new DotNetLensLsp.RequestQueue();
        return lspQueue.EnqueueAsync;
    }
}

[Collection("MixedSample")]
public class CallCancellationTests : IAsyncLifetime
{
    private RoslynService _service = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]?.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task FindReferences_CallCanceled_StopsWithOperationCanceled()
    {
        var (line, column) = DoWorkDeclaration();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _service.CallCancellation = cts.Token;

        await FluentActions.Awaiting(() => _service.FindReferencesAsync(MixedSamplePaths.TestServiceVb, line, column))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task FindReferences_CallNotCanceled_Succeeds()
    {
        var (line, column) = DoWorkDeclaration();
        using var cts = new CancellationTokenSource();
        _service.CallCancellation = cts.Token;

        var result = JObject.FromObject(await _service.FindReferencesAsync(MixedSamplePaths.TestServiceVb, line, column));

        result["success"]!.Value<bool>().Should().BeTrue($"got {result}");
    }

    [Fact]
    public async Task InProcessHost_CanceledCall_ThrowsAndTheNextCallRuns()
    {
        using var host = new InProcessToolHost(new RoslynService());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await FluentActions.Awaiting(() => host.CallToolAsync("roslyn_health_check", new ToolArguments(null), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        (await host.CallToolAsync("roslyn_health_check", new ToolArguments(null))).Should().NotBeNull();
    }

    private static (int Line, int Column) DoWorkDeclaration()
    {
        var lines = File.ReadAllLines(MixedSamplePaths.TestServiceVb);
        var line = Array.FindIndex(lines, l => l.Contains("Public Sub DoWork()", StringComparison.Ordinal));
        return (line, lines[line].IndexOf("DoWork", StringComparison.Ordinal));
    }
}
