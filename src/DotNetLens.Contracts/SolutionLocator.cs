namespace DotNetLensMcp;

/// <summary>
/// Chooses the solution a front-end loads, deterministically, so that every front-end started for
/// the same workspace picks the same file.
/// </summary>
public static class SolutionLocator
{
    /// <summary>
    /// Resolves the solution to load.
    /// </summary>
    /// <param name="explicitPath">A path passed on the command line; a file or a directory.</param>
    /// <param name="environmentPath">The value of <c>DOTNET_SOLUTION_PATH</c>; a file or a directory.</param>
    /// <param name="workspaceRoot">The editor's workspace folder. If it holds no solution, its parents are searched.</param>
    /// <returns>
    /// The full path of the solution, or <see langword="null"/> if none is found. Only the first
    /// non-empty argument is used. In a directory, the <c>.sln</c> or <c>.slnx</c> with the most
    /// projects wins, and ties go to the ordinally first path.
    /// </returns>
    public static string? Find(string? explicitPath, string? environmentPath, string? workspaceRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Resolve(explicitPath, walkUp: false);
        if (!string.IsNullOrWhiteSpace(environmentPath))
            return Resolve(environmentPath, walkUp: false);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
            return Resolve(workspaceRoot, walkUp: true);
        return null;
    }

    private static string? Resolve(string path, bool walkUp)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
            return fullPath;

        for (var dir = Directory.Exists(fullPath) ? new DirectoryInfo(fullPath) : null; dir != null; dir = walkUp ? dir.Parent : null)
        {
            var best = dir.EnumerateFiles("*.sln")
                .Concat(dir.EnumerateFiles("*.slnx"))
                .Select(f => (Path: f.FullName, Projects: CountProjects(f.FullName)))
                .OrderByDescending(s => s.Projects)
                .ThenBy(s => s.Path, StringComparer.Ordinal)
                .FirstOrDefault();
            if (best.Path != null)
                return best.Path;
        }

        return null;
    }

    private static int CountProjects(string solutionPath)
    {
        var isSlnx = solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
        return File.ReadLines(solutionPath).Count(line => isSlnx
            ? line.Contains("<Project ", StringComparison.Ordinal)
            : line.StartsWith("Project(", StringComparison.Ordinal));
    }
}
