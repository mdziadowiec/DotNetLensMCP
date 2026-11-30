using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

public class PipeNamesTests
{
    [Fact]
    public void PipeNames_SamePathDifferentCaseOnWindows_AreEqual()
    {
        if (!OperatingSystem.IsWindows())
            return;

        PipeNames.For(@"C:\Repo\A.sln").Should().Be(PipeNames.For(@"c:\repo\a.sln"));
    }

    [Fact]
    public void PipeNames_RelativeAndFullPath_AreEqual()
    {
        var relative = Path.Combine("some", "dir", "A.sln");

        PipeNames.For(relative).Should().Be(PipeNames.For(Path.GetFullPath(relative)));
    }

    [Fact]
    public void PipeNames_DifferForDifferentServerVersions()
    {
        var path = Path.GetFullPath("A.sln");

        PipeNames.For(path, "1.1.0").Should().NotBe(PipeNames.For(path, "1.1.1"));
    }

    [Fact]
    public void PipeNames_HaveExpectedShape()
    {
        PipeNames.For(Path.GetFullPath("A.sln"))
            .Should().MatchRegex($@"^dotnet-lens-[0-9a-f]{{16}}-c{PipeNames.ContractVersion}-v\d+\.\d+\.\d+$");
    }
}
