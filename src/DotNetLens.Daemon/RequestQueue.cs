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

    /// <summary>
    /// Adds <paramref name="work"/> to the end of the queue.
    /// </summary>
    /// <param name="work">The work item; it runs after every item enqueued before it has finished.</param>
    /// <param name="ct">
    /// Cancels the item. The returned task is canceled at once. An item that has not started is
    /// skipped; a running item keeps the queue until it returns, so it should watch the same token.
    /// </param>
    /// <returns>The result of <paramref name="work"/>.</returns>
    public Task<T> EnqueueAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ct.Register(() => completion.TrySetCanceled(ct));
        var accepted = _items.Writer.TryWrite(async () =>
        {
            try
            {
                if (!ct.IsCancellationRequested)
                    completion.TrySetResult(await work());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                completion.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                registration.Dispose();
            }
        });

        if (!accepted)
        {
            registration.Dispose();
            completion.TrySetCanceled();
        }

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
