namespace DotNetLensDaemon;

/// <summary>
/// Remembers which connections replaced the text of which documents, so the text a closed
/// connection left behind can be read from disk again.
/// </summary>
/// <remarks>
/// Not thread-safe: the host calls it only from work items on its request queue.
/// </remarks>
internal sealed class OverlayTracker
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, HashSet<DaemonSession>> _holders = new(PathComparer);

    /// <summary>
    /// Records that <paramref name="session"/> set the text of <paramref name="filePath"/>.
    /// </summary>
    public void Add(DaemonSession session, string filePath)
    {
        var path = Path.GetFullPath(filePath);
        if (!_holders.TryGetValue(path, out var sessions))
            _holders[path] = sessions = [];
        sessions.Add(session);
    }

    /// <summary>
    /// Records that <paramref name="filePath"/> was read from disk again, so no connection holds it.
    /// </summary>
    public void Remove(string filePath) => _holders.Remove(Path.GetFullPath(filePath));

    /// <summary>
    /// Forgets <paramref name="session"/>.
    /// </summary>
    /// <returns>The paths that <paramref name="session"/> set and no other connection holds.</returns>
    public IReadOnlyList<string> Release(DaemonSession session)
    {
        var orphaned = new List<string>();
        foreach (var (path, sessions) in _holders)
        {
            if (sessions.Remove(session) && sessions.Count == 0)
                orphaned.Add(path);
        }

        foreach (var path in orphaned)
            _holders.Remove(path);
        return orphaned;
    }

    /// <summary>
    /// Forgets every overlay, after the workspace was reloaded from disk.
    /// </summary>
    public void Clear() => _holders.Clear();
}
