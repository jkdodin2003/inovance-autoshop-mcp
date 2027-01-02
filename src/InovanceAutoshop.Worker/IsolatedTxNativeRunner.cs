using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker;

/// <summary>
/// Runs the transaction layer's native verification / semantic-diff / compile tasks in a dedicated
/// one-shot Worker process. Native project sessions opened by ReadProjectModel/RunNativeCompileCore
/// are not fully reclaimed inside the long-lived parent worker on AutoShop 4.12 (measured +35 MB and
/// +36 handles per prepare_edit call), so the child exits after returning its JSON result and the OS
/// reclaims all native memory and handles. The parent still owns staging copies, plan storage and
/// commits; this runner only computes read-only task results.
/// </summary>
internal static class IsolatedTxNativeRunner
{
    public const string RawActionName = "__tx_native_tasks_raw";
    public const string RawOpsActionName = "__tx_ops_raw";
    public const int DefaultTimeoutMs = 300_000;
    public const string TimeoutEnvVar = "AUTOSHOP_TX_NATIVE_TIMEOUT_MS";

    public static int ResolveTimeoutMs(int? explicitTimeoutMs = null)
    {
        if (explicitTimeoutMs is > 0) return explicitTimeoutMs.Value;
        if (int.TryParse(Environment.GetEnvironmentVariable(TimeoutEnvVar)?.Trim(), out int ms) && ms > 0) return ms;
        return DefaultTimeoutMs;
    }

    public static JsonObject Run(string? autoShopDir, JsonElement args, int? timeoutMs = null, string? explicitWorkerPath = null)
        => RunCoreAsync(RawActionName, autoShopDir, args, timeoutMs, explicitWorkerPath).GetAwaiter().GetResult();

    public static JsonObject RunOps(string? autoShopDir, JsonElement args, int? timeoutMs = null, string? explicitWorkerPath = null)
        => RunCoreAsync(RawOpsActionName, autoShopDir, args, timeoutMs, explicitWorkerPath).GetAwaiter().GetResult();

    private static async Task<JsonObject> RunCoreAsync(string rawAction, string? autoShopDir, JsonElement args, int? timeoutMs, string? explicitWorkerPath)
    {
        int effectiveTimeout = ResolveTimeoutMs(timeoutMs);
        string workerExe;
        try
        {
            workerExe = IsolatedConversionRunner.ResolveWorkerExecutablePath(explicitWorkerPath);
        }
        catch (Exception ex)
        {
            return ErrorResult("E_TX_NATIVE_ISOLATION_FAILED",
                "cannot start isolated native-task worker: " + ex.Message, null, effectiveTimeout, 0, null);
        }

        Process? proc = null;
        StreamWriter? stdin = null;
        StreamReader? stdoutReader = null;
        StreamReader? stderrReader = null;
        Task? stderrTask = null;
        var stderr = new StringBuilder();
        var sw = Stopwatch.StartNew();
        int? childPid = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = workerExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("--parent-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            if (!string.IsNullOrWhiteSpace(autoShopDir))
            {
                psi.ArgumentList.Add("--autoshop-dir");
                psi.ArgumentList.Add(autoShopDir);
            }

            proc = Process.Start(psi);
            if (proc == null)
                return ErrorResult("E_TX_NATIVE_ISOLATION_FAILED", "Process.Start returned null for isolated native-task worker.", null, effectiveTimeout, sw.ElapsedMilliseconds, null);
            childPid = proc.Id;

            stderrReader = proc.StandardError;
            stdoutReader = proc.StandardOutput;
            stderrTask = Task.Run(async () =>
            {
                try
                {
                    while (await stderrReader.ReadLineAsync() is { } errLine)
                    {
                        lock (stderr)
                        {
                            if (stderr.Length < 4000) stderr.AppendLine(errLine);
                        }
                    }
                }
                catch { }
            });

            stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            StreamReader stdout = stdoutReader;
            using var cts = new CancellationTokenSource(effectiveTimeout);

            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                    return ErrorResult("E_TX_NATIVE_WORKER_EXITED",
                        $"isolated native-task worker exited before READY (exitCode={SafeExitCode(proc)}).", childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                int idx = line.IndexOf("@@AUTOSHOP_READY@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_READY@@".Length)..].Trim()));
                using var readyDoc = JsonDocument.Parse(json);
                if (readyDoc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                {
                    string err = readyDoc.RootElement.TryGetProperty("error", out var ep)
                        ? ep.GetString() ?? "isolated native-task worker initialization failed"
                        : "isolated native-task worker initialization failed";
                    return ErrorResult("E_TX_NATIVE_ISOLATION_FAILED", err, childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                break;
            }

            var reqObj = new JsonObject
            {
                ["action"] = rawAction,
                ["args"] = args.ValueKind == JsonValueKind.Object ? JsonNode.Parse(args.GetRawText()) : new JsonObject()
            };
            await stdin.WriteLineAsync("@@AUTOSHOP_REQ@@" + Convert.ToBase64String(Encoding.UTF8.GetBytes(reqObj.ToJsonString())));
            await stdin.FlushAsync();

            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                    return ErrorResult("E_TX_NATIVE_WORKER_EXITED",
                        $"isolated native-task worker terminated before returning a result (exitCode={SafeExitCode(proc)}).", childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                int idx = line.IndexOf("@@AUTOSHOP_RES@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string resJson = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_RES@@".Length)..].Trim()));
                JsonNode? parsed = JsonNode.Parse(resJson);
                if (parsed is not JsonObject result)
                    return ErrorResult("E_TX_NATIVE_ISOLATION_FAILED", "isolated native-task worker returned a non-object JSON response.", childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                result["nativeTasksWorker"] = WorkerInfo(childPid, effectiveTimeout, sw.ElapsedMilliseconds, true);
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            KillTree(proc);
            return ErrorResult("E_TX_NATIVE_TIMEOUT",
                $"isolated native-task worker did not finish within {effectiveTimeout} ms; child terminated.", childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
        }
        catch (Exception ex)
        {
            KillTree(proc);
            return ErrorResult("E_TX_NATIVE_ISOLATION_FAILED", "isolated native-task worker failed: " + ex.Message, childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
        }
        finally
        {
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        try { stdin?.WriteLine("EXIT"); stdin?.Flush(); } catch { }
                        if (!proc.WaitForExit(1500)) KillTree(proc);
                        else { try { proc.WaitForExit(500); } catch { } }
                    }
                }
                catch { KillTree(proc); }
                finally
                {
                    try { stdin?.Dispose(); } catch { }
                    try { stdoutReader?.Dispose(); } catch { }
                    try { stderrReader?.Dispose(); } catch { }
                    try { stderrTask?.Wait(500); } catch { }
                    try { proc.Dispose(); } catch { }
                }
            }
        }
    }

    private static JsonObject WorkerInfo(int? pid, int timeoutMs, long elapsedMs, bool reclaimed) => new()
    {
        ["mode"] = "one-shot-child",
        ["pid"] = pid,
        ["timeoutMs"] = timeoutMs,
        ["elapsedMs"] = elapsedMs,
        ["reclaimed"] = reclaimed
    };

    private static JsonObject ErrorResult(string code, string message, int? pid, int timeoutMs, long elapsedMs, string? stderrDetail)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["code"] = code,
            ["error"] = message,
            ["nativeTasksWorker"] = WorkerInfo(pid, timeoutMs, elapsedMs, true)
        };
        if (!string.IsNullOrWhiteSpace(stderrDetail)) obj["nativeTasksWorkerStderr"] = stderrDetail;
        return obj;
    }

    private static void KillTree(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(3000); } catch { }
            }
        }
        catch { }
    }

    private static string? SafeExitCode(Process proc)
    {
        try { return proc.HasExited ? proc.ExitCode.ToString() : "running"; }
        catch { return "unknown"; }
    }

    private static string? Snapshot(StringBuilder sb)
    {
        lock (sb)
        {
            string s = sb.ToString().Trim();
            return s.Length == 0 ? null : s;
        }
    }

    private static async Task<string?> ReadLineWithCancellationAsync(StreamReader reader, CancellationToken ct)
    {
        var readTask = reader.ReadLineAsync();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        var completed = await Task.WhenAny(readTask, tcs.Task);
        if (completed == tcs.Task)
        {
            _ = readTask.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
        }
        return await readTask;
    }
}
