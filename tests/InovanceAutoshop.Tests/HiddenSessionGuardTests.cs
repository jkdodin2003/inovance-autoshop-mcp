using System.IO;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class HiddenSessionGuardTests
{
    [Fact]
    public void ProjectLease_RejectsSecondSessionOnSamePathUntilReleased()
    {
        string dir = Path.Combine(Path.GetTempPath(), "inovance_hidden_guard_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string hcp = Path.Combine(dir, "HmiFixture.HCP");
            File.WriteAllText(hcp, "fixture");

            Assert.True(HiddenProjectLease.TryAcquire(hcp, out HiddenProjectLease? first, out string? err1));
            Assert.NotNull(first);
            Assert.Null(err1);

            Assert.False(HiddenProjectLease.TryAcquire(hcp, out HiddenProjectLease? second, out string? err2));
            Assert.Null(second);
            Assert.NotNull(err2);
            Assert.Contains("E_PROJECT_IN_USE", err2);
            Assert.Contains("already in use", err2);

            string alias = Path.Combine(dir.ToUpperInvariant(), "hmifixture.hcp");
            Assert.False(HiddenProjectLease.TryAcquire(alias, out HiddenProjectLease? secondAlias, out string? errAlias));
            Assert.Null(secondAlias);
            Assert.Contains("E_PROJECT_IN_USE", errAlias);

            first!.Dispose();
            first.Dispose();

            Assert.True(HiddenProjectLease.TryAcquire(hcp, out HiddenProjectLease? third, out string? err3));
            Assert.NotNull(third);
            Assert.Null(err3);
            third!.Dispose();

            string other = Path.Combine(dir, "Other.hcp");
            Assert.True(HiddenProjectLease.TryAcquire(hcp, out HiddenProjectLease? a, out _));
            Assert.True(HiddenProjectLease.TryAcquire(other, out HiddenProjectLease? b, out _));
            Assert.NotNull(a);
            Assert.NotNull(b);
            b!.Dispose();
            a!.Dispose();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildStartupWarnings_ReportsPreexistingAndRaceButExcludesOwnedAndWindowless()
    {
        var pre = new List<HiddenAutoShopProcess>
        {
            new(10, "AutoShop V4.12.0.3", HasWindow: true),
            new(11, "hidden-auto", HasWindow: false)
        };
        var post = new List<HiddenAutoShopProcess>
        {
            new(10, "AutoShop V4.12.0.3", HasWindow: true),
            new(11, "hidden-auto", HasWindow: false),
            new(12, "new foreground", HasWindow: true),
            new(20, "no window", HasWindow: false),
            new(30, "owned", HasWindow: true)
        };

        List<string> warnings = HiddenSessionGuard.BuildStartupWarnings(pre, post, ownedPid: 30);

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.StartsWith("Preexisting foreground AutoShop observed") && w.Contains("10:AutoShop V4.12.0.3"));
        Assert.Contains(warnings, w => w.StartsWith("Startup race") && w.Contains("12:new foreground"));
        Assert.DoesNotContain(warnings, w => w.Contains(":11:"));
        Assert.DoesNotContain(warnings, w => w.Contains(":20:"));
        Assert.DoesNotContain(warnings, w => w.Contains(":30:"));
    }

    [Fact]
    public void SnapshotAutoShops_ReturnsEmptyWhenEnumeratorThrows()
    {
        List<HiddenAutoShopProcess> snap = HiddenSessionGuard.SnapshotAutoShops(
            () => throw new InvalidOperationException("boom"));
        Assert.Empty(snap);

        List<HiddenAutoShopProcess> one = HiddenSessionGuard.SnapshotAutoShops(
            () => new[] { new HiddenAutoShopProcess(42, "fg", true) });
        Assert.Single(one);
        Assert.Equal(42, one[0].Pid);
    }

    [Fact]
    public void Registry_CleanupAllInvokesOnceAndDisposeUnregisters()
    {
        int firstCount = 0;
        int secondCount = 0;
        IDisposable reg1 = HiddenSessionRegistry.Register(() => Interlocked.Increment(ref firstCount));
        IDisposable reg2 = HiddenSessionRegistry.Register(() => Interlocked.Increment(ref secondCount));

        try
        {
            Assert.True(HiddenSessionRegistry.CleanupAll() >= 1);
            Assert.Equal(1, Volatile.Read(ref firstCount));
            Assert.Equal(1, Volatile.Read(ref secondCount));

            HiddenSessionRegistry.CleanupAll();
            Assert.Equal(1, Volatile.Read(ref firstCount));
            Assert.Equal(1, Volatile.Read(ref secondCount));
        }
        finally
        {
            reg1.Dispose();
            reg2.Dispose();
        }

        int disposedCount = 0;
        IDisposable reg3 = HiddenSessionRegistry.Register(() => Interlocked.Increment(ref disposedCount));
        reg3.Dispose();
        HiddenSessionRegistry.CleanupAll();
        Assert.Equal(0, Volatile.Read(ref disposedCount));
    }

    [Fact]
    public void Registry_CleanupAllContinuesAfterThrowingCallback()
    {
        int afterThrow = 0;
        IDisposable regThrow = HiddenSessionRegistry.Register(() => throw new InvalidOperationException("boom"));
        IDisposable regNext = HiddenSessionRegistry.Register(() => Interlocked.Increment(ref afterThrow));
        try
        {
            HiddenSessionRegistry.CleanupAll();
            Assert.Equal(1, Volatile.Read(ref afterThrow));
        }
        finally
        {
            regThrow.Dispose();
            regNext.Dispose();
        }
    }
}
