using System.IO;

namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Temp-workspace cleanup helper for the LD-A read-only tool. Pure managed IO: deletes only a temp
/// root this call created; never touches the source project directory or an HcppContainer snapshot.
/// </summary>
internal static class LdWorkspaceTemp
{
    /// <summary>
    /// Delete the temp clone root. Returns true when removed (or nothing was created). On failure
    /// returns false and a localized warning; the caller surfaces the warning instead of throwing.
    /// </summary>
    public static bool TryDeleteTempRoot(string? tempRoot, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(tempRoot)) return true;
        try
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            return true;
        }
        catch (Exception ex)
        {
            warning = "临时工程副本清理失败：" + ex.Message;
            return false;
        }
    }
}
