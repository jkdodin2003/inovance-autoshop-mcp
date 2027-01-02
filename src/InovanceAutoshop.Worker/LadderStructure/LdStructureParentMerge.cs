using System.Text.Json.Nodes;

namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Helpers for assembling the parent read_ladder_structure response from the child Worker result.
/// A JsonNode still attached to childResult cannot be attached to the parent JsonObject: doing so
/// throws "The node already has a parent." (observed on the first real live run), so child nodes
/// must always be detached via DeepClone before they are merged into the parent response.
/// The status/summary/isolation-note helpers are pure so the parent response contract can be
/// covered by default unit tests without a native AutoShop session.
/// </summary>
public static class LdStructureParentMerge
{
    public static JsonNode? DetachChildNode(JsonObject childResult, string propertyName)
        => childResult.TryGetPropertyValue(propertyName, out var node) ? node?.DeepClone() : null;

    /// <summary>Top-level status: fatal/child failure => failed; any failed POU => partial; else ok.</summary>
    public static string ResolveTopStatus(bool isolationFatal, bool childOk, int errorCount)
        => isolationFatal || !childOk ? "failed" : errorCount > 0 ? "partial" : "ok";

    public static bool ResolveTopOk(bool isolationFatal, bool childOk, int errorCount)
        => !isolationFatal && childOk && errorCount == 0;

    public static JsonObject BuildSummaryNode(LdStructureSummary summary) => new()
    {
        ["pouCount"] = summary.PouCount,
        ["okCount"] = summary.OkCount,
        ["emptyCount"] = summary.EmptyCount,
        ["notLadderCount"] = summary.NotLadderCount,
        ["notFoundCount"] = summary.NotFoundCount,
        ["errorCount"] = summary.ErrorCount,
        ["elementCount"] = summary.ElementCount,
        ["connectorCount"] = summary.ConnectorCount,
        ["stbCount"] = summary.StbCount
    };

    public static string BuildIsolationNote(string workspaceIsolation)
        => workspaceIsolation == "temp_clone"
            ? "原生会话只作用于私有临时副本；副本内可能刷新 .gvt/.csv/varid.vid 等缓存，源目录前后哈希对比仍待真实样本验证。"
            : "原生会话作用于 HcppContainer 只读快照；源目录前后哈希对比仍待真实样本验证。";
}
