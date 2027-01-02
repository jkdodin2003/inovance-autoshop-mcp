namespace InovanceAutoshop.Worker;

// Pure rules for the hidden-desktop environment preflight and the legacy-fallback test switch.
internal static class CaptureDesktopGuard
{
    internal const string DisableTreeTextEnvVar = "AUTOSHOP_CAPTURE_DISABLE_TREE_TEXT";

    // Hidden-desktop GUI capture needs an interactive window station in a non-service session.
    // Both console and RDP sessions are interactive (WSF_VISIBLE=true), so only session 0 or an
    // invisible window station is rejected. Returns null when the environment looks usable.
    internal static string? Evaluate(uint sessionId, bool windowStationVisible)
    {
        if (sessionId == 0)
            return "E_DESKTOP_FAILED: process is running in session 0 (non-interactive service session); hidden-desktop GUI capture requires an interactive user session (WinSta0).";
        if (!windowStationVisible)
            return $"E_DESKTOP_FAILED: current window station is not interactive (WSF_VISIBLE=false, session={sessionId}); hidden-desktop GUI capture requires an interactive user session (WinSta0).";
        return null;
    }

    // Diagnostic/test-only switch: forces the legacy type-ahead / caption-blind opener by skipping
    // TreeItemTextReader creation (default off). Used to live-verify the fallback path.
    internal static bool DisableTreeTextReader(string? envValue)
        => string.Equals((envValue ?? "").Trim(), "1", StringComparison.Ordinal);
}
