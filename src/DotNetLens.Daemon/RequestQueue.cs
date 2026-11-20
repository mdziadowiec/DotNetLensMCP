using System.Threading.Channels;

namespace DotNetLensDaemon;

/// <summary>
/// Runs work items one at a time, in the order they were enqueued, so a read never overtakes an
/// earlier write and the workspace is never touched concurrently.
/// </summary>
internal sealed class RequestQueue
{
    private readonly Channel<Func<Task>> _items = Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions { SingleReader = true });

    public RequestQueue() => _ = Task.Run(RunAsync);

    public Task EnqueueAsync(Func<Task> work) =>
        EnqueueAsync(async () =>
        {
            await work();
            return true;
        });

    public Task<T> EnqueueAsync<T>(Func<Task<T>> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = _items.Writer.TryWrite(async () =>
        {
            try
            {
                completion.TrySetResult(await work());
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        if (!accepted)
            completion.TrySetCanceled();
        return completion.Task;
    }

    /// <summary>
    /// Stops accepting work. Items already queued still run.
    /// </summary>
    public void Complete() => _items.Writer.TryComplete();

    private async Task RunAsync()
    {
        await foreach (var item in _items.Reader.ReadAllAsync())
            await item();
    }
}
