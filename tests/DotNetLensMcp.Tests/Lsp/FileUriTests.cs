using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

public class FileUriTests
{
    [Fact]
    public void ToLocalPath_EncodedColonLowerDrive_DecodesToWindowsPath()
    {
        if (!OperatingSystem.IsWindows())
            return;

        FileUri.ToLocalPath("file:///d%3A/Repo/A.vb")
            .Should().BeEquivalentTo(@"d:\Repo\A.vb");
    }

    [Fact]
    public void FromLocalPath_ThenToLocalPath_RoundTrips()
    {
        var path = Path.Combine(Path.GetTempPath(), "dir with space", "C# file#1.vb");

        var uri = FileUri.FromLocalPath(path);

        uri.Should().StartWith("file:///");
        uri.Should().NotContain(" ");
        FileUri.ToLocalPath(uri).Should().Be(Path.GetFullPath(path));
    }
}
