using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace InovanceAutoshop.McpServer;

public sealed class WorkerTimeoutException : TimeoutException
{
    public WorkerTimeoutException(string message) : base(message) { }
}

public sealed class WorkerClient : IDisposable
{
    public const int DefaultCallTimeoutMs = 180_000;
    public const string CallTimeoutEnvVar = "AUTOSHOP_WORKER_TIMEOUT_MS";
    public const int DefaultConvertCallTimeoutMs = 360_000;
    public const string ConvertTimeoutEnvVar = "AUTOSHOP_CONVERT_TIMEOUT_MS";
    private const int ConvertCallMarginMs = 60_000;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Process? _proc;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private JsonElement _readyInfo;
    private bool _disposed;

    public string? ExplicitAutoShopDir { get; }
    public string? ExplicitWorkerPath { get; }

    public WorkerClient(string? explicitAutoShopDir = null, string? explicitWorkerPath = null)
    {
        ExplicitAutoShopDir = explicitAutoShopDir;
        ExplicitWorkerPath = explicitWorkerPath;
    }

    public static string ResolveWorkerExePath(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
            candidates.Add(explicitPath!);

        string? envWorker = Environment.GetEnvironmentVariable("INOVANCE_AUTOSHOP_WORKER_EXE");
        if (!string.IsNullOrWhiteSpace(envWorker))
            candidates.Add(envWorker!);

        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "InovanceAutoshop.Worker.exe"));
        candidates.Add(Path.Combine(baseDir, "worker", "InovanceAutoshop.Worker.exe"));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "worker", "InovanceAutoshop.Worker.exe")));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "InovanceAutoshop.Worker", "bin", "Release", "net8.0-windows", "InovanceAutoshop.Worker.exe")));
        candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "InovanceAutoshop.Worker", "bin", "Debug", "net8.0-windows", "InovanceAutoshop.Worker.exe")));

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return Path.GetFullPath(c);
        }

        throw new FileNotFoundException(
            "InovanceAutoshop.Worker.exe not found. Build the solution first (`dotnet build -c Release`) or set INOVANCE_AUTOSHOP_WORKER_EXE.");
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (_proc is { HasExited: false } && _stdin != null && _stdout != null)
            return;

        CleanupProcess();

        string workerExe = ResolveWorkerExePath(ExplicitWorkerPath);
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

        if (!string.IsNullOrWhiteSpace(ExplicitAutoShopDir))
        {
            psi.ArgumentList.Add("--autoshop-dir");
            psi.ArgumentList.Add(ExplicitAutoShopDir!);
        }

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start InovanceAutoshop.Worker.exe.");

        _ = Task.Run(async () =>
        {
            try
            {
                while (_proc is { HasExited: false })
                {
                    string? errLine = await _proc.StandardError.ReadLineAsync();
                    if (errLine == null) break;
                }
            }
            catch { }
        });

        _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        _stdout = _proc.StandardOutput;

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startCts.CancelAfter(TimeSpan.FromSeconds(60));

        while (true)
        {
            string? line = await ReadLineWithCancellationAsync(_stdout, startCts.Token);
            if (line == null)
                throw new InvalidOperationException("InovanceAutoshop.Worker exited before sending READY handshake.");

            int idx = line.IndexOf("@@AUTOSHOP_READY@@", StringComparison.Ordinal);
            if (idx >= 0)
            {
                string b64 = line[(idx + "@@AUTOSHOP_READY@@".Length)..].Trim();
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                using var doc = JsonDocument.Parse(json);
                _readyInfo = doc.RootElement.Clone();
                if (_readyInfo.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.False)
                {
                    string err = _readyInfo.TryGetProperty("error", out var ep)
                        ? ep.GetString() ?? "Unknown worker initialization error."
                        : "Unknown worker initialization error.";
                    CleanupProcess();
                    throw new InvalidOperationException(err);
                }
                break;
            }
        }
    }

    public static int ResolveCallTimeoutMs(int? explicitTimeoutMs = null, string? envValue = null)
        => ResolveCallTimeoutMsForAction(null, explicitTimeoutMs, envValue);

    public static int ResolveCallTimeoutMsForAction(string? action, int? explicitTimeoutMs = null, string? envValue = null)
    {
        if (explicitTimeoutMs is > 0) return explicitTimeoutMs.Value;
        string? env = envValue ?? Environment.GetEnvironmentVariable(CallTimeoutEnvVar);
        if (int.TryParse(env?.Trim(), out int ms) && ms > 0) return ms;
        if (string.Equals(action, "convert_ladder_inplace", StringComparison.OrdinalIgnoreCase))
        {
            // The isolated conversion child has its own hard timeout (default 300 s); give the parent
            // worker call an extra margin so the child timeout fires first with E_CONVERSION_TIMEOUT.
            string? convertEnv = Environment.GetEnvironmentVariable(ConvertTimeoutEnvVar);
            if (int.TryParse(convertEnv?.Trim(), out int convertMs) && convertMs > 0)
                return convertMs > int.MaxValue - ConvertCallMarginMs ? int.MaxValue : convertMs + ConvertCallMarginMs;
            return DefaultConvertCallTimeoutMs;
        }
        return DefaultCallTimeoutMs;
    }

    // Exposed for tests/diagnostics: the live worker PID, or null when no worker is running.
    internal int? CurrentWorkerPid => _proc is { HasExited: false } proc ? proc.Id : null;

    public async Task<JsonElement> CallAsync(string action, JsonElement args, CancellationToken ct = default, int? timeoutMs = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            try
            {
                await EnsureStartedAsync(ct);
            }
            catch
            {
                AbortAndCleanupProcess();
                throw;
            }

            int callTimeoutMs = ResolveCallTimeoutMsForAction(action, timeoutMs);

            var reqObj = new Dictionary<string, object?>
            {
                ["action"] = action,
                ["args"] = NormalizePathProperties(args)
            };
            string reqJson = JsonSerializer.Serialize(reqObj);
            string reqB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(reqJson));

            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(TimeSpan.FromMilliseconds(callTimeoutMs));

            try
            {
                await _stdin!.WriteLineAsync("@@AUTOSHOP_REQ@@" + reqB64);
                await _stdin.FlushAsync();

                while (true)
                {
                    string? line = await ReadLineWithCancellationAsync(_stdout!, callCts.Token);
                    if (line == null)
                    {
                        AbortAndCleanupProcess();
                        throw new InvalidOperationException($"E_WORKER_EXITED: InovanceAutoshop.Worker terminated unexpectedly while executing '{action}'.");
                    }

                    int idx = line.IndexOf("@@AUTOSHOP_RES@@", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        string b64 = line[(idx + "@@AUTOSHOP_RES@@".Length)..].Trim();
                        string resJson = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        using var doc = JsonDocument.Parse(resJson);
                        return doc.RootElement.Clone();
                    }
                }
            }
            catch (OperationCanceledException) when (callCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // A hung native call cannot be cancelled in-process: kill the worker so the next call
                // starts a fresh process instead of waiting on a stuck worker or reading a late reply.
                AbortAndCleanupProcess();
                throw new WorkerTimeoutException(
                    $"E_WORKER_TIMEOUT: worker did not respond to '{action}' within {callTimeoutMs} ms; the worker process was terminated and the next call will start a new one.");
            }
            catch
            {
                // Stream / protocol / cancellation failures leave the IPC channel in an unknown state.
                AbortAndCleanupProcess();
                throw;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static object NormalizePathProperties(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return args;

        JsonObject? node = JsonNode.Parse(args.GetRawText()) as JsonObject;
        if (node == null)
            return args;

        foreach (string key in new[] { "projectPath", "hcppPath", "outputDir", "sourceDir" })
        {
            if (node.TryGetPropertyValue(key, out JsonNode? valNode) && valNode is JsonValue jv && jv.TryGetValue<string>(out string? s) && !string.IsNullOrWhiteSpace(s))
            {
                node[key] = Path.GetFullPath(s.Trim());
            }
        }
        return node;
    }

    private static async Task<string?> ReadLineWithCancellationAsync(StreamReader reader, CancellationToken ct)
    {
        var readTask = reader.ReadLineAsync();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        var completed = await Task.WhenAny(readTask, tcs.Task);
        if (completed == tcs.Task)
        {
            // The abandoned read completes/faults when the worker is killed; observe it so it
            // never surfaces as an unobserved task exception.
            _ = readTask.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
        }
        return await readTask;
    }

    // Immediate teardown for hung/broken worker processes: no graceful EXIT handshake (a hung
    // worker would never read it), kill the process tree and drop the IPC handles.
    private void AbortAndCleanupProcess()
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                try { _proc.Kill(entireProcessTree: true); } catch { }
                try { _proc.WaitForExit(2000); } catch { }
            }
        }
        catch { }
        finally
        {
            try { _stdin?.Dispose(); } catch { }
            try { _proc?.Dispose(); } catch { }
            _stdin = null;
            _stdout = null;
            _proc = null;
        }
    }

    private void CleanupProcess()
    {
        try
        {
            if (_proc is { HasExited: false } && _stdin != null)
            {
                try { _stdin.WriteLine("EXIT"); _stdin.Flush(); } catch { }
                if (!_proc.WaitForExit(1500))
                {
                    try { _proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch { }
        finally
        {
            try { _stdin?.Dispose(); } catch { }
            try { _proc?.Dispose(); } catch { }
            _stdin = null;
            _stdout = null;
            _proc = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupProcess();
        _lock.Dispose();
    }
}
