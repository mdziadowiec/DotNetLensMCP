namespace DotNetLensDaemon;

/// <summary>
/// Paces the listener after failed waits for a client: each failure in a row waits twice as long
/// as the one before, up to a cap, and too many in a row stop the listener.
/// </summary>
/// <param name="initialDelay">The wait after the first failure.</param>
/// <param name="maxDelay">The longest wait.</param>
/// <param name="maxConsecutiveFailures">The failure in a row that stops the listener.</param>
internal sealed class AcceptBackoff(TimeSpan initialDelay, TimeSpan maxDelay, int maxConsecutiveFailures)
{
    private int _failures;

    /// <summary>
    /// Creates the daemon's policy: 50 ms doubling to 1 s, and a stop at the twentieth failure.
    /// </summary>
    public static AcceptBackoff CreateDefault() => new(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), 20);

    /// <summary>
    /// Records a failure and returns the wait before the next attempt, or <see langword="null"/>
    /// when the listener must stop.
    /// </summary>
    public TimeSpan? Failed()
    {
        _failures++;
        if (_failures >= maxConsecutiveFailures)
            return null;

        var delay = initialDelay;
        for (var i = 1; i < _failures && delay < maxDelay; i++)
            delay *= 2;
        return delay < maxDelay ? delay : maxDelay;
    }

    /// <summary>
    /// Records an accepted connection, which ends the run of failures.
    /// </summary>
    public void Succeeded() => _failures = 0;
}
