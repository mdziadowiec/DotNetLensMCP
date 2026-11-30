namespace DotNetLensMcp.Tests.Lsp;

/// <summary>
/// Absolute paths into the MixedSample fixture solution: a C# project that references a VB.NET project.
/// </summary>
internal static class MixedSamplePaths
{
    private static readonly string Root = Path.Combine(FindRepoRoot(), "tests", "DotNetLensMcp.Tests", "TestSolutions", "MixedSample");

    public static string SolutionPath { get; } = Path.Combine(Root, "MixedSample.sln");

    public static string TestServiceVb { get; } = Path.Combine(Root, "VbNetSample", "TestService.vb");

    public static string Class1Cs { get; } = Path.Combine(Root, "CsSample", "Class1.cs");

    /// <summary>The C# file that calls into the VB.NET project.</summary>
    public static string VbConsumerCs { get; } = Path.Combine(Root, "CsSample", "VbConsumer.cs");

    /// <summary>
    /// Copies the solution and its sources, without <c>bin</c> and <c>obj</c>, to a new folder
    /// under the temp directory, for tests that write files. The caller deletes the folder.
    /// </summary>
    /// <returns>The new folder; the solution is <c>MixedSample.sln</c> in it.</returns>
    public static string CopyToTemp()
    {
        var target = Path.Combine(Path.GetTempPath(), $"dotnet-lens-test-{Guid.NewGuid():N}");
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Root, file);
            var directories = relative.Split(Path.DirectorySeparatorChar).SkipLast(1);
            if (directories.Any(d => d is "bin" or "obj"))
                continue;

            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        return target;
    }

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "DotNetLensMcp.sln")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new InvalidOperationException("Could not find DotNetLensMcp.sln");
    }
}
