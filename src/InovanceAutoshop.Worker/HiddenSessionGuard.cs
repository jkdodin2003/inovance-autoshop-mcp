using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace InovanceAutoshop.Worker;

// Cross-process lease for one hidden-AutoShop project copy. Mirrors the safety layer's
// Local\InovanceAutoShopHiddenSession_<hash> mutex: two live hidden sessions must never
// open the exact same .hcp copy at the same time.
internal sealed class HiddenProjectLease : IDisposable
{
    private IntPtr _handle;
    internal string HcpPath { get; }

    private HiddenProjectLease(IntPtr handle, string hcpPath)
    {
        _handle = handle;
        HcpPath = hcpPath;
    }

    internal static bool TryAcquire(string hcpPath, out HiddenProjectLease? lease, out string? error)
    {
        lease = null;
        error = null;
        string full;
        try
        {
            full = Path.GetFullPath(hcpPath);
        }
        catch (Exception ex)
        {
            error = "E_PROJECT_IN_USE: invalid project path '" + hcpPath + "' (" + ex.Message + ").";
            return false;
        }

        string normalized = NormalizePath(full);
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(normalized));
        string name = @"Local\InovanceAutoShopHiddenSession_" + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
        Marshal.SetLastPInvokeError(0);
        IntPtr h = CreateMutexW(IntPtr.Zero, false, name);
        int win32 = Marshal.GetLastPInvokeError();
        if (h == IntPtr.Zero)
        {
            error = "E_PROJECT_IN_USE: failed to create hidden-session lock (win32=" + win32.ToString() + ") for " + full;
            return false;
        }
        if (win32 == 183 /* ERROR_ALREADY_EXISTS */)
        {
            CloseHandle(h);
            error = "E_PROJECT_IN_USE: project copy already in use by another hidden AutoShop session: " + full;
            return false;
        }
        lease = new HiddenProjectLease(h, full);
        return true;
    }

    private static string NormalizePath(string full)
    {
        try
        {
            if (File.Exists(full))
            {
                using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(full);
                var sb = new StringBuilder(600);
                uint n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                if (n >= sb.Capacity)
                {
                    sb = new StringBuilder((int)n + 1);
                    n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                }
                if (n > 0 && n < sb.Capacity)
                {
                    string s = sb.ToString(0, (int)n);
                    if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                        s = @"\\" + s[8..];
                    else if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
                        s = s[4..];
                    return s.Replace('/', '\\').ToLowerInvariant();
                }
            }
        }
        catch
        {
            // Fall back to GetFullPath normalization below.
        }
        return full.Replace('/', '\\').ToLowerInvariant();
    }

    public void Dispose()
    {
        IntPtr h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
            CloseHandle(h);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        [Out] StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);
}

internal readonly record struct HiddenAutoShopProcess(int Pid, string Title, bool HasWindow);

// Pure-ish helpers for coexisting with a user's foreground AutoShop: snapshot/observe only,
// never terminate a process that this session did not create.
internal static class HiddenSessionGuard
{
    internal static List<HiddenAutoShopProcess> SnapshotAutoShops(Func<IEnumerable<HiddenAutoShopProcess>>? enumerate = null)
    {
        try
        {
            return (enumerate ?? EnumerateAutoShops)().ToList();
        }
        catch
        {
            return new List<HiddenAutoShopProcess>();
        }
    }

    internal static IEnumerable<HiddenAutoShopProcess> EnumerateAutoShops()
    {
        var list = new List<HiddenAutoShopProcess>();
        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName("AutoShop");
        }
        catch
        {
            return list;
        }
        foreach (Process p in procs)
        {
            try
            {
                int pid = p.Id;
                IntPtr hwnd = p.MainWindowHandle;
                string title = p.MainWindowTitle ?? "";
                bool hasWindow = hwnd != IntPtr.Zero || !string.IsNullOrWhiteSpace(title);
                list.Add(new HiddenAutoShopProcess(pid, title, hasWindow));
            }
            catch
            {
                // Process exited or is not readable: not a stable foreground observation.
            }
            finally
            {
                p.Dispose();
            }
        }
        return list;
    }

    // pre = snapshot taken before our hidden launch, post = snapshot after launch.
    // Reports preexisting foreground AutoShop (protected observation) and any new foreground
    // AutoShop that appeared during startup (startup race warning), always excluding our own PID.
    internal static List<string> BuildStartupWarnings(
        IReadOnlyList<HiddenAutoShopProcess> pre,
        IReadOnlyList<HiddenAutoShopProcess> post,
        int ownedPid)
    {
        var warnings = new List<string>();
        var prePids = new HashSet<int>();
        foreach (HiddenAutoShopProcess p in pre)
        {
            prePids.Add(p.Pid);
            if (p.Pid != ownedPid && p.HasWindow)
                warnings.Add($"Preexisting foreground AutoShop observed (protected, not touched): {p.Pid}:{ClipTitle(p.Title)}");
        }
        foreach (HiddenAutoShopProcess p in post)
        {
            if (p.Pid == ownedPid || prePids.Contains(p.Pid) || !p.HasWindow) continue;
            warnings.Add($"Startup race: foreground AutoShop appeared after preflight snapshot: {p.Pid}:{ClipTitle(p.Title)}");
        }
        return warnings;
    }

    private static string ClipTitle(string title)
        => title.Length <= 80 ? title : title[..80];
}

// Tracks live hidden GUI sessions so a console break / process exit / parent-watchdog exit can
// tear down only our own AutoShop processes and release their project leases. Cleanup callbacks
// are idempotent; normal Dispose unregisters itself first.
internal static class HiddenSessionRegistry
{
    private static readonly object Gate = new();
    private static readonly List<Registration> Entries = new();

    private sealed class Registration : IDisposable
    {
        private Action? _cleanup;
        internal Registration(Action cleanup) { _cleanup = cleanup; }

        internal bool TryInvokeCleanup()
        {
            Action? a = Interlocked.Exchange(ref _cleanup, null);
            if (a == null) return false;
            a();
            return true;
        }

        public void Dispose()
        {
            lock (Gate) Entries.Remove(this);
            Interlocked.Exchange(ref _cleanup, null);
        }
    }

    internal static int ActiveCount
    {
        get { lock (Gate) return Entries.Count; }
    }

    internal static IDisposable Register(Action cleanup)
    {
        var r = new Registration(cleanup);
        lock (Gate) Entries.Add(r);
        return r;
    }

    internal static int CleanupAll()
    {
        Registration[] snapshot;
        lock (Gate) snapshot = Entries.ToArray();
        int invoked = 0;
        foreach (Registration r in snapshot)
        {
            try
            {
                if (r.TryInvokeCleanup()) invoked++;
            }
            catch
            {
                // Best-effort emergency cleanup: keep going for remaining sessions.
            }
        }
        return invoked;
    }
}
