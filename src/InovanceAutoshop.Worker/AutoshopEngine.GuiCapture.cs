using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace InovanceAutoshop.Worker;

// capture_ladder / gui_probe: opens a real AutoShop GUI window on a private, invisible Win32
// desktop (CreateDesktop + CreateProcess lpDesktop) against a temp copy of the project, so the
// source project is never opened, locked or modified and no window appears on the user desktop.
//
// Compatibility hardening (all in this file):
//  - DPI: the worker deliberately stays DPI-unaware like AutoShop 4.12 itself. Forcing
//    per-monitor-v2 awareness on the worker while AutoShop is unaware makes Windows give
//    AutoShop a 1/scale logical layout inside the physical window (measured on a 250% display:
//    content laid out at 653x427 inside a 1633x1088 capture). Matching AutoShop's DPI context
//    keeps geometry, PrintWindow pixels and screen metrics in one coordinate space; the window
//    size is clamped against those same (virtualized) screen metrics.
//  - The AutoShop main frame is identified by the PID of the process we started (title match is
//    only a scoring hint), so title/localization/version changes cannot hang the wait loop.
//  - Blocking #32770 dialogs are classified: acknowledgement-only dialogs are auto-closed and
//    logged, anything that asks a real choice fails fast with E_BLOCKING_DIALOG and its button
//    texts instead of being silently dismissed.
//  - windowWidth/windowHeight are the target client (content) area; the outer frame is computed
//    with AdjustWindowRectEx and clamped to the primary display (reported in warnings).
//  - Any failed call saves a full-window failure screenshot under %TEMP%\...\captures\fail_*.png.
//
// Speed hardening:
//  - Main-flow waits are condition polls (main frame, tree + root item, window size, type-ahead
//    caret text, ladder view ready, scroll settle, MDI title). Short fixed sleeps remain only for
//    legacy fallback paths (type-ahead, scroll without a scrollbar) and event gaps (double-click
//    gap, PrintWindow retry, tree-focus click, temp cleanup retry).
//  - Type-ahead sends all WM_CHARs at once and verifies the caret item caption through
//    TVM_GETITEMW + ReadProcessMemory (TreeItemTextReader) instead of sleeping per character.
//  - The whole-tree fallback only clicks rows whose caption matches the target and is bounded by
//    CaptureFallbackDeadline (AUTOSHOP_CAPTURE_FALLBACK_DEADLINE_MS, default 30 s).
//  - The temp copy skips .hcpp archives, *_备份_* files and compile artifact folders.
//  - Per-stage timings are returned in "timing".
//
// Feature extension: the hidden-desktop session (desktop + process + ready wait + teardown) is a
// reusable HiddenGuiSession; capture_ladder and the new read-only gui_probe action both use it.
public sealed unsafe partial class AutoshopEngine
{
    private const string CaptureLadderAction = "capture_ladder";
    private const string GuiProbeAction = "gui_probe";

    // --- Win32 constants ---
    private const uint TVM_EXPAND = 0x1102;
    private const uint TVM_GETNEXTITEM = 0x110A;
    private const uint TVM_SELECTITEM = 0x110B;
    private const uint TVM_ENSUREVISIBLE = 0x1114;
    private const uint TVM_GETITEMHEIGHT = 0x111C;
    private const uint TVM_GETITEMW = 0x113E;
    private const uint TVIF_TEXT = 0x0001;
    private const uint TVIF_HANDLE = 0x0010;
    private const int TVE_EXPAND = 2;
    private const int TVGN_ROOT = 0;
    private const int TVGN_NEXT = 1;
    private const int TVGN_PARENT = 3;
    private const int TVGN_CHILD = 4;
    private const int TVGN_FIRSTVISIBLE = 5;
    private const int TVGN_NEXTVISIBLE = 6;
    private const int TVGN_CARET = 9;
    private const uint WM_SETREDRAW = 0x000B;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_VSCROLL = 0x0115;
    private const int SB_LINEUP = 0;
    private const int SB_LINEDOWN = 1;
    private const int SB_PAGEUP = 2;
    private const int SB_PAGEDOWN = 3;
    private const int SB_TOP = 6;
    private const int SB_BOTTOM = 7;
    private const int SB_VERT = 1;
    private const uint SIF_ALL = 0x17;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint DESKTOP_ALL_ACCESS = 0x01FF;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_UPDATENOW = 0x0100;
    private const uint MIIM_STATE = 0x00000001;
    private const uint MIIM_ID = 0x00000002;
    private const uint MIIM_SUBMENU = 0x00000004;
    private const uint MIIM_FTYPE = 0x00000100;
    private const uint MIIM_STRING = 0x00000040;
    private const uint MFT_SEPARATOR = 0x00000800;
    private const uint MFS_DISABLED = 0x00000003;
    private const uint MFS_CHECKED = 0x00000008;

    private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int L, T, R, B;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SCROLLINFO
    {
        public uint cbSize, fMask;
        public int nMin, nMax, nPage, nPos, nTrackPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TVITEMW
    {
        public uint mask;
        public IntPtr hItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public int iSelectedImage;
        public int cChildren;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MENUITEMINFOW
    {
        public uint cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public IntPtr hSubMenu;
        public IntPtr hbmpChecked;
        public IntPtr hbmpUnchecked;
        public IntPtr dwItemData;
        public IntPtr dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USEROBJECTFLAGS
    {
        public int fInherit;
        public int fReserved;
        public int dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string lpszDesktop, IntPtr hDevice, IntPtr pDevmode, int dwFlags, uint dwDesiredAccess, IntPtr lpsaSecurity);
    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, out USEROBJECTFLAGS pvInfo, int nLength, out int lpnLengthNeeded);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumWindowsDelegate lpfn, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsDelegate lpfn, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(IntPtr hWnd, int nBar, ref SCROLLINFO si);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")]
    private static extern bool AdjustWindowRectEx(ref RECT lpRect, uint dwStyle, bool bMenu, uint dwExStyle);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetMenu(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr GetSubMenu(IntPtr hMenu, int nPos);
    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMenuItemInfoW(IntPtr hMenu, uint uItem, bool fByPosition, ref MENUITEMINFOW lpmii);
    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? appName, StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr,
        bool inheritHandles, uint creationFlags, IntPtr env, string? currentDir, ref STARTUPINFOW si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesWritten);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, UIntPtr nSize, out UIntPtr lpNumberOfBytesRead);

    private sealed class GuiCaptureTask
    {
        public string PouName { get; set; } = "";
        public string Scroll { get; set; } = "top";
        public string Crop { get; set; } = "window";
        public string OutPng { get; set; } = "";
        public bool UseDefaultOutPng { get; set; }
    }

    private sealed class GuiCaptureShot
    {
        public string PouName { get; set; } = "";
        public string Scroll { get; set; } = "top";
        public string Crop { get; set; } = "window";
        public bool Ok { get; set; }
        public string? PngPath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bytes { get; set; }
        public string? OpenedPou { get; set; }
        public Dictionary<string, object?>? ScrollInfo { get; set; }
        public string? Warning { get; set; }
        public string? Error { get; set; }
        public bool Overwritten { get; set; }
        public string? BackupPath { get; set; }
        public long OpenMs { get; set; }
        public long ScrollMs { get; set; }
        public long CaptureMs { get; set; }
        public long TotalMs { get; set; }
    }

    private sealed class GuiCaptureRunResult
    {
        public List<GuiCaptureShot> Shots { get; } = new();
        public string? FatalError { get; set; }
        public string? FailureScreenshotPath { get; set; }
        public List<string> Warnings { get; } = new();
        public Dictionary<string, object?> Timing { get; set; } = new();
    }

    // ------------------------------------------------------------------ process-wide helpers

    private static bool WaitUntil(Func<bool> condition, int timeoutMs, int pollMs = 25)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (condition()) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(pollMs);
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    // ------------------------------------------------------------------ helpers

    private static int GetIntArg(JsonElement args, string prop, int defaultValue)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(prop, out JsonElement v)) return defaultValue;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n2)) return n2;
        return defaultValue;
    }

    private static string WindowText(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, 512);
        return sb.ToString();
    }

    private static string WindowClass(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(h, sb, 256);
        return sb.ToString();
    }

    private static IntPtr GuiSend(IntPtr h, uint msg, long wParam, long lParam)
    {
        if (SendMessageTimeoutW(h, msg, (IntPtr)wParam, (IntPtr)lParam, SMTO_ABORTIFHUNG, 4000, out IntPtr res) == IntPtr.Zero)
            return IntPtr.Zero;
        return res;
    }

    private static string MdiChildText(IntPtr main)
    {
        IntPtr client = IntPtr.Zero;
        EnumChildWindows(main, (h, l) =>
        {
            if (WindowClass(h) == "MDIClient") { client = h; return false; }
            return true;
        }, IntPtr.Zero);
        string name = "";
        if (client != IntPtr.Zero)
        {
            EnumChildWindows(client, (h, l) =>
            {
                if (IsWindowVisible(h))
                {
                    string t = WindowText(h);
                    if (t.Length > 0) { name = t; return false; }
                }
                return true;
            }, IntPtr.Zero);
        }
        return name;
    }

    private static IntPtr FindVisibleChildByClass(IntPtr parent, string classSubstring, bool exact = false)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(parent, (h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            string c = WindowClass(h);
            bool hit = exact ? c.Equals(classSubstring, StringComparison.OrdinalIgnoreCase)
                             : c.IndexOf(classSubstring, StringComparison.OrdinalIgnoreCase) >= 0;
            if (hit) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool HasChildOfClass(IntPtr parent, string exactClass)
    {
        bool found = false;
        EnumChildWindows(parent, (h, l) =>
        {
            if (WindowClass(h).Equals(exactClass, StringComparison.OrdinalIgnoreCase)) { found = true; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Finds the AutoShop main frame on the hidden desktop. Windows belonging to the PID we started
    // are preferred (title/class are only scoring hints) so title or language changes in another
    // AutoShop version cannot make the wait loop time out. #32770 dialogs are never the main frame.
    private static IntPtr FindMainFrameOnDesktop(IntPtr desktop, int pid)
    {
        IntPtr best = IntPtr.Zero;
        int bestScore = 0;
        EnumDesktopWindows(desktop, (h, l) =>
        {
            uint wpid = 0;
            GetWindowThreadProcessId(h, out wpid);
            if (pid > 0 && wpid != (uint)pid) return true;
            string cls = WindowClass(h);
            if (cls.Equals("#32770", StringComparison.OrdinalIgnoreCase)) return true;
            string t = WindowText(h);
            if (t.Length == 0) return true;
            bool titled = t.StartsWith("AutoShop", StringComparison.OrdinalIgnoreCase);
            bool hasDash = t.Contains(" - [", StringComparison.Ordinal);
            bool afxFrame = cls.StartsWith("Afx:", StringComparison.OrdinalIgnoreCase);
            bool mdiFrame = afxFrame && HasChildOfClass(h, "MDIClient");
            if (!hasDash && !mdiFrame && !(titled && pid <= 0)) return true;
            int score = 0;
            if (hasDash) score += 4;
            if (mdiFrame) score += 4;
            if (titled) score += 2;
            if (afxFrame) score += 1;
            if (IsWindowVisible(h)) score += 1;
            if (score > bestScore) { best = h; bestScore = score; }
            return true;
        }, IntPtr.Zero);
        return best;
    }

    private static string FirstChildText(IntPtr dlg)
    {
        string acc = "";
        int count = 0;
        EnumChildWindows(dlg, (h, l) =>
        {
            if (count >= 3) return false;
            if (IsWindowVisible(h) && WindowClass(h) == "Static")
            {
                string t = WindowText(h).Trim();
                if (t.Length > 0)
                {
                    acc += (acc.Length > 0 ? " | " : "") + t;
                    count++;
                }
            }
            return true;
        }, IntPtr.Zero);
        if (acc.Length > 160) acc = acc[..160] + "...";
        return acc;
    }

    private static string? CombineWarnings(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a)) return string.IsNullOrWhiteSpace(b) ? null : b;
        if (string.IsNullOrWhiteSpace(b)) return a;
        return a + "; " + b;
    }

    // Tracks unexpected #32770 dialogs while waiting on AutoShop (implementation moved to
    // CaptureDialogObserver.cs so unit tests can link it with a synthetic dialog fixture).

    // Reads a tree item caption from the AutoShop process via TVM_GETITEMW using a small buffer
    // allocated inside that process (TVM_* messages do not marshal pointers across processes).
    // Returns null when unavailable so callers can fall back to caption-blind behaviour.
    private sealed class TreeItemTextReader : IDisposable
    {
        private const uint PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_READ = 0x0010, PROCESS_VM_WRITE = 0x0020;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, PAGE_READWRITE = 0x04, MEM_RELEASE = 0x8000;
        private const int MaxChars = 260;
        private IntPtr _proc = IntPtr.Zero;
        private IntPtr _remote = IntPtr.Zero;
        private int _tvSize;

        public bool Available { get; }

        public TreeItemTextReader(int pid)
        {
            try
            {
                _tvSize = Marshal.SizeOf<TVITEMW>();
                _proc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, pid);
                if (_proc == IntPtr.Zero) return;
                _remote = VirtualAllocEx(_proc, IntPtr.Zero, (UIntPtr)(_tvSize + MaxChars * 2), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                Available = _remote != IntPtr.Zero;
            }
            catch { Available = false; }
        }

        public string? TryGetText(IntPtr tree, IntPtr item)
        {
            if (!Available || tree == IntPtr.Zero || item == IntPtr.Zero) return null;
            try
            {
                var tv = new TVITEMW
                {
                    mask = TVIF_TEXT | TVIF_HANDLE,
                    hItem = item,
                    pszText = (IntPtr)(_remote.ToInt64() + _tvSize),
                    cchTextMax = MaxChars
                };
                byte[] tvBytes = new byte[_tvSize];
                IntPtr local = Marshal.AllocHGlobal(_tvSize);
                try
                {
                    Marshal.StructureToPtr(tv, local, false);
                    Marshal.Copy(local, tvBytes, 0, _tvSize);
                }
                finally { Marshal.FreeHGlobal(local); }
                if (!WriteProcessMemory(_proc, _remote, tvBytes, (UIntPtr)_tvSize, out _)) return null;
                // Clear the remote text buffer so stale text cannot be mistaken for a match.
                byte[] zeros = new byte[MaxChars * 2];
                WriteProcessMemory(_proc, (IntPtr)(_remote.ToInt64() + _tvSize), zeros, (UIntPtr)zeros.Length, out _);
                IntPtr res = GuiSend(tree, TVM_GETITEMW, 0, _remote.ToInt64());
                if (res == IntPtr.Zero) return null;
                byte[] textBuf = new byte[MaxChars * 2];
                if (!ReadProcessMemory(_proc, (IntPtr)(_remote.ToInt64() + _tvSize), textBuf, (UIntPtr)textBuf.Length, out _)) return null;
                string s = Encoding.Unicode.GetString(textBuf);
                int nul = s.IndexOf('\0');
                if (nul >= 0) s = s[..nul];
                return s;
            }
            catch { return null; }
        }

        public void Dispose()
        {
            try { if (_remote != IntPtr.Zero && _proc != IntPtr.Zero) VirtualFreeEx(_proc, _remote, UIntPtr.Zero, MEM_RELEASE); } catch { }
            _remote = IntPtr.Zero;
            try { if (_proc != IntPtr.Zero) CloseHandle(_proc); } catch { }
            _proc = IntPtr.Zero;
        }
    }

    // Reusable hidden-desktop GUI session: private desktop + AutoShop process + ready wait +
    // teardown. capture_ladder and gui_probe both drive AutoShop through this class.
    private sealed class HiddenGuiSession : IDisposable
    {
        public string TempRoot { get; }
        public string ProjectCopy { get; }
        public IntPtr Desktop { get; private set; }
        public PROCESS_INFORMATION Pi { get; private set; }
        public bool Started { get; private set; }
        public IntPtr Main { get; set; }
        public IntPtr Tree { get; set; }
        public int ItemHeight { get; set; } = 20;
        public int TreeWidth { get; set; } = 180;
        public List<IntPtr> TreeItems { get; set; } = new();
        public GuiDialogState Dialogs { get; } = new();
        public TreeItemTextReader? TextReader { get; private set; }
        public int ProcessId => Pi.dwProcessId;
        public string? FatalError { get; private set; }
        public long LaunchMs { get; private set; }
        public long MainWindowMs { get; private set; }
        public long ReadyMs { get; private set; }
        private readonly object _disposeSync = new();
        private HiddenProjectLease? _projectLease;
        private IDisposable? _registryRegistration;
        private bool _disposed;
        private List<HiddenAutoShopProcess> _preflightAutoShops = new();
        private readonly List<string> _warnings = new();
        public IReadOnlyList<string> Warnings => _warnings;

        public HiddenGuiSession(string tempRoot, string projectCopy)
        {
            TempRoot = tempRoot;
            ProjectCopy = projectCopy;
        }

        private void RecordAutoShopWarnings()
        {
            List<HiddenAutoShopProcess> post = HiddenSessionGuard.SnapshotAutoShops();
            foreach (string w in HiddenSessionGuard.BuildStartupWarnings(_preflightAutoShops, post, Started ? Pi.dwProcessId : -1))
            {
                if (!_warnings.Contains(w))
                    _warnings.Add(w);
            }
        }

        public bool Launch(string exe, string hcpCopy, string workDir, int timeoutSeconds)
        {
            var clock = Stopwatch.StartNew();
            if (!CheckDesktopPreflight())
                return false;
            _preflightAutoShops = HiddenSessionGuard.SnapshotAutoShops();
            RecordAutoShopWarnings();
            if (!HiddenProjectLease.TryAcquire(hcpCopy, out _projectLease, out string? leaseError))
            {
                FatalError = leaseError;
                return false;
            }
            string deskName = "InovanceCapture_" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..6];
            Desktop = CreateDesktopW(deskName, IntPtr.Zero, IntPtr.Zero, 0, DESKTOP_ALL_ACCESS, IntPtr.Zero);
            if (Desktop == IntPtr.Zero)
            {
                FatalError = "E_DESKTOP_FAILED: CreateDesktop failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)
                    + "). A private desktop needs an interactive user session (WinSta0); services / session 0 cannot create one.";
                return false;
            }
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = deskName };
            var cmd = new StringBuilder("\"" + exe + "\" \"" + hcpCopy + "\"");
            if (!CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, workDir, ref si, out PROCESS_INFORMATION pi))
            {
                FatalError = "E_LAUNCH_FAILED: CreateProcess(AutoShop.exe) failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")";
                return false;
            }
            Pi = pi;
            Started = true;
            _registryRegistration = HiddenSessionRegistry.Register(Dispose);
            RecordAutoShopWarnings();
            int timeoutMs = timeoutSeconds * 1000;
            while (clock.ElapsedMilliseconds < timeoutMs && Main == IntPtr.Zero)
            {
                Main = FindMainFrameOnDesktop(Desktop, Pi.dwProcessId);
                if (Main == IntPtr.Zero)
                {
                    if (WaitForSingleObject(Pi.hProcess, 0) == 0)
                    {
                        FatalError = "E_PROCESS_EXITED: AutoShop.exe exited before opening the project (another AutoShop instance may be blocking a second launch, or a startup dialog appeared).";
                        RecordAutoShopWarnings();
                        return false;
                    }
                    Thread.Sleep(50);
                }
            }
            LaunchMs = clock.ElapsedMilliseconds;
            if (Main == IntPtr.Zero)
            {
                FatalError = $"E_TIMEOUT: AutoShop window with project '{Path.GetFileName(hcpCopy)}' did not appear within {timeoutSeconds}s.";
                RecordAutoShopWarnings();
                return false;
            }

            // Restore the frame, then wait until the project tree is populated instead of sleeping.
            ShowWindow(Main, SW_RESTORE);
            var readyClock = Stopwatch.StartNew();
            IntPtr tree = IntPtr.Zero;
            while (readyClock.ElapsedMilliseconds <= timeoutMs)
            {
                Dialogs.Observe(Desktop, Main);
                if (Dialogs.Blocking != null)
                {
                    FatalError = "E_BLOCKING_DIALOG: " + Dialogs.Blocking;
                    RecordAutoShopWarnings();
                    return false;
                }
                IntPtr t = FindVisibleChildByClass(Main, "SysTreeView32", exact: true);
                if (t != IntPtr.Zero && IsWindowEnabled(Main) && GuiSend(t, TVM_GETNEXTITEM, TVGN_ROOT, 0) != IntPtr.Zero)
                {
                    tree = t;
                    break;
                }
                Thread.Sleep(50);
            }
            ReadyMs = readyClock.ElapsedMilliseconds;
            if (tree == IntPtr.Zero)
            {
                FatalError = "E_TREE_NOT_FOUND: project tree (SysTreeView32) not found in AutoShop main window.";
                RecordAutoShopWarnings();
                return false;
            }
            Tree = tree;
            TextReader = CaptureDesktopGuard.DisableTreeTextReader(Environment.GetEnvironmentVariable(CaptureDesktopGuard.DisableTreeTextEnvVar))
                ? null
                : new TreeItemTextReader(Pi.dwProcessId);
            RecordAutoShopWarnings();
            return true;
        }

        // Fail fast before CreateDesktop on non-interactive contexts (service / session 0 /
        // invisible window station) instead of letting the failure surface later as a launch
        // timeout or a misleading error.
        private bool CheckDesktopPreflight()
        {
            try
            {
                if (!ProcessIdToSessionId((uint)Environment.ProcessId, out uint sessionId))
                    return true; // cannot determine: CreateDesktop stays the source of truth
                bool wsVisible = true;
                IntPtr hws = GetProcessWindowStation();
                if (hws != IntPtr.Zero &&
                    GetUserObjectInformationW(hws, 1 /* UOI_FLAGS */, out USEROBJECTFLAGS flags, Marshal.SizeOf<USEROBJECTFLAGS>(), out _))
                {
                    wsVisible = (flags.dwFlags & 0x0001 /* WSF_VISIBLE */) != 0;
                }
                string? err = CaptureDesktopGuard.Evaluate(sessionId, wsVisible);
                if (err == null) return true;
                FatalError = err;
                return false;
            }
            catch
            {
                return true;
            }
        }

        public void Dispose()
        {
            lock (_disposeSync)
            {
                if (_disposed) return;
                _disposed = true;
                try { _registryRegistration?.Dispose(); } catch { }
                _registryRegistration = null;
                try { TextReader?.Dispose(); } catch { }
                TextReader = null;
                if (Started)
                {
                    try { TerminateProcess(Pi.hProcess, 0); } catch { }
                    try { WaitForSingleObject(Pi.hProcess, 3000); } catch { }
                    try { CloseHandle(Pi.hThread); } catch { }
                    try { CloseHandle(Pi.hProcess); } catch { }
                    Started = false;
                }
                if (Desktop != IntPtr.Zero)
                {
                    try { CloseDesktop(Desktop); } catch { }
                    Desktop = IntPtr.Zero;
                }
                try { _projectLease?.Dispose(); } catch { }
                _projectLease = null;
            }
        }
    }

    // ------------------------------------------------------------------ tree / POU opening

    private static List<IntPtr> ExpandAndCollectTreeItems(IntPtr tree)
    {
        var items = new List<IntPtr>();
        var stack = new Stack<IntPtr>();
        var visited = new HashSet<long>();
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        if (root != IntPtr.Zero) stack.Push(root);
        while (stack.Count > 0)
        {
            IntPtr it = stack.Pop();
            if (!visited.Add(it.ToInt64())) continue;
            items.Add(it);
            GuiSend(tree, TVM_EXPAND, TVE_EXPAND, it.ToInt64());
            IntPtr child = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CHILD, it.ToInt64());
            if (child != IntPtr.Zero) stack.Push(child);
            IntPtr next = GuiSend(tree, TVM_GETNEXTITEM, TVGN_NEXT, it.ToInt64());
            if (next != IntPtr.Zero) stack.Push(next);
        }
        return items;
    }

    private static int FindVisibleRowOf(IntPtr tree, IntPtr item)
    {
        if (item == IntPtr.Zero) return -1;
        IntPtr cur = GuiSend(tree, TVM_GETNEXTITEM, TVGN_FIRSTVISIBLE, 0);
        for (int row = 0; cur != IntPtr.Zero && row < 250; row++)
        {
            if (cur == item) return row;
            cur = GuiSend(tree, TVM_GETNEXTITEM, TVGN_NEXTVISIBLE, cur.ToInt64());
        }
        return -1;
    }

    private static void DoubleClickTreeRow(IntPtr tree, int x, int y)
    {
        IntPtr lp = (IntPtr)((y << 16) | (x & 0xFFFF));
        GuiSend(tree, WM_LBUTTONDOWN, 1, lp.ToInt64());
        GuiSend(tree, WM_LBUTTONUP, 0, lp.ToInt64());
        Thread.Sleep(40);
        GuiSend(tree, WM_LBUTTONDBLCLK, 1, lp.ToInt64());
        GuiSend(tree, WM_LBUTTONUP, 0, lp.ToInt64());
    }

    private static bool WaitMdiEquals(HiddenGuiSession s, string pouName, int timeoutMs, out string current)
    {
        string mdi = "";
        var sw = Stopwatch.StartNew();
        while (true)
        {
            mdi = MdiChildText(s.Main);
            if (string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase)) { current = mdi; return true; }
            s.Dialogs.Observe(s.Desktop, s.Main);
            if (s.Dialogs.Blocking != null) { current = mdi; return false; }
            if (sw.ElapsedMilliseconds >= timeoutMs) break;
            Thread.Sleep(30);
        }
        current = mdi;
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    // Preferred POU opener: reads the caption of every expanded tree item (TVM_GETITEMW in the
    // AutoShop process), then for each item whose caption equals the target (case-insensitive)
    // ensures it is visible, double-clicks its row and waits for the MDI document title to match.
    // Deterministic and fast (no WM_CHAR type-ahead, no walking extra documents); items with the
    // same caption are tried in tree order. candidateCount=0 means no such caption exists.
    private static bool OpenPouByCaption(HiddenGuiSession s, string pouName, out string mdi, out int candidateCount)
    {
        candidateCount = 0;
        IntPtr tree = s.Tree;
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        TreeItemTextReader? reader = s.TextReader;
        if (reader is not { Available: true })
        {
            mdi = MdiChildText(s.Main);
            return false;
        }
        // Captions are not unique across the tree (AutoShop lists e.g. monitor-table items with the
        // same caption as a POU under 变量监控表). Prefer items that have children of their own
        // (a POU with networks) so the real POU is tried first; every candidate is still tried.
        var candidates = new List<(IntPtr Item, bool HasChild)>();
        foreach (IntPtr h in s.TreeItems.ToList())
        {
            string? caption = reader.TryGetText(tree, h);
            if (caption == null || !string.Equals(caption.Trim(), pouName, StringComparison.OrdinalIgnoreCase)) continue;
            bool hasChild = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CHILD, h.ToInt64()) != IntPtr.Zero;
            candidates.Add((h, hasChild));
        }
        candidateCount = candidates.Count;
        foreach ((IntPtr h, bool _) in candidates.OrderByDescending(c => c.HasChild))
        {
            GuiSend(tree, TVM_ENSUREVISIBLE, 0, h.ToInt64());
            int row = -1;
            WaitUntil(() => (row = FindVisibleRowOf(tree, h)) >= 0, 200, 20);
            if (row < 0) continue;
            IntPtr caret = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0);
            if (caret == h && root != IntPtr.Zero && root != h)
            {
                GuiSend(tree, TVM_SELECTITEM, TVGN_CARET, root.ToInt64());
                Thread.Sleep(20);
            }
            DoubleClickTreeRow(tree, Math.Max(10, s.TreeWidth - 12), row * s.ItemHeight + s.ItemHeight / 2);
            if (WaitMdiEquals(s, pouName, 1000, out mdi)) return true;
            if (s.Dialogs.Blocking != null) return false;
        }
        mdi = MdiChildText(s.Main);
        return false;
    }

    // Legacy opener used only when tree item captions cannot be read (TreeItemTextReader
    // unavailable): select the root, send the whole name as WM_CHAR type-ahead (synchronous) and
    // double-click the resulting caret row.
    private static bool TypeAheadOpenPou(HiddenGuiSession s, string pouName, out string mdi)
    {
        IntPtr tree = s.Tree;
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        if (root != IntPtr.Zero)
        {
            GuiSend(tree, TVM_SELECTITEM, TVGN_CARET, root.ToInt64());
            WaitUntil(() => GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0) == root, 250, 20);
        }
        foreach (char ch in pouName)
            GuiSend(tree, WM_CHAR, ch, 1);
        Thread.Sleep(200);
        IntPtr caretItem = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0);
        int row = FindVisibleRowOf(tree, caretItem);
        if (row < 0)
        {
            mdi = MdiChildText(s.Main);
            return false;
        }
        DoubleClickTreeRow(tree, Math.Max(10, s.TreeWidth - 12), row * s.ItemHeight + s.ItemHeight / 2);
        return WaitMdiEquals(s, pouName, 5000, out mdi);
    }

    private static bool BruteForceOpenPou(HiddenGuiSession s, string pouName, out string mdi, out string? warning)
    {
        // Fallback when the name is not a unique type-ahead prefix: walk the expanded tree and
        // double-click ONLY the row whose caption matches the target (when item text can be read;
        // caption-blind otherwise). The whole scan is bounded by CaptureFallbackDeadline.
        warning = "type-ahead lookup did not land on the target POU; used full tree scan fallback";
        IntPtr tree = s.Tree;
        IntPtr root = GuiSend(tree, TVM_GETNEXTITEM, TVGN_ROOT, 0);
        var clock = Stopwatch.StartNew();
        int deadlineMs = CaptureFallbackDeadline.ResolveMs();
        int scanned = 0, clicked = 0;
        foreach (IntPtr h in s.TreeItems.ToList())
        {
            if (clock.ElapsedMilliseconds >= deadlineMs)
            {
                warning = $"tree scan fallback deadline ({deadlineMs} ms) reached after {scanned} item(s), {clicked} clicked";
                break;
            }
            scanned++;
            string? caption = s.TextReader is { Available: true } reader ? reader.TryGetText(tree, h) : null;
            if (caption != null && !string.Equals(caption.Trim(), pouName, StringComparison.OrdinalIgnoreCase)) continue;
            GuiSend(tree, TVM_ENSUREVISIBLE, 0, h.ToInt64());
            Thread.Sleep(15);
            int row = FindVisibleRowOf(tree, h);
            if (row < 0) continue;
            IntPtr caret = GuiSend(tree, TVM_GETNEXTITEM, TVGN_CARET, 0);
            if (caret == h && root != IntPtr.Zero && root != h)
            {
                GuiSend(tree, TVM_SELECTITEM, TVGN_CARET, root.ToInt64());
                Thread.Sleep(15);
            }
            DoubleClickTreeRow(tree, Math.Max(10, s.TreeWidth - 12), row * s.ItemHeight + s.ItemHeight / 2);
            clicked++;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 800)
            {
                string cur = MdiChildText(s.Main);
                if (string.Equals(cur, pouName, StringComparison.OrdinalIgnoreCase)) { mdi = cur; return true; }
                s.Dialogs.Observe(s.Desktop, s.Main);
                if (s.Dialogs.Blocking != null) break;
                Thread.Sleep(30);
            }
            if (s.Dialogs.Blocking != null) break;
        }
        mdi = MdiChildText(s.Main);
        return string.Equals(mdi, pouName, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ scroll / capture

    private sealed class GuiScrollOutcome
    {
        public Dictionary<string, object?>? Info;
        public string? Warning;
    }

    // Scrolls the ladder view to the requested position using the view's real scrollbar range
    // (GetScrollInfo) so 'bottom' never overshoots into blank space and the caller gets the
    // resulting position back. Falls back to classic WM_VSCROLL commands if the view reports
    // no scroll information.
    private static int ReadScrollPos(IntPtr view, out SCROLLINFO si)
    {
        si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        GetScrollInfo(view, SB_VERT, ref si);
        return si.nPos;
    }

    // Moves the ladder view to 'target' using only real WM_VSCROLL commands (SB_TOP then
    // page/line steps), reading the scrollbar position back after every step so the result
    // is exact regardless of how the view interprets scroll codes. The iteration bound and
    // the overall wall-clock deadline (CaptureScrollDeadline) together bound worst-case time;
    // hitting either leaves the view at the last settled position.
    private static int ScrollViewTo(IntPtr view, int target, out SCROLLINFO finalSi, out bool deadlineHit)
    {
        deadlineHit = false;
        target = Math.Max(0, target);
        var clock = Stopwatch.StartNew();
        int deadlineMs = CaptureScrollDeadline.ResolveMs();
        // Anchor from the nearer end: 'bottom' / high ratio targets jump with SB_BOTTOM and step
        // back up a few pages, top / low ratio targets start with SB_TOP. Starting from the top
        // for 'bottom' cost one WM_VSCROLL round-trip per page across the whole scroll range.
        ReadScrollPos(view, out SCROLLINFO probe);
        bool anchorBottom = probe.nMax > probe.nMin && target > (probe.nMin + probe.nMax) / 2;
        GuiSend(view, WM_VSCROLL, anchorBottom ? SB_BOTTOM : SB_TOP, 0);
        ReadScrollPos(view, out SCROLLINFO si);
        var anchorClock = Stopwatch.StartNew();
        int prev = si.nPos, stable = 0;
        while (anchorClock.ElapsedMilliseconds < 800)
        {
            Thread.Sleep(15);
            ReadScrollPos(view, out si);
            if (si.nPos == prev) stable++; else stable = 0;
            prev = si.nPos;
            if (anchorBottom && si.nPos >= si.nMax - Math.Max(1, si.nPage) + 1) break;
            if (!anchorBottom && si.nPos <= si.nMin) break;
            if (stable >= 2) break;
        }
        if (si.nPos != target)
        {
            // Suppress paints while stepping through pages/lines: each synchronous WM_VSCROLL
            // otherwise triggers a full ladder repaint (~140 ms per step on a 250% display).
            GuiSend(view, WM_SETREDRAW, 0, 0);
            try
            {
                bool lineOnly = false;
                for (int i = 0; i < 4000 && si.nPos != target; i++)
                {
                    if (clock.ElapsedMilliseconds >= deadlineMs)
                    {
                        deadlineHit = true;
                        break;
                    }
                    int remain = target - si.nPos;
                    long page = Math.Max(1, si.nPage);
                    long abs = Math.Abs(remain);
                    bool down = remain > 0;
                    bool usePage = !lineOnly && abs >= page;
                    int primary = usePage ? (down ? SB_PAGEDOWN : SB_PAGEUP) : (down ? SB_LINEDOWN : SB_LINEUP);
                    int secondary = usePage ? (down ? SB_LINEDOWN : SB_LINEUP) : (down ? SB_PAGEDOWN : SB_PAGEUP);
                    int before = si.nPos;
                    GuiSend(view, WM_VSCROLL, primary, 0);
                    ReadScrollPos(view, out si);
                    if (si.nPos == before)
                    {
                        GuiSend(view, WM_VSCROLL, secondary, 0);
                        ReadScrollPos(view, out si);
                        if (si.nPos == before) break; // view cannot move further
                    }
                    else if (usePage && (si.nPos > target) != down)
                    {
                        // A page step overshot the target: switch to single-line steps so we converge.
                        lineOnly = true;
                    }
                }
            }
            finally
            {
                GuiSend(view, WM_SETREDRAW, 1, 0);
                RedrawWindow(view, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN);
            }
        }
        // Let the position settle: wait until two consecutive reads agree (instead of a fixed sleep).
        var settleClock = Stopwatch.StartNew();
        int last = si.nPos, settleStable = 0;
        while (settleClock.ElapsedMilliseconds < 400)
        {
            Thread.Sleep(15);
            ReadScrollPos(view, out SCROLLINFO cur);
            if (cur.nPos == last) { if (++settleStable >= 2) break; }
            else { last = cur.nPos; settleStable = 0; }
        }
        ReadScrollPos(view, out si);
        finalSi = si;
        return si.nPos;
    }

    private static GuiScrollOutcome ApplyCaptureScroll(HiddenGuiSession s, string scroll)
    {
        var outcome = new GuiScrollOutcome();
        if (scroll == "none") return outcome;
        IntPtr main = s.Main;
        IntPtr view = FindVisibleChildByClass(main, "FrameOrView");
        if (view == IntPtr.Zero)
        {
            outcome.Warning = "ladder view (FrameOrView) not found; scroll skipped";
            return outcome;
        }
        var si = new SCROLLINFO { cbSize = (uint)Marshal.SizeOf<SCROLLINFO>(), fMask = SIF_ALL };
        bool got = GetScrollInfo(view, SB_VERT, ref si);
        if (!got || si.nMax <= si.nMin || si.nPage <= 0)
        {
            // No usable scrollbar info: legacy message based scrolling, reported as unsupported.
            if (scroll == "top") { GuiSend(view, WM_VSCROLL, SB_TOP, 0); Thread.Sleep(120); }
            else if (scroll == "bottom") { GuiSend(view, WM_VSCROLL, SB_BOTTOM, 0); Thread.Sleep(300); }
            else if (scroll.StartsWith("page:", StringComparison.Ordinal))
            {
                int n = int.Parse(scroll[5..], CultureInfo.InvariantCulture);
                GuiSend(view, WM_VSCROLL, SB_TOP, 0);
                Thread.Sleep(150);
                for (int i = 0; i < n; i++)
                {
                    GuiSend(view, WM_VSCROLL, SB_PAGEDOWN, 0);
                    Thread.Sleep(80);
                }
                Thread.Sleep(150);
            }
            outcome.Info = new Dictionary<string, object?> { ["hasScrollbar"] = false, ["requested"] = scroll };
            outcome.Warning = "vertical scrollbar info unavailable; used legacy scroll commands";
            return outcome;
        }

        int maxScroll = Math.Max(si.nMin, si.nMax - si.nPage + 1);
        int target = si.nPos;
        if (scroll == "top") target = si.nMin;
        else if (scroll == "bottom") target = maxScroll;
        else if (scroll.StartsWith("page:", StringComparison.Ordinal))
        {
            int n = int.Parse(scroll[5..], CultureInfo.InvariantCulture);
            long pos = (long)si.nMin + (long)n * Math.Max(1, si.nPage);
            target = (int)Math.Min((long)maxScroll, pos);
        }
        else if (scroll.StartsWith("ratio:", StringComparison.Ordinal))
        {
            double r = double.Parse(scroll[6..], CultureInfo.InvariantCulture);
            target = si.nMin + (int)Math.Round(maxScroll * r);
        }
        target = Math.Clamp(target, si.nMin, maxScroll);

        int settled = ScrollViewTo(view, target, out SCROLLINFO final, out bool deadlineHit);

        outcome.Info = new Dictionary<string, object?>
        {
            ["hasScrollbar"] = true,
            ["requested"] = scroll,
            ["target"] = target,
            ["position"] = settled,
            ["min"] = final.nMin,
            ["max"] = final.nMax,
            ["page"] = final.nPage,
            ["maxScroll"] = maxScroll
        };
        if (deadlineHit)
            outcome.Warning = $"scroll deadline ({CaptureScrollDeadline.ResolveMs()} ms) reached; settled at {settled} (requested {target})";
        else if (settled != target)
            outcome.Warning = $"scroll position settled at {settled} (requested {target})";
        return outcome;
    }

    private static byte[]? CaptureWindowPng(IntPtr hwnd, string crop, out int width, out int height, out string? error, out string? warning)
    {
        width = height = 0;
        error = null;
        warning = null;
        if (!GetWindowRect(hwnd, out RECT r)) { error = "E_CAPTURE_FAILED: GetWindowRect failed"; return null; }
        int w = Math.Max(1, r.R - r.L), h = Math.Max(1, r.B - r.T);

        // "ladder" crop: keep only the visible ladder view area, relative to the main window.
        int cropX = 0, cropY = 0, cropW = w, cropH = h;
        if (crop == "ladder")
        {
            IntPtr view = FindVisibleChildByClass(hwnd, "FrameOrView");
            if (view != IntPtr.Zero && GetWindowRect(view, out RECT vr))
            {
                if (ClampCropRect(w, h, vr.L - r.L, vr.T - r.T, vr.R - vr.L, vr.B - vr.T, out int ox, out int oy, out int ow, out int oh))
                {
                    cropX = ox; cropY = oy; cropW = ow; cropH = oh;
                }
                else warning = "ladder view rectangle is empty or outside the window; captured the full window";
            }
            else warning = "ladder view (FrameOrView) not found; captured the full window";
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = h, // bottom-up
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };
        IntPtr dib = CreateDIBSection(memDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            error = "E_CAPTURE_FAILED: CreateDIBSection failed (win32=" + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ")";
            return null;
        }
        IntPtr old = SelectObject(memDc, dib);
        bool printed = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
        if (!printed)
        {
            Thread.Sleep(140);
            printed = PrintWindow(hwnd, memDc, 0);
        }
        byte[]? png = null;
        try
        {
            if (!printed)
            {
                error = "E_CAPTURE_FAILED: PrintWindow returned false for the AutoShop window";
                return null;
            }
            byte[] raw = new byte[w * h * 4];
            Marshal.Copy(bits, raw, 0, raw.Length);
            png = EncodePngFromBgraBottomUpCropped(raw, w, h, cropX, cropY, cropW, cropH);
            width = cropW;
            height = cropH;
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(dib);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        return png;
    }

    private static string? TrySaveFailureScreenshot(IntPtr main, string projectStem)
    {
        if (main == IntPtr.Zero) return null;
        try
        {
            byte[]? png = CaptureWindowPng(main, "window", out _, out _, out _, out _);
            if (png == null || png.Length == 0) return null;
            string dir = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "captures");
            Directory.CreateDirectory(dir);
            string file = $"fail_{SanitizeFileName(projectStem)}_{DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)}.png";
            string path = Path.Combine(dir, file);
            File.WriteAllBytes(path, png);
            return path;
        }
        catch { return null; }
    }

    // Copies a project for hidden-desktop GUI work, skipping archives, timestamped backups and
    // compile artifact folders (none of them are needed to open the .hcp in AutoShop).
    private static void CopyDirectoryForGuiCapture(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (ShouldSkipGuiCaptureCopyFile(name)) continue;
            File.Copy(file, Path.Combine(dstDir, name), overwrite: true);
        }
        foreach (string dir in Directory.EnumerateDirectories(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (ShouldSkipGuiCaptureCopyDirectory(name)) continue;
            CopyDirectoryForGuiCapture(dir, Path.Combine(dstDir, name));
        }
    }

    // Applies the requested client-area size to the hidden AutoShop frame. windowWidth/windowHeight
    // are client (content) dimensions; the outer frame comes from AdjustWindowRectEx and the client
    // size is clamped to the primary display so a request larger than the screen is reported instead
    // of silently coming back smaller.
    private static string? ApplyCaptureWindowSize(HiddenGuiSession s, int desiredClientW, int desiredClientH)
    {
        IntPtr main = s.Main;
        int style = GetWindowLongW(main, GWL_STYLE);
        int exStyle = GetWindowLongW(main, GWL_EXSTYLE);
        int outerW = desiredClientW, outerH = desiredClientH;
        int frameW = 0, frameH = 0;
        RECT rc = new() { L = 0, T = 0, R = desiredClientW, B = desiredClientH };
        if (AdjustWindowRectEx(ref rc, (uint)style, false, (uint)exStyle))
        {
            outerW = rc.R - rc.L; outerH = rc.B - rc.T;
            frameW = outerW - desiredClientW; frameH = outerH - desiredClientH;
        }
        int screenW = GetSystemMetrics(SM_CXSCREEN), screenH = GetSystemMetrics(SM_CYSCREEN);
        var (clientW, clientH, clamped) = ClampCaptureClientSize(desiredClientW, desiredClientH, frameW, frameH, screenW, screenH);
        if (clamped)
        {
            RECT rc2 = new() { L = 0, T = 0, R = clientW, B = clientH };
            if (AdjustWindowRectEx(ref rc2, (uint)style, false, (uint)exStyle))
            {
                outerW = rc2.R - rc2.L; outerH = rc2.B - rc2.T;
            }
            else { outerW = clientW; outerH = clientH; }
        }
        SetWindowPos(main, IntPtr.Zero, 0, 0, outerW, outerH, SWP_NOZORDER | SWP_SHOWWINDOW);
        int actualW = 0, actualH = 0;
        WaitUntil(() =>
        {
            if (!GetWindowRect(main, out RECT r)) return true;
            actualW = r.R - r.L; actualH = r.B - r.T;
            return Math.Abs(actualW - outerW) <= 2 && Math.Abs(actualH - outerH) <= 2;
        }, 600, 20);
        string? warning = null;
        if (clamped)
            warning = $"window clamped to {clientW}x{clientH} client ({outerW}x{outerH} outer) to fit the {screenW}x{screenH} display (requested client {desiredClientW}x{desiredClientH})";
        if (actualW > 0 && (Math.Abs(actualW - outerW) > 2 || Math.Abs(actualH - outerH) > 2))
        {
            string msg = $"window settled at {actualW}x{actualH} (requested outer {outerW}x{outerH}, client target {clientW}x{clientH})";
            warning = CombineWarnings(warning, msg);
        }
        return warning;
    }

    // ------------------------------------------------------------------ core session

    private static GuiCaptureRunResult MarkAllFailed(List<GuiCaptureTask> tasks, GuiCaptureRunResult run, string error)
    {
        foreach (GuiCaptureTask t in tasks)
            run.Shots.Add(new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Crop = t.Crop, Error = error });
        return run;
    }

    private GuiCaptureRunResult RunGuiCapture(string sourceProjectDir, string hcpFileName, List<GuiCaptureTask> tasks,
        int winW, int winH, int timeoutSeconds, bool overwrite, string projectStem)
    {
        var run = new GuiCaptureRunResult();
        var shots = run.Shots;
        var totalClock = Stopwatch.StartNew();
        long copyMs = 0, shotsMs = 0, windowMs = 0, treeExpandMs = 0;
        string tempRoot = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "gui_capture",
            DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);
        string projCopy = Path.Combine(tempRoot, "project");
        var session = new HiddenGuiSession(tempRoot, projCopy);
        try
        {
            var copyClock = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(tempRoot);
                CopyDirectoryForGuiCapture(sourceProjectDir, projCopy);
            }
            catch (Exception ex)
            {
                run.FatalError = $"E_COPY_FAILED: could not copy project to temp folder (is AutoShop holding an exclusive lock on it?): {ex.Message}";
                return MarkAllFailed(tasks, run, run.FatalError);
            }
            copyMs = copyClock.ElapsedMilliseconds;
            string hcpCopy = Path.Combine(projCopy, hcpFileName);
            if (!File.Exists(hcpCopy))
            {
                run.FatalError = "E_HCP_MISSING: copied project does not contain " + hcpFileName;
                return MarkAllFailed(tasks, run, run.FatalError);
            }
            string exe = Path.Combine(AutoShopDir, "AutoShop.exe");
            if (!File.Exists(exe))
            {
                run.FatalError = "E_AUTOSHOP_MISSING: AutoShop.exe not found in " + AutoShopDir;
                return MarkAllFailed(tasks, run, run.FatalError);
            }

            bool launched = session.Launch(exe, hcpCopy, AutoShopDir, timeoutSeconds);
            run.Warnings.AddRange(session.Warnings);
            if (!launched)
            {
                run.FatalError = session.FatalError;
                if (session.Main != IntPtr.Zero)
                    run.FailureScreenshotPath = TrySaveFailureScreenshot(session.Main, projectStem);
                return MarkAllFailed(tasks, run, run.FatalError ?? "E_LAUNCH_FAILED");
            }
            if (session.TextReader is not { Available: true })
                run.Warnings.Add("tree caption reader unavailable; using legacy type-ahead / caption-blind fallback opener");

            var windowClock = Stopwatch.StartNew();
            string? sizeWarning = ApplyCaptureWindowSize(session, winW, winH);
            if (sizeWarning != null) run.Warnings.Add(sizeWarning);
            windowMs = windowClock.ElapsedMilliseconds;

            IntPtr tree = session.Tree;
            var expandClock = Stopwatch.StartNew();
            session.TreeItems = ExpandAndCollectTreeItems(tree);
            int itemH = (int)GuiSend(tree, TVM_GETITEMHEIGHT, 0, 0);
            if (itemH <= 0) itemH = 20;
            session.ItemHeight = itemH;
            GetClientRect(tree, out RECT cr);
            int treeW = cr.R - cr.L;
            if (treeW < 30) treeW = 180;
            session.TreeWidth = treeW;
            // focus the tree with a single click on the first visible row
            IntPtr lp0 = (IntPtr)(((itemH / 2) << 16) | ((Math.Max(10, treeW - 10)) & 0xFFFF));
            GuiSend(tree, WM_LBUTTONDOWN, 1, lp0.ToInt64());
            GuiSend(tree, WM_LBUTTONUP, 0, lp0.ToInt64());
            Thread.Sleep(40);
            treeExpandMs = expandClock.ElapsedMilliseconds;

            var shotsClock = Stopwatch.StartNew();
            foreach (GuiCaptureTask t in tasks)
            {
                if (session.Dialogs.Blocking != null)
                {
                    shots.Add(new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Crop = t.Crop, Error = "E_BLOCKING_DIALOG: " + session.Dialogs.Blocking });
                    continue;
                }
                int dialogsBefore = session.Dialogs.Closed.Count;
                var shotClock = Stopwatch.StartNew();
                var shot = new GuiCaptureShot { PouName = t.PouName, Scroll = t.Scroll, Crop = t.Crop };
                shots.Add(shot);
                try
                {
                    string mdi = "";
                    bool opened;
                    if (session.TextReader is { Available: true })
                    {
                        opened = OpenPouByCaption(session, t.PouName, out mdi, out int candidates);
                        if (!opened && session.Dialogs.Blocking == null && candidates == 0)
                            shot.Warning = CombineWarnings(shot.Warning, $"no tree item with caption '{t.PouName}' was found");
                    }
                    else
                    {
                        opened = TypeAheadOpenPou(session, t.PouName, out mdi);
                        bool dialogBlocked = session.Dialogs.Blocking != null;
                        if (!opened && !dialogBlocked)
                        {
                            string? fallbackWarning;
                            opened = BruteForceOpenPou(session, t.PouName, out mdi, out fallbackWarning);
                            if (opened) shot.Warning = fallbackWarning;
                            else if (fallbackWarning != null) shot.Warning = CombineWarnings(shot.Warning, fallbackWarning);
                            // expand-all again in case the scan collapsed things (only after a real scan)
                            session.TreeItems = ExpandAndCollectTreeItems(tree);
                        }
                    }
                    shot.OpenedPou = mdi;
                    if (session.Dialogs.Blocking != null)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                        shot.Error = "E_BLOCKING_DIALOG: " + session.Dialogs.Blocking;
                        run.FatalError ??= shot.Error;
                        continue;
                    }
                    if (!opened)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                        shot.Error = $"E_POU_NOT_OPENED: double-clicking the tree could not open '{t.PouName}' (current document={mdi}).";
                        shot.TotalMs = shotClock.ElapsedMilliseconds;
                        continue;
                    }
                    shot.OpenMs = shotClock.ElapsedMilliseconds;
                    // Wait until the ladder view exists (instead of a fixed 450 ms sleep).
                    WaitUntil(() => FindVisibleChildByClass(session.Main, "FrameOrView") != IntPtr.Zero, 1500, 25);
                    session.Dialogs.Observe(session.Desktop, session.Main);
                    if (session.Dialogs.Blocking != null)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                        shot.Error = "E_BLOCKING_DIALOG: " + session.Dialogs.Blocking;
                        run.FatalError ??= shot.Error;
                        continue;
                    }
                    GuiScrollOutcome so = ApplyCaptureScroll(session, t.Scroll);
                    shot.ScrollInfo = so.Info;
                    shot.ScrollMs = shotClock.ElapsedMilliseconds - shot.OpenMs;
                    if (so.Warning != null) shot.Warning = CombineWarnings(shot.Warning, so.Warning);
                    string outPng = t.OutPng;
                    bool explicitTarget = !t.UseDefaultOutPng && !string.IsNullOrWhiteSpace(outPng);
                    if (!explicitTarget)
                    {
                        outPng = DefaultCapturePngPath(projectStem, t.PouName, CaptureTag(t.Crop, t.Scroll));
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPng))!);
                    }
                    else
                    {
                        // Re-check right before the capture: the target may have appeared or been
                        // replaced while the hidden AutoShop was starting.
                        var outCheck = CheckCaptureOutputPath(outPng, sourceProjectDir, overwrite);
                        if (!outCheck.Ok)
                        {
                            shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                            shot.Error = outCheck.Error ?? "INVALID_ARGUMENT: outputPng rejected by the output policy.";
                            continue;
                        }
                        outPng = outCheck.FullPath;
                    }
                    byte[]? png = CaptureWindowPng(session.Main, t.Crop, out int w, out int h, out string? capErr, out string? cropWarn);
                    if (cropWarn != null) shot.Warning = CombineWarnings(shot.Warning, cropWarn);
                    if (png == null || png.Length == 0)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                        shot.Error = capErr ?? "E_CAPTURE_FAILED: PrintWindow returned no pixels.";
                        continue;
                    }
                    // Temp file + atomic replace; an existing explicit target was already backed up
                    // under the transaction artifact-backups folder (WriteBytes does both).
                    ArtifactWriteResult writeRes = ArtifactOutputs.WriteBytes(new TransactionStore(), outPng, png,
                        overwrite: overwrite || !explicitTarget);
                    if (!writeRes.Ok)
                    {
                        shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                        shot.Error = writeRes.Error ?? "ARTIFACT_WRITE_FAILED: could not write the PNG.";
                        continue;
                    }
                    shot.Ok = true;
                    shot.PngPath = Path.GetFullPath(outPng);
                    shot.Overwritten = writeRes.Record.Overwritten;
                    shot.BackupPath = writeRes.Record.BackupPath;
                    shot.Width = w;
                    shot.Height = h;
                    shot.Bytes = png.Length;
                    shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                    shot.CaptureMs = shotClock.ElapsedMilliseconds - shot.OpenMs - shot.ScrollMs;
                    shot.TotalMs = shotClock.ElapsedMilliseconds;
                }
                catch (Exception ex)
                {
                    shot.Warning = AppendDialogs(shot.Warning, session.Dialogs.Closed, dialogsBefore);
                    shot.Error = "E_CAPTURE_EXCEPTION: " + ex.Message;
                    shot.TotalMs = shotClock.ElapsedMilliseconds;
                }
            }
            shotsMs = shotsClock.ElapsedMilliseconds;

            if ((run.FatalError != null || shots.Any(x => !x.Ok)) && session.Main != IntPtr.Zero)
                run.FailureScreenshotPath = TrySaveFailureScreenshot(session.Main, projectStem);

            run.Timing = new Dictionary<string, object?>
            {
                ["copyMs"] = copyMs,
                ["launchMs"] = session.LaunchMs,
                ["mainWindowMs"] = session.MainWindowMs,
                ["treeReadyMs"] = session.ReadyMs,
                ["windowMs"] = windowMs,
                ["treeExpandMs"] = treeExpandMs,
                ["shotsMs"] = shotsMs,
                ["totalMs"] = totalClock.ElapsedMilliseconds
            };
            return run;
        }
        finally
        {
            session.Dispose();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); break; }
                catch { Thread.Sleep(250); }
            }
        }
    }

    private static string? AppendDialogs(string? warning, List<string> closedDialogs, int fromIndex)
    {
        if (closedDialogs.Count <= fromIndex) return warning;
        string closed = "closed unexpected dialog(s): " + string.Join("; ", closedDialogs.Skip(fromIndex));
        return CombineWarnings(warning, closed);
    }

    private static string? CaptureTag(string crop, string scroll)
    {
        string tag = (crop == "ladder" ? "ladder_" : "") + (scroll == "top" ? "" : scroll);
        return tag.Length == 0 ? null : tag;
    }

    // ------------------------------------------------------------------ worker actions

    private object BuildShotDto(GuiCaptureShot s, string? fatalError)
    {
        string? err = s.Ok ? null : (s.Error ?? fatalError ?? "E_CAPTURE_FAILED");
        return new
        {
            pouName = s.PouName,
            scroll = s.Scroll,
            crop = s.Crop,
            ok = s.Ok,
            openedPou = s.OpenedPou,
            pngPath = s.PngPath,
            width = s.Width,
            height = s.Height,
            bytes = s.Bytes,
            scrollInfo = s.ScrollInfo,
            warning = s.Warning,
            errorCode = err == null ? null : err.Split(':')[0],
            error = err,
            overwritten = s.Overwritten,
            backupPath = s.BackupPath,
            timings = new Dictionary<string, object?>
            {
                ["openMs"] = s.OpenMs,
                ["scrollMs"] = s.ScrollMs,
                ["captureMs"] = s.CaptureMs,
                ["totalMs"] = s.TotalMs
            }
        };
    }

    private object HandleCaptureLadder(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string defaultPou = (GetStr(args, "pouName") ?? "MAIN").Trim();
        if (defaultPou.Length == 0) defaultPou = "MAIN";
        string defaultScroll = NormalizeCaptureScroll(GetStr(args, "scroll"));
        string crop = NormalizeCaptureCrop(GetStr(args, "crop"));
        string? outPngArg = GetStr(args, "outputPng");
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        int winW = Math.Clamp(GetIntArg(args, "windowWidth", 1600), 640, 3840);
        int winH = Math.Clamp(GetIntArg(args, "windowHeight", 1000), 480, 2160);
        int timeout = Math.Clamp(GetIntArg(args, "timeoutSeconds", 30), 5, 120);
        var sw = Stopwatch.StartNew();

        // Build the shot list: 'shots' (objects) > 'pouNames' (strings) > single 'pouName'.
        var tasks = new List<GuiCaptureTask>();
        JsonElement shotsEl = default, pnsEl = default;
        bool hasShotsArray = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("shots", out shotsEl) && shotsEl.ValueKind == JsonValueKind.Array;
        bool hasPouNamesArray = !hasShotsArray && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("pouNames", out pnsEl) && pnsEl.ValueKind == JsonValueKind.Array;
        if (hasShotsArray)
        {
            int idx = 0;
            foreach (JsonElement item in shotsEl.EnumerateArray())
            {
                idx++;
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"shots[{idx}] must be an object like {{\"pouName\":\"MAIN\",\"scroll\":\"top\"}}.");
                string? pn = item.TryGetProperty("pouName", out JsonElement pnEl) && pnEl.ValueKind == JsonValueKind.String ? pnEl.GetString() : null;
                string? sc = item.TryGetProperty("scroll", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.String ? scEl.GetString() : null;
                string? op = item.TryGetProperty("outputPng", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String ? opEl.GetString() : null;
                tasks.Add(new GuiCaptureTask
                {
                    PouName = string.IsNullOrWhiteSpace(pn) ? defaultPou : pn!.Trim(),
                    Scroll = string.IsNullOrWhiteSpace(sc) ? defaultScroll : NormalizeCaptureScroll(sc),
                    Crop = crop,
                    OutPng = string.IsNullOrWhiteSpace(op) ? "" : op!.Trim(),
                    UseDefaultOutPng = string.IsNullOrWhiteSpace(op)
                });
            }
        }
        else if (hasPouNamesArray)
        {
            foreach (JsonElement item in pnsEl.EnumerateArray())
            {
                string? pn = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (string.IsNullOrWhiteSpace(pn))
                    throw new ArgumentException("pouNames entries must be non-empty strings.");
                tasks.Add(new GuiCaptureTask
                {
                    PouName = pn!.Trim(),
                    Scroll = defaultScroll,
                    Crop = crop,
                    OutPng = "",
                    UseDefaultOutPng = true
                });
            }
        }
        else
        {
            tasks.Add(new GuiCaptureTask
            {
                PouName = defaultPou,
                Scroll = defaultScroll,
                Crop = crop,
                OutPng = string.IsNullOrWhiteSpace(outPngArg) ? "" : outPngArg!.Trim(),
                UseDefaultOutPng = string.IsNullOrWhiteSpace(outPngArg)
            });
        }
        if (tasks.Count == 0)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_EMPTY_SHOTS",
                error = "No shots requested: 'shots'/'pouNames' was empty and no pouName was provided."
            };
        }
        if (tasks.Count > 20)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_TOO_MANY_SHOTS",
                error = $"Too many shots requested ({tasks.Count}); at most 20 screenshots per call are supported."
            };
        }
        // A single 'shots' entry still accepts the top-level outputPng as its target.
        if (tasks.Count == 1 && tasks[0].UseDefaultOutPng && !string.IsNullOrWhiteSpace(outPngArg))
        {
            tasks[0].OutPng = outPngArg!.Trim();
            tasks[0].UseDefaultOutPng = false;
        }

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);

        // Validate every explicit output target BEFORE any GUI work (fail-closed: no temp project
        // copy, no AutoShop launch) and require distinct targets so shots cannot overwrite each other.
        var explicitTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GuiCaptureTask t in tasks)
        {
            if (t.UseDefaultOutPng || string.IsNullOrWhiteSpace(t.OutPng)) continue;
            var targetCheck = CheckCaptureOutputPath(t.OutPng, ws.ProjectDir, overwrite);
            if (!targetCheck.Ok)
            {
                return new
                {
                    ok = false, action = CaptureLadderAction, errorCode = targetCheck.Code,
                    error = targetCheck.Error, projectPath, hcpPath = ws.HcpPath
                };
            }
            if (!explicitTargets.Add(targetCheck.FullPath))
            {
                return new
                {
                    ok = false, action = CaptureLadderAction, errorCode = ProjectToolCodes.InvalidArgument,
                    error = $"INVALID_ARGUMENT: duplicate outputPng target '{targetCheck.FullPath}'; every shot needs its own file.",
                    projectPath, hcpPath = ws.HcpPath
                };
            }
            t.OutPng = targetCheck.FullPath;
        }
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        var peuNames = new List<string>();
        foreach (var rec in HcpProjectXml.GetFileRecords(doc))
        {
            if (!string.IsNullOrWhiteSpace(rec.Caption) && !peuNames.Contains(rec.Caption, StringComparer.OrdinalIgnoreCase))
                peuNames.Add(rec.Caption);
        }
        var missing = tasks.Select(t => t.PouName)
            .Where(n => !peuNames.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length > 0)
        {
            return new
            {
                ok = false, action = CaptureLadderAction, errorCode = "E_POU_NOT_FOUND",
                error = $"POU(s) not found in project '{ws.ProjectName}': {string.Join(", ", missing)}.",
                missingPous = missing,
                availablePous = peuNames.Take(25).ToArray()
            };
        }
        foreach (GuiCaptureTask t in tasks)
            t.PouName = peuNames.First(n => string.Equals(n, t.PouName, StringComparison.OrdinalIgnoreCase));

        GuiCaptureRunResult run = RunGuiCapture(ws.ProjectDir, Path.GetFileName(ws.HcpPath), tasks, winW, winH, timeout, overwrite, ws.ProjectName);
        List<GuiCaptureShot> shots = run.Shots;
        string? fatalError = run.FatalError;
        sw.Stop();
        var shotDtos = new List<object>();
        foreach (GuiCaptureShot s in shots) shotDtos.Add(BuildShotDto(s, fatalError));
        GuiCaptureShot first = shots[0];
        GuiCaptureShot? firstFailed = shots.FirstOrDefault(s => !s.Ok);
        int succeeded = shots.Count(s => s.Ok);
        string? errText = firstFailed == null ? null : (firstFailed.Error ?? fatalError ?? "E_CAPTURE_FAILED");
        return new
        {
            ok = firstFailed == null,
            action = CaptureLadderAction,
            projectPath,
            hcpPath = ws.HcpPath,
            pouName = first.PouName,
            scroll = first.Scroll,
            crop = first.Crop,
            pngPath = first.PngPath,
            width = first.Width,
            height = first.Height,
            bytes = first.Bytes,
            openedPou = first.OpenedPou,
            scrollInfo = first.ScrollInfo,
            warning = first.Warning,
            warnings = run.Warnings.ToArray(),
            errorCode = errText == null ? null : errText.Split(':')[0],
            error = errText,
            elapsedMs = sw.ElapsedMilliseconds,
            timing = run.Timing,
            failureScreenshotPath = run.FailureScreenshotPath,
            succeeded,
            failed = shots.Count - succeeded,
            overwritten = first.Overwritten,
            backupPath = first.BackupPath,
            shots = shotDtos,
            result = tasks.Count == 1 ? shotDtos[0] : null
        };
    }

    // ------------------------------------------------------------------ gui_probe (read-only)

    private static Dictionary<string, object?> DescribeWindow(IntPtr h)
    {
        GetWindowRect(h, out RECT r);
        GetClientRect(h, out RECT cr);
        uint wpid = 0;
        GetWindowThreadProcessId(h, out wpid);
        return new Dictionary<string, object?>
        {
            ["hwnd"] = h.ToInt64(),
            ["class"] = WindowClass(h),
            ["title"] = Clip(WindowText(h), 200),
            ["rect"] = new[] { r.L, r.T, r.R, r.B },
            ["clientSize"] = new[] { cr.R - cr.L, cr.B - cr.T },
            ["visible"] = IsWindowVisible(h),
            ["enabled"] = IsWindowEnabled(h),
            ["pid"] = (int)wpid,
            ["ctrlId"] = GetDlgCtrlID(h)
        };
    }

    private static List<object> CollectChildWindows(IntPtr parent, int max, List<string> warnings)
    {
        var list = new List<object>();
        bool truncated = false;
        EnumChildWindows(parent, (h, l) =>
        {
            if (list.Count >= max) { truncated = true; return false; }
            GetWindowRect(h, out RECT r);
            list.Add(new Dictionary<string, object?>
            {
                ["hwnd"] = h.ToInt64(),
                ["class"] = WindowClass(h),
                ["text"] = Clip(WindowText(h), 120),
                ["ctrlId"] = GetDlgCtrlID(h),
                ["rect"] = new[] { r.L, r.T, r.R, r.B },
                ["visible"] = IsWindowVisible(h),
                ["enabled"] = IsWindowEnabled(h)
            });
            return true;
        }, IntPtr.Zero);
        if (truncated) warnings.Add($"childWindows truncated at {max} entries");
        return list;
    }

    private static void ProbeMenuRecursive(IntPtr hMenu, int depth, int maxItems, List<object> list)
    {
        if (hMenu == IntPtr.Zero || depth > 4) return;
        int count = GetMenuItemCount(hMenu);
        for (int i = 0; i < count && list.Count < maxItems; i++)
        {
            var mii = new MENUITEMINFOW
            {
                cbSize = (uint)Marshal.SizeOf<MENUITEMINFOW>(),
                fMask = MIIM_STATE | MIIM_ID | MIIM_SUBMENU | MIIM_FTYPE | MIIM_STRING
            };
            IntPtr buf = Marshal.AllocHGlobal(512 * 2);
            try
            {
                for (int k = 0; k < 512; k++) Marshal.WriteInt16(buf, k * 2, 0);
                mii.dwTypeData = buf;
                mii.cch = 511;
                if (!GetMenuItemInfoW(hMenu, (uint)i, true, ref mii)) continue;
                string text = Marshal.PtrToStringUni(buf) ?? "";
                bool sep = (mii.fType & MFT_SEPARATOR) != 0;
                bool disabled = (mii.fState & MFS_DISABLED) == MFS_DISABLED;
                bool checkedState = (mii.fState & MFS_CHECKED) != 0;
                list.Add(new Dictionary<string, object?>
                {
                    ["depth"] = depth,
                    ["index"] = i,
                    ["id"] = (int)mii.wID,
                    ["text"] = Clip(text, 120),
                    ["separator"] = sep,
                    ["submenu"] = mii.hSubMenu != IntPtr.Zero,
                    ["enabled"] = !disabled,
                    ["checked"] = checkedState
                });
                if (mii.hSubMenu != IntPtr.Zero) ProbeMenuRecursive(mii.hSubMenu, depth + 1, maxItems, list);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // Read-only probe of the AutoShop GUI started on a private desktop: main window/desktop window
    // inventory, child-window tree (dock panes, toolbars, tree views, status bars ...) and the
    // classic HMENU menu tree when the version exposes one. No project files are written and the
    // source project is never opened; it is meant to discover native UI entry points before
    // building GUI-backed tools.
    private static List<object> ProbeMenuBar(IntPtr main, int maxItems)
    {
        var list = new List<object>();
        try
        {
            IntPtr hMenu = GetMenu(main);
            if (hMenu != IntPtr.Zero) ProbeMenuRecursive(hMenu, 0, maxItems, list);
        }
        catch { }
        return list;
    }

    private object HandleGuiProbe(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        int timeout = Math.Clamp(GetIntArg(args, "timeoutSeconds", 30), 5, 120);
        bool includeMenus = GetBool(args, "includeMenus", defaultValue: true);
        bool includeChildren = GetBool(args, "includeChildren", defaultValue: true);
        int maxChildren = Math.Clamp(GetIntArg(args, "maxChildren", 300), 1, 2000);
        var sw = Stopwatch.StartNew();
        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);
        string tempRoot = Path.Combine(Path.GetTempPath(), "InovanceAutoshopMcp", "gui_probe",
            DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);
        string projCopy = Path.Combine(tempRoot, "project");
        var session = new HiddenGuiSession(tempRoot, projCopy);
        var warnings = new List<string>();
        long copyMs = 0;
        try
        {
            var copyClock = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(tempRoot);
                CopyDirectoryForGuiCapture(ws.ProjectDir, projCopy);
            }
            catch (Exception ex)
            {
                return new { ok = false, action = GuiProbeAction, errorCode = "E_COPY_FAILED", error = "E_COPY_FAILED: could not copy project to temp folder: " + ex.Message, projectPath };
            }
            copyMs = copyClock.ElapsedMilliseconds;
            string hcpCopy = Path.Combine(projCopy, Path.GetFileName(ws.HcpPath));
            if (!File.Exists(hcpCopy))
                return new { ok = false, action = GuiProbeAction, errorCode = "E_HCP_MISSING", error = "E_HCP_MISSING: copied project does not contain " + Path.GetFileName(ws.HcpPath), projectPath, hcpPath = ws.HcpPath };
            string exe = Path.Combine(AutoShopDir, "AutoShop.exe");
            if (!File.Exists(exe))
                return new { ok = false, action = GuiProbeAction, errorCode = "E_AUTOSHOP_MISSING", error = "E_AUTOSHOP_MISSING: AutoShop.exe not found in " + AutoShopDir, projectPath, hcpPath = ws.HcpPath };

            bool launched = session.Launch(exe, hcpCopy, AutoShopDir, timeout);
            warnings.AddRange(session.Warnings);
            if (!launched)
            {
                string err = session.FatalError ?? "E_LAUNCH_FAILED";
                return new
                {
                    ok = false, action = GuiProbeAction, projectPath, hcpPath = ws.HcpPath,
                    errorCode = err.Split(':')[0], error = err,
                    warnings = warnings.ToArray(),
                    autoClosedDialogs = session.Dialogs.Closed.ToArray(),
                    elapsedMs = sw.ElapsedMilliseconds
                };
            }
            if (session.TextReader is not { Available: true })
                warnings.Add("tree caption reader unavailable; treeItemCaptions are null");
            WaitUntil(() => IsWindowEnabled(session.Main), 2000, 25);
            var topWindows = new List<object>();
            EnumDesktopWindows(session.Desktop, (h, l) => { topWindows.Add(DescribeWindow(h)); return true; }, IntPtr.Zero);
            object mainInfo = DescribeWindow(session.Main);
            List<object>? children = includeChildren ? CollectChildWindows(session.Main, maxChildren, warnings) : null;
            List<object>? menus = includeMenus ? ProbeMenuBar(session.Main, 400) : null;
            int treeItemCount = 0;
            var treeCaptions = new List<object>();
            try
            {
                session.TreeItems = ExpandAndCollectTreeItems(session.Tree);
                treeItemCount = session.TreeItems.Count;
                TreeItemTextReader? reader = session.TextReader;
                foreach (IntPtr item in session.TreeItems.Take(80))
                {
                    string? caption = reader is { Available: true } ? reader.TryGetText(session.Tree, item) : null;
                    string? parentCaption = null;
                    IntPtr parent = GuiSend(session.Tree, TVM_GETNEXTITEM, TVGN_PARENT, item.ToInt64());
                    if (reader is { Available: true } && parent != IntPtr.Zero)
                        parentCaption = reader.TryGetText(session.Tree, parent);
                    treeCaptions.Add(new Dictionary<string, object?>
                    {
                        ["caption"] = caption,
                        ["parent"] = parentCaption
                    });
                }
            }
            catch (Exception ex) { warnings.Add("tree probe failed: " + ex.Message); }
            string? blocking = session.Dialogs.Blocking;
            string? failPng = blocking != null ? TrySaveFailureScreenshot(session.Main, ws.ProjectName) : null;
            string? menuNote = menus != null && menus.Count == 0
                ? "GetMenu returned no classic HMENU; AutoShop 4.12 exposes its menu bar as a dockable toolbar child window (look for the '菜单' toolbar in childWindows)."
                : null;
            return new
            {
                ok = blocking == null,
                action = GuiProbeAction,
                projectPath,
                hcpPath = ws.HcpPath,
                projectName = ws.ProjectName,
                errorCode = blocking == null ? null : "E_BLOCKING_DIALOG",
                error = blocking == null ? null : "E_BLOCKING_DIALOG: " + blocking,
                mainWindow = mainInfo,
                desktopWindows = topWindows,
                childWindows = children,
                menu = menus,
                menuNote,
                treeItemCount,
                treeItemCaptions = treeCaptions,
                failureScreenshotPath = failPng,
                autoClosedDialogs = session.Dialogs.Closed.ToArray(),
                warnings = warnings.ToArray(),
                elapsedMs = sw.ElapsedMilliseconds,
                timing = new Dictionary<string, object?>
                {
                    ["copyMs"] = copyMs,
                    ["launchMs"] = session.LaunchMs,
                    ["mainWindowMs"] = session.MainWindowMs,
                    ["treeReadyMs"] = session.ReadyMs,
                    ["totalMs"] = sw.ElapsedMilliseconds
                }
            };
        }
        finally
        {
            session.Dispose();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); break; }
                catch { Thread.Sleep(250); }
            }
        }
    }
}
