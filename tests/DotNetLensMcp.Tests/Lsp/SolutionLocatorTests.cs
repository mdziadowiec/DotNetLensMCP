using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

public sealed class SolutionLocatorTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"dotnet-lens-locator-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Find_ExplicitFile_WinsOverEnvironment()
    {
        var explicitSln = WriteSln("explicit", "Explicit.sln", projects: 1);
        var environmentSln = WriteSln("environment", "Environment.sln", projects: 5);

        SolutionLocator.Find(explicitSln, environmentSln, workspaceRoot: _root).Should().Be(explicitSln);
    }

    [Fact]
    public void Find_DirectoryWithTwoSolutions_PicksMostProjects()
    {
        WriteSln("repo", "Small.sln", projects: 1);
        var large = WriteSln("repo", "Large.slnx", projects: 3, slnx: true);

        SolutionLocator.Find(null, null, Path.Combine(_root, "repo")).Should().Be(large);
    }

    [Fact]
    public void Find_TieOnProjectCount_PicksOrdinalFirst()
    {
        WriteSln("repo", "B.sln", projects: 2);
        var first = WriteSln("repo", "A.sln", projects: 2);

        SolutionLocator.Find(null, Path.Combine(_root, "repo"), null).Should().Be(first);
    }

    [Fact]
    public void Find_NoSolutionInRoot_WalksUpParents()
    {
        var sln = WriteSln("repo", "Repo.sln", projects: 1);
        var nested = Directory.CreateDirectory(Path.Combine(_root, "repo", "src", "app")).FullName;

        SolutionLocator.Find(null, null, nested).Should().Be(sln);
    }

    [Fact]
    public void Find_NothingAnywhere_ReturnsNull()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;

        SolutionLocator.Find(null, null, null).Should().BeNull();
        SolutionLocator.Find(empty, null, null).Should().BeNull("an explicit directory is not walked up");
        SolutionLocator.Find(null, null, Path.Combine(_root, "does-not-exist")).Should().BeNull();
    }

    private string WriteSln(string directory, string name, int projects, bool slnx = false)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, directory)).FullName;
        var path = Path.Combine(dir, name);
        var lines = slnx
            ? ["<Solution>", .. Enumerable.Range(0, projects).Select(i => $"  <Project Path=\"P{i}/P{i}.csproj\" />"), "</Solution>"]
            : Enumerable.Range(0, projects)
                .SelectMany(i => new[] { $"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"P{i}\", \"P{i}\\P{i}.csproj\", \"{{{Guid.NewGuid()}}}\"", "EndProject" })
                .ToArray();
        File.WriteAllLines(path, lines);
        return path;
    }
}
