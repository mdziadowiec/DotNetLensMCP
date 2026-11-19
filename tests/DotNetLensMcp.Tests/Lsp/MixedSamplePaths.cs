namespace DotNetLensMcp.Tests.Lsp;

/// <summary>
/// Absolute paths into the MixedSample fixture solution (one C# and one VB.NET project).
/// </summary>
internal static class MixedSamplePaths
{
    private static readonly string Root = Path.Combine(FindRepoRoot(), "tests", "DotNetLensMcp.Tests", "TestSolutions", "MixedSample");

    public static string SolutionPath { get; } = Path.Combine(Root, "MixedSample.sln");

    public static string TestServiceVb { get; } = Path.Combine(Root, "VbNetSample", "TestService.vb");

    public static string Class1Cs { get; } = Path.Combine(Root, "CsSample", "Class1.cs");

    private static string FindRepoRoot()
    {
        var dir = Directory.GetCurrentDirectory();
        while (dir != null && !File.Exists(Path.Combine(dir, "DotNetLensMcp.sln")))
            dir = Directory.GetParent(dir)?.FullName;
        return dir ?? throw new InvalidOperationException("Could not find DotNetLensMcp.sln");
    }
}
