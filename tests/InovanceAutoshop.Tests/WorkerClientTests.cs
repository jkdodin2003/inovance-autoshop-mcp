using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InovanceAutoshop.McpServer;
using Xunit;

namespace InovanceAutoshop.Tests;

public class WorkerClientTests
{
    [Fact]
    public void ResolveCallTimeoutMs_UsesDefaultOrPositiveEnvOrExplicit()
    {
        Assert.Equal(WorkerClient.DefaultCallTimeoutMs, WorkerClient.ResolveCallTimeoutMs(null, null));
        Assert.Equal(180_000, WorkerClient.ResolveCallTimeoutMs(null, null));
        Assert.Equal(5_000, WorkerClient.ResolveCallTimeoutMs(null, "5000"));
        Assert.Equal(5_000, WorkerClient.ResolveCallTimeoutMs(null, " 5000 "));
        Assert.Equal(WorkerClient.DefaultCallTimeoutMs, WorkerClient.ResolveCallTimeoutMs(null, "0"));
        Assert.Equal(WorkerClient.DefaultCallTimeoutMs, WorkerClient.ResolveCallTimeoutMs(null, "-3"));
        Assert.Equal(WorkerClient.DefaultCallTimeoutMs, WorkerClient.ResolveCallTimeoutMs(null, "abc"));
        Assert.Equal(1_234, WorkerClient.ResolveCallTimeoutMs(1234, "5000"));
        Assert.Equal("AUTOSHOP_WORKER_TIMEOUT_MS", WorkerClient.CallTimeoutEnvVar);

        string? oldConvertEnv = Environment.GetEnvironmentVariable(WorkerClient.ConvertTimeoutEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(WorkerClient.ConvertTimeoutEnvVar, null);
            Assert.Equal(WorkerClient.DefaultCallTimeoutMs, WorkerClient.ResolveCallTimeoutMsForAction(null, null, null));
            Assert.Equal(WorkerClient.DefaultConvertCallTimeoutMs, WorkerClient.ResolveCallTimeoutMsForAction("convert_ladder_inplace", null, null));
            Assert.Equal(180_000, WorkerClient.ResolveCallTimeoutMsForAction("convert_ladder_inplace", null, "180000"));
            Environment.SetEnvironmentVariable(WorkerClient.ConvertTimeoutEnvVar, "45000");
            Assert.Equal(105_000, WorkerClient.ResolveCallTimeoutMsForAction("convert_ladder_inplace", null, null));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WorkerClient.ConvertTimeoutEnvVar, oldConvertEnv);
        }
    }

    [SkippableFact]
    public async Task CallTimeout_KillsHangingWorkerAndNextCallStartsFreshWorker()
    {
        string workerExe = Path.Combine(McpTestHost.RepoRoot, "src", "InovanceAutoshop.Worker", "bin", "Release", "net8.0-windows", "InovanceAutoshop.Worker.exe");
        Skip.IfNot(File.Exists(workerExe), "Release worker exe not found; build the solution first.");

        using var client = new WorkerClient(null, workerExe);
        using var emptyDoc = JsonDocument.Parse("{}");
        JsonElement args = emptyDoc.RootElement.Clone();

        JsonElement first;
        try
        {
            first = await client.CallAsync("doctor", args, timeoutMs: 60_000);
        }
        catch (InvalidOperationException ex)
        {
            Skip.If(true, "Live worker unavailable (AutoShop/runtime missing): " + ex.Message);
            return;
        }
        Assert.True(first.TryGetProperty("ok", out var ok) && ok.GetBoolean());
        int? firstPid = client.CurrentWorkerPid;
        Assert.NotNull(firstPid);

        // Suspend the worker process so it is deterministically unable to answer (simulates a hung
        // native call) and make sure the abandoned worker can never leak if the assertion fails.
        IntPtr hOld = OpenProcess(ProcessSuspendResume, false, firstPid!.Value);
        Skip.If(hOld == IntPtr.Zero, "OpenProcess(PROCESS_SUSPEND_RESUME) failed; cannot simulate a hung worker.");
        try
        {
            Assert.Equal(0, NtSuspendProcess(hOld));

            var timeout = await Assert.ThrowsAsync<WorkerTimeoutException>(
                () => client.CallAsync("doctor", args, timeoutMs: 300));
            Assert.Contains("E_WORKER_TIMEOUT", timeout.Message);
            Assert.Null(client.CurrentWorkerPid);

            // The killed worker must be gone, not merely disconnected.
            bool oldGone = false;
            try
            {
                using Process? oldProc = Process.GetProcessById(firstPid.Value);
                oldGone = oldProc.WaitForExit(3000);
            }
            catch (ArgumentException)
            {
                oldGone = true; // already exited and reaped
            }
            Assert.True(oldGone, "timed-out worker process is still running");

            // The same client must recover by starting a brand-new worker on the next call.
            JsonElement second = await client.CallAsync("doctor", args, timeoutMs: 60_000);
            Assert.True(second.TryGetProperty("ok", out var ok2) && ok2.GetBoolean());
            int? secondPid = client.CurrentWorkerPid;
            Assert.NotNull(secondPid);
            Assert.NotEqual(firstPid, secondPid);
        }
        finally
        {
            try
            {
                using Process? leftover = Process.GetProcessById(firstPid.Value);
                if (!leftover.HasExited) leftover.Kill(entireProcessTree: true);
            }
            catch { }
            try { CloseHandle(hOld); } catch { }
        }
    }

    private const uint ProcessSuspendResume = 0x0800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);
}
