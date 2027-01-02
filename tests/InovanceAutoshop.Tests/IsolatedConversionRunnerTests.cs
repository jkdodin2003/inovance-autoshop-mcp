using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class IsolatedConversionRunnerTests
{
    [Fact]
    public void ResolveTimeoutMs_UsesDefaultOrPositiveEnvOrExplicit()
    {
        Assert.Equal(300_000, IsolatedConversionRunner.DefaultConvertTimeoutMs);
        Assert.Equal("AUTOSHOP_CONVERT_TIMEOUT_MS", IsolatedConversionRunner.TimeoutEnvVar);
        Assert.Equal("__convert_ladder_inplace_raw", IsolatedConversionRunner.RawActionName);

        Assert.Equal(IsolatedConversionRunner.DefaultConvertTimeoutMs, IsolatedConversionRunner.ResolveTimeoutMs(null, null));
        Assert.Equal(IsolatedConversionRunner.DefaultConvertTimeoutMs, IsolatedConversionRunner.ResolveTimeoutMs(null, ""));
        Assert.Equal(IsolatedConversionRunner.DefaultConvertTimeoutMs, IsolatedConversionRunner.ResolveTimeoutMs(null, "0"));
        Assert.Equal(IsolatedConversionRunner.DefaultConvertTimeoutMs, IsolatedConversionRunner.ResolveTimeoutMs(null, "-5"));
        Assert.Equal(IsolatedConversionRunner.DefaultConvertTimeoutMs, IsolatedConversionRunner.ResolveTimeoutMs(null, "oops"));
        Assert.Equal(2_500, IsolatedConversionRunner.ResolveTimeoutMs(null, "2500"));
        Assert.Equal(2_500, IsolatedConversionRunner.ResolveTimeoutMs(null, " 2500 "));
        Assert.Equal(700, IsolatedConversionRunner.ResolveTimeoutMs(700, "2500"));
    }

    [SkippableFact]
    public void Run_Timeout_KillsHangingChild_AndReturnsEConversionTimeout()
    {
        string workerExe = Path.Combine(McpTestHost.RepoRoot, "src", "InovanceAutoshop.Worker", "bin", "Release", "net8.0-windows", "InovanceAutoshop.Worker.exe");
        Skip.IfNot(File.Exists(workerExe), "Release worker exe not found; build the solution first.");

        using var argsDoc = JsonDocument.Parse("{}");
        // The child performs the normal native engine initialization (few seconds at most) and then
        // hangs inside the raw conversion action; the 9000 ms hard timeout must kill it.
        JsonObject result = IsolatedConversionRunner.Run(
            autoShopDir: null,
            argsDoc.RootElement.Clone(),
            timeoutMs: 9000,
            explicitWorkerPath: workerExe,
            faultOverride: "hang_convert_child");

        bool ok = result["ok"] is JsonValue okVal && okVal.TryGetValue<bool>(out bool b) && b;
        string? errCode = result["errorCode"]?.GetValue<string>();
        string errText = result["error"]?.GetValue<string>() ?? "";
        if (errCode == "E_CONVERSION_ISOLATION_FAILED" ||
            (errCode == "E_CONVERSION_WORKER_EXITED" && errText.Contains("exited before READY", StringComparison.Ordinal)))
        {
            Skip.If(true, "Live worker/AutoShop unavailable for isolated conversion test: " + errText);
            return;
        }

        Assert.False(ok);
        Assert.Equal("E_CONVERSION_TIMEOUT", errCode);
        Assert.Contains("E_CONVERSION_TIMEOUT", result["error"]?.GetValue<string>() ?? "");
        Assert.Contains("No source file was modified", result["error"]?.GetValue<string>() ?? "");

        JsonNode? workerInfo = result["conversionWorker"];
        int? pid = workerInfo?["pid"]?.GetValue<int>();
        Assert.NotNull(pid);
        Assert.True(workerInfo?["reclaimed"]?.GetValue<bool>() == true);

        bool gone = false;
        try
        {
            using Process? leftover = Process.GetProcessById(pid!.Value);
            gone = leftover.HasExited || leftover.WaitForExit(2000);
        }
        catch (ArgumentException)
        {
            gone = true;
        }
        Assert.True(gone, "timed-out isolated conversion child process is still running");
    }

    [SkippableFact]
    public void Run_ChildCrash_ReturnsEConversionWorkerExited_AndReapsProcess()
    {
        string workerExe = Path.Combine(McpTestHost.RepoRoot, "src", "InovanceAutoshop.Worker", "bin", "Release", "net8.0-windows", "InovanceAutoshop.Worker.exe");
        Skip.IfNot(File.Exists(workerExe), "Release worker exe not found; build the solution first.");

        using var argsDoc = JsonDocument.Parse("{}");
        JsonObject result = IsolatedConversionRunner.Run(
            autoShopDir: null,
            argsDoc.RootElement.Clone(),
            timeoutMs: 30_000,
            explicitWorkerPath: workerExe,
            faultOverride: "exit_convert_child");

        string? errCode = result["errorCode"]?.GetValue<string>();
        string errText = result["error"]?.GetValue<string>() ?? "";
        if (errCode == "E_CONVERSION_ISOLATION_FAILED" ||
            (errCode == "E_CONVERSION_WORKER_EXITED" && errText.Contains("exited before READY", StringComparison.Ordinal)))
        {
            Skip.If(true, "Live worker/AutoShop unavailable for isolated conversion test: " + errText);
            return;
        }

        Assert.Equal("E_CONVERSION_WORKER_EXITED", errCode);
        Assert.Contains("E_CONVERSION_WORKER_EXITED", result["error"]?.GetValue<string>() ?? "");
        int? pid = result["conversionWorker"]?["pid"]?.GetValue<int>();
        Assert.NotNull(pid);
        bool gone = false;
        try
        {
            using Process? leftover = Process.GetProcessById(pid!.Value);
            gone = leftover.HasExited || leftover.WaitForExit(2000);
        }
        catch (ArgumentException)
        {
            gone = true;
        }
        Assert.True(gone, "crashed isolated conversion child process is still running");
    }
}
