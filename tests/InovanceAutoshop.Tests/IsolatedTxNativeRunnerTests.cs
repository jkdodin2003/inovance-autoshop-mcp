using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class IsolatedTxNativeRunnerTests
{
    [Fact]
    public void Constants_And_TimeoutResolution_MatchContract()
    {
        Assert.Equal("__tx_native_tasks_raw", IsolatedTxNativeRunner.RawActionName);
        Assert.Equal("__tx_ops_raw", IsolatedTxNativeRunner.RawOpsActionName);
        Assert.Equal("AUTOSHOP_TX_NATIVE_TIMEOUT_MS", IsolatedTxNativeRunner.TimeoutEnvVar);
        Assert.Equal(300_000, IsolatedTxNativeRunner.DefaultTimeoutMs);
        Assert.NotEqual(IsolatedConversionRunner.RawActionName, IsolatedTxNativeRunner.RawActionName);
        Assert.NotEqual(IsolatedConversionRunner.RawActionName, IsolatedTxNativeRunner.RawOpsActionName);

        Assert.Equal(300_000, IsolatedTxNativeRunner.ResolveTimeoutMs());
        Assert.Equal(12_345, IsolatedTxNativeRunner.ResolveTimeoutMs(12_345));
        Assert.Equal(1, IsolatedTxNativeRunner.ResolveTimeoutMs(1));
        Assert.Equal(300_000, IsolatedTxNativeRunner.ResolveTimeoutMs(0));
        Assert.Equal(300_000, IsolatedTxNativeRunner.ResolveTimeoutMs(-1));
    }
}
