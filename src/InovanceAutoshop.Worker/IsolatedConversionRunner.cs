using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker;

/// <summary>
/// Runs one convert_ladder_inplace invocation in a dedicated one-shot Worker process.
/// Native ladder conversion objects (pIl / pHelper / pProbe) are never freed inside the long-lived
/// worker: the child exits after the call (or is killed on the hard timeout), so the OS reclaims
/// all native memory and handles. The parent transaction layer keeps operating on its staging clone
/// and only commits after the child returns a successful result.
/// </summary>
internal static class IsolatedConversionRunner
{
    public const string RawActionName = "__convert_ladder_inplace_raw";
    public const string ToolActionName = "convert_ladder_inplace";
    public const int DefaultConvertTimeoutMs = 300_000;
    public const string TimeoutEnvVar = "AUTOSHOP_CONVERT_TIMEOUT_MS";
    internal const string GuardTempEnvVar = "INOVANCE_MCP_GUARD_TMP";

    public static int ResolveTimeoutMs(int? explicitTimeoutMs = null, string? envValue = null)
    {
        if (explicitTimeoutMs is > 0) return explicitTimeoutMs.Value;
        string? env = envValue ?? Environment.GetEnvironmentVariable(TimeoutEnvVar);
        if (int.TryParse(env?.Trim(), out int ms) && ms > 0) return ms;
        return DefaultConvertTimeoutMs;
    }

    public static string ResolveWorkerExecutablePath(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
            candidates.Add(explicitPath!);

        string? envWorker = Environment.GetEnvironmentVariable("INOVANCE_AUTOSHOP_WORKER_EXE");
        if (!string.IsNullOrWhiteSpace(envWorker))
            candidates.Add(envWorker!);

        // Only reuse the current executable when we ARE the Worker host (never testhost/dotnet).
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileName(processPath), "InovanceAutoshop.Worker.exe", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(processPath!);
        }

        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "InovanceAutoshop.Worker.exe"));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..",
            "src", "InovanceAutoshop.Worker", "bin", "Release", "net8.0-windows", "InovanceAutoshop.Worker.exe")));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..",
            "src", "InovanceAutoshop.Worker", "bin", "Debug", "net8.0-windows", "InovanceAutoshop.Worker.exe")));

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        throw new FileNotFoundException(
            "InovanceAutoshop.Worker.exe not found for isolated conversion. Build the solution first or set INOVANCE_AUTOSHOP_WORKER_EXE.");
    }

    public static JsonObject Run(
        string? autoShopDir,
        JsonElement args,
        int? timeoutMs = null,
        string? explicitWorkerPath = null,
        string? faultOverride = null)
        => RunAsync(autoShopDir, args, timeoutMs, explicitWorkerPath, faultOverride).GetAwaiter().GetResult();

    private static async Task<JsonObject> RunAsync(
        string? autoShopDir,
        JsonElement args,
        int? timeoutMs,
        string? explicitWorkerPath,
        string? faultOverride)
    {
        int effectiveTimeout = ResolveTimeoutMs(timeoutMs);
        string workerExe;
        try
        {
            workerExe = ResolveWorkerExecutablePath(explicitWorkerPath);
        }
        catch (Exception ex)
        {
            return ErrorResult("E_CONVERSION_ISOLATION_FAILED",
                "E_CONVERSION_ISOLATION_FAILED: cannot start isolated conversion worker: " + ex.Message,
                null, effectiveTimeout, 0, null);
        }

        string guardTempDir = Path.Combine(
            Path.GetTempPath(), "InovanceAutoshopMcp", "convert_guard_" + Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(guardTempDir); }
        catch { /* best effort: guard snapshots fall back to the normal temp path */ }

        Process? proc = null;
        StreamWriter? stdin = null;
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
            if (Directory.Exists(guardTempDir))
                psi.Environment[GuardTempEnvVar] = guardTempDir;
            if (!string.IsNullOrEmpty(faultOverride))
                psi.Environment["INOVANCE_MCP_FAULT"] = faultOverride;

            proc = Process.Start(psi);
            if (proc == null)
            {
                return ErrorResult("E_CONVERSION_ISOLATION_FAILED",
                    "E_CONVERSION_ISOLATION_FAILED: Process.Start returned null for isolated conversion worker.",
                    null, effectiveTimeout, sw.ElapsedMilliseconds, null);
            }
            childPid = proc.Id;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (await proc.StandardError.ReadLineAsync() is { } errLine)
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
            StreamReader stdout = proc.StandardOutput;

            using var cts = new CancellationTokenSource(effectiveTimeout);

            // 1) READY handshake (also bounded by the same hard timeout).
            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                {
                    return ErrorResult("E_CONVERSION_WORKER_EXITED",
                        $"E_CONVERSION_WORKER_EXITED: isolated conversion worker exited before READY (exitCode={SafeExitCode(proc)}).",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                int idx = line.IndexOf("@@AUTOSHOP_READY@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_READY@@".Length)..].Trim()));
                using var readyDoc = JsonDocument.Parse(json);
                if (readyDoc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                {
                    string err = readyDoc.RootElement.TryGetProperty("error", out var ep)
                        ? ep.GetString() ?? "isolated conversion worker initialization failed"
                        : "isolated conversion worker initialization failed";
                    return ErrorResult("E_CONVERSION_ISOLATION_FAILED",
                        "E_CONVERSION_ISOLATION_FAILED: " + err,
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                break;
            }

            // 2) Send exactly one raw conversion request (bypasses the transaction wrapper in the child).
            var reqObj = new JsonObject
            {
                ["action"] = RawActionName,
                ["args"] = args.ValueKind == JsonValueKind.Object ? JsonNode.Parse(args.GetRawText()) : new JsonObject()
            };
            string reqJson = reqObj.ToJsonString();
            string reqB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(reqJson));
            await stdin.WriteLineAsync("@@AUTOSHOP_REQ@@" + reqB64);
            await stdin.FlushAsync();

            // 3) Read the single response (bounded by the hard timeout).
            while (true)
            {
                string? line = await ReadLineWithCancellationAsync(stdout, cts.Token);
                if (line == null)
                {
                    return ErrorResult("E_CONVERSION_WORKER_EXITED",
                        $"E_CONVERSION_WORKER_EXITED: isolated conversion worker terminated before returning a result (exitCode={SafeExitCode(proc)}); the staging copy was discarded and the source project was not modified.",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                int idx = line.IndexOf("@@AUTOSHOP_RES@@", StringComparison.Ordinal);
                if (idx < 0) continue;
                string resJson = Encoding.UTF8.GetString(Convert.FromBase64String(line[(idx + "@@AUTOSHOP_RES@@".Length)..].Trim()));
                JsonNode? parsed = JsonNode.Parse(resJson);
                if (parsed is not JsonObject result)
                {
                    return ErrorResult("E_CONVERSION_ISOLATION_FAILED",
                        "E_CONVERSION_ISOLATION_FAILED: isolated conversion worker returned a non-object JSON response.",
                        childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
                }
                result["conversionWorker"] = WorkerInfo(childPid, effectiveTimeout, sw.ElapsedMilliseconds, true);
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            KillTree(proc);
            return ErrorResult("E_CONVERSION_TIMEOUT",
                $"E_CONVERSION_TIMEOUT: isolated conversion worker did not finish '{ToolActionName}' within {effectiveTimeout} ms; the child process was terminated and the staging copy was discarded. No source file was modified.",
                childPid, effectiveTimeout, sw.ElapsedMilliseconds, Snapshot(stderr));
        }
        catch (Exception ex)
        {
            KillTree(proc);
            return ErrorResult("E_CONVERSION_ISOLATION_FAILED",
                "E_CONVERSION_ISOLATION_FAILED: isolated conversion worker failed: " + ex.Message,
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
                        try
                        {
                            stdin?.WriteLine("EXIT");
                            stdin?.Flush();
                        }
                        catch { }
                        if (!proc.WaitForExit(1500))
                            KillTree(proc);
                        else
                            try { proc.WaitForExit(500); } catch { }
                    }
                }
                catch
                {
                    KillTree(proc);
                }
                finally
                {
                    try { stdin?.Dispose(); } catch { }
                    try { proc.Dispose(); } catch { }
                }
            }
            try
            {
                if (Directory.Exists(guardTempDir))
                    Directory.Delete(guardTempDir, recursive: true);
            }
            catch { }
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

    private static JsonObject ErrorResult(
        string code, string message, int? pid, int timeoutMs, long elapsedMs, string? stderrDetail)
    {
        var obj = new JsonObject
        {
            ["ok"] = false,
            ["action"] = ToolActionName,
            ["errorCode"] = code,
            ["error"] = message,
            ["conversionWorker"] = WorkerInfo(pid, timeoutMs, elapsedMs, true)
        };
        if (!string.IsNullOrWhiteSpace(stderrDetail))
            obj["conversionWorkerStderr"] = stderrDetail;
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
