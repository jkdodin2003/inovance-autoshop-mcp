using System.Text.Json;
using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker;

/// <summary>
/// Runs the LD-A read-only ladder structure inspection in a dedicated one-shot Worker process.
/// The long-lived MCP parent never opens a native project session, decompiles IL, or builds a
/// native ladder snapshot: the child does so and exits, so the OS reclaims native memory and handles
/// (same isolation rationale as <see cref="IsolatedConversionRunner"/> / <see cref="IsolatedTxNativeRunner"/>).
/// The raw action bypasses the transaction write wrapper and is not a source-mutating tool.
/// </summary>
internal static class IsolatedLdStructureRunner
{
    public const string RawActionName = "__read_ladder_structure_raw";
    public const string ToolActionName = "read_ladder_structure";
    public const int DefaultTimeoutMs = 180_000;
    public const string TimeoutEnvVar = "AUTOSHOP_LD_STRUCTURE_TIMEOUT_MS";

    private static readonly IsolatedRunnerCommon.OneShotOptions Options = new()
    {
        RawAction = RawActionName,
        ToolAction = ToolActionName,
        DefaultTimeoutMs = DefaultTimeoutMs,
        TimeoutEnvVar = TimeoutEnvVar,
        IsolationErrorCode = "E_LD_STRUCTURE_ISOLATION_FAILED",
        WorkerExitedErrorCode = "E_LD_STRUCTURE_WORKER_EXITED",
        TimeoutErrorCode = "E_LD_STRUCTURE_TIMEOUT",
        WorkerInfoKey = "ldStructureWorker",
        WorkerStderrKey = "ldStructureWorkerStderr"
    };

    public static int ResolveTimeoutMs(int? explicitTimeoutMs = null)
        => IsolatedRunnerCommon.ResolveTimeoutMs(Options, explicitTimeoutMs);

    public static JsonObject Run(string? autoShopDir, JsonObject args, int? timeoutMs = null, string? explicitWorkerPath = null)
        => IsolatedRunnerCommon.Run(Options, autoShopDir, args, timeoutMs, explicitWorkerPath);
}
