using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker;

/// <summary>
/// Shared one-shot child-process lifecycle for isolated native tasks: READY handshake, a single
/// REQ/RES round trip, stderr capture, hard-timeout kill-tree and exit-code reporting.
///
/// The pre-existing <see cref="IsolatedConversionRunner"/> and <see cref="IsolatedTxNativeRunner"/>
/// keep their own lifecycle copies to avoid regressing their gated tests; new isolated tasks should
/// delegate to this common lifecycle instead of copying another kill/handshake implementation.
/// Only the PID / process tree this process created is reclaimed; AutoShop GUI processes are never
/// targeted by name.
/// </summary>
internal static class IsolatedRunnerCommon
{
    public sealed class OneShotOptions
    {
        public required string RawAction { get; init; }
        public required string ToolAction { get; init; }
        public int DefaultTimeoutMs { get; init; } = 180_000;
        public string? TimeoutEnvVar { get; init; }
        public required string IsolationErrorCode { get; init; }
        public required string WorkerExitedErrorCode { get; init; }
        public required string TimeoutErrorCode { get; init; }
        public required string WorkerInfoKey { get; init; }
        public required string WorkerStderrKey { get; init; }
    }

    public static int ResolveTimeoutMs(OneShotOptions opts, int? explicitTimeoutMs)
    {
        if (explicitTimeoutMs is > 0) return explicitTimeoutMs.Value;
        if (!string.IsNullOrWhiteSpace(opts.TimeoutEnvVar) &&
            int.TryParse(Environment.GetEnvironmentVariable(opts.TimeoutEnvVar)?.Trim(), out int ms) && ms > 0)
        {
            return ms;
        }
        return opts.DefaultTimeoutMs;
    }

    public static JsonObject Run(OneShotOptions opts, string? autoShopDir, JsonObject args, int? timeoutMs = null, string? explicitWorkerPath = null)
        => RunAsync(opts, autoShopDir, args, timeoutMs, explicitWorkerPath).GetAwaiter().GetResult();

    private static async Task<JsonObject> RunAsync(
        OneShotOptions opts,
        string? autoShopDir,
        JsonObject args,
        int? timeoutMs,
        string? explicitWorkerPath)
    {
        int effectiveTimeout = ResolveTimeoutMs(opts, timeoutMs);
        string workerExe;
        try
        {
            workerExe = IsolatedConversionRunner.ResolveWorkerExecutablePath(explicitWorkerPath);
        }
        catch (Exception ex)
        {
            return ErrorResult(opts, opts.IsolationErrorCode, "cannot start isolated worker: " + ex.Message,
                null, effectiveTimeout, 0, null);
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
                return ErrorResult(opts, opts.IsolationErrorCode, "Process.Start returned null for isolated worker.",
                    null, effectiveTimeout, sw.ElapsedMilliseconds, null);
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

            // 1) READY handshake (bounded by the same hard timeout).
            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                    return ErrorResult(opts, opts.WorkerExitedErrorCode,
                        $"isolated worker exited before READY (exitCode={SafeExitCode(proc)}).",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                int idx = line.IndexOf("@@AUTOSHOP_READY@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_READY@@".Length)..].Trim()));
                using var readyDoc = JsonDocument.Parse(json);
                if (readyDoc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                {
                    string err = readyDoc.RootElement.TryGetProperty("error", out var ep)
                        ? ep.GetString() ?? "isolated worker initialization failed"
                        : "isolated worker initialization failed";
                    return ErrorResult(opts, opts.IsolationErrorCode, err,
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                break;
            }

            // 2) Send exactly one raw request (bypasses the transaction wrapper in the child).
            var reqObj = new JsonObject
            {
                ["action"] = opts.RawAction,
                ["args"] = args.DeepClone()
            };
            await stdin.WriteLineAsync("@@AUTOSHOP_REQ@@" + Convert.ToBase64String(Encoding.UTF8.GetBytes(reqObj.ToJsonString())));
            await stdin.FlushAsync();

            // 3) Read the single response (bounded by the hard timeout).
            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                    return ErrorResult(opts, opts.WorkerExitedErrorCode,
                        $"isolated worker terminated before returning a result (exitCode={SafeExitCode(proc)}).",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                int idx = line.IndexOf("@@AUTOSHOP_RES@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string resJson = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_RES@@".Length)..].Trim()));
                JsonNode? parsed = JsonNode.Parse(resJson);
                if (parsed is not JsonObject result)
                    return ErrorResult(opts, opts.IsolationErrorCode, "isolated worker returned a non-object JSON response.",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                result[opts.WorkerInfoKey] = WorkerInfo(childPid, effectiveTimeout, sw.ElapsedMilliseconds, true);
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            KillTree(proc);
            return ErrorResult(opts, opts.TimeoutErrorCode,
                $"isolated worker did not finish '{opts.ToolAction}' within {effectiveTimeout} ms; the child process was terminated.",
                childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
        }
        catch (Exception ex)
        {
            KillTree(proc);
            return ErrorResult(opts, opts.IsolationErrorCode, "isolated worker failed: " + ex.Message,
                childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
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

    // `reclaimed` means the one-shot child reclamation flow has been scheduled/executed by the
    // finally block (send EXIT, wait 1500 ms, otherwise KillTree; then dispose streams/process).
    // On the success path it is attached before the response returns, so it does NOT mean the child
    // had already exited at response time. `cleanupPolicy` records that lifecycle explicitly.
    private static JsonObject WorkerInfo(int? pid, int timeoutMs, long elapsedMs, bool reclaimed) => new()
    {
        ["mode"] = "one-shot-child",
        ["pid"] = pid,
        ["timeoutMs"] = timeoutMs,
        ["elapsedMs"] = elapsedMs,
        ["reclaimed"] = reclaimed,
        ["cleanupPolicy"] = "one_shot_exit_or_kill_tree"
    };

    private static JsonObject ErrorResult(
        OneShotOptions opts, string code, string message, int? pid, int timeoutMs, long elapsedMs, string? stderrDetail)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["action"] = opts.ToolAction,
            ["errorCode"] = code,
            ["error"] = message,
            [opts.WorkerInfoKey] = WorkerInfo(pid, timeoutMs, elapsedMs, true)
        };
        if (!string.IsNullOrWhiteSpace(stderrDetail)) obj[opts.WorkerStderrKey] = stderrDetail;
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
