using DotNetLensDaemon;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Daemon;

public class DaemonLogTests
{
    [Fact]
    public void RollOver_LogAboveLimit_MovesItToOldAndStartsFresh()
    {
        var log = new DaemonLog($"dotnet-lens-test-{Guid.NewGuid():N}");
        var old = log.Path + ".old";
        try
        {
            log.Write(new string('x', 200));
            File.WriteAllText(old, "the previous old log");
            var full = File.ReadAllText(log.Path);

            log.RollOver(maxBytes: 100);
            log.Write("after the rollover");

            File.ReadAllText(old).Should().Be(full, "the old log replaces any previous one");
            File.ReadAllText(log.Path).Should().Contain("after the rollover").And.NotContain(new string('x', 200));
        }
        finally
        {
            File.Delete(log.Path);
            File.Delete(old);
        }
    }

    [Fact]
    public void RollOver_LogAtOrBelowLimit_KeepsIt()
    {
        var log = new DaemonLog($"dotnet-lens-test-{Guid.NewGuid():N}");
        try
        {
            log.Write("short");
            var before = File.ReadAllText(log.Path);

            log.RollOver(maxBytes: new FileInfo(log.Path).Length);

            File.ReadAllText(log.Path).Should().Be(before);
            File.Exists(log.Path + ".old").Should().BeFalse();
        }
        finally
        {
            File.Delete(log.Path);
        }
    }

    [Fact]
    public void RollOver_NoLogOrLockedLog_DoesNotThrow()
    {
        var log = new DaemonLog($"dotnet-lens-test-{Guid.NewGuid():N}");
        try
        {
            var missing = () => log.RollOver(maxBytes: 0);
            missing.Should().NotThrow();

            log.Write("locked");
            using (new FileStream(log.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var locked = () => log.RollOver(maxBytes: 0);
                locked.Should().NotThrow("rolling over is best-effort");
            }

            File.Exists(log.Path).Should().BeTrue();
        }
        finally
        {
            File.Delete(log.Path);
            File.Delete(log.Path + ".old");
        }
    }
}
