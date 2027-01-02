using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class GuiDialogObserverTests
{
    [Fact]
    public void DesktopGuard_RejectsSession0AndInvisibleWindowStation_AndParsesFaultSwitch()
    {
        // Console and RDP sessions are both interactive when the window station is visible.
        Assert.Null(CaptureDesktopGuard.Evaluate(1, true));
        Assert.Null(CaptureDesktopGuard.Evaluate(3, true));

        string? session0 = CaptureDesktopGuard.Evaluate(0, true);
        Assert.NotNull(session0);
        Assert.StartsWith("E_DESKTOP_FAILED:", session0);
        Assert.Contains("session 0", session0);

        string? invisible = CaptureDesktopGuard.Evaluate(2, false);
        Assert.NotNull(invisible);
        Assert.StartsWith("E_DESKTOP_FAILED:", invisible);
        Assert.Contains("WSF_VISIBLE=false", invisible);

        Assert.False(CaptureDesktopGuard.DisableTreeTextReader(null));
        Assert.False(CaptureDesktopGuard.DisableTreeTextReader(""));
        Assert.False(CaptureDesktopGuard.DisableTreeTextReader("0"));
        Assert.False(CaptureDesktopGuard.DisableTreeTextReader("true"));
        Assert.True(CaptureDesktopGuard.DisableTreeTextReader("1"));
        Assert.True(CaptureDesktopGuard.DisableTreeTextReader(" 1 "));
        Assert.Equal("AUTOSHOP_CAPTURE_DISABLE_TREE_TEXT", CaptureDesktopGuard.DisableTreeTextEnvVar);
    }

    // Exercises the real Observe() window enumeration against system MessageBox dialogs on a
    // private desktop: an acknowledgement dialog (OK only) is auto-closed and recorded; a dialog
    // offering a real choice (OK/Cancel) is reported as Blocking and left open for the caller.
    [SkippableFact]
    public void Observe_AutoClosesAcknowledgementDialog_AndReportsRealChoiceAsBlocking()
    {
        string? skipReason = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            IntPtr desk = IntPtr.Zero;
            IntPtr main = IntPtr.Zero;
            try
            {
                desk = CreateDesktopW("InovanceDialogTest_" + Guid.NewGuid().ToString("N")[..8], IntPtr.Zero, IntPtr.Zero, 0, DESKTOP_ALL_ACCESS, IntPtr.Zero);
                if (desk == IntPtr.Zero)
                {
                    skipReason = "CreateDesktop failed (win32=" + Marshal.GetLastWin32Error() + "); an interactive window station is required.";
                    return;
                }
                if (!SetThreadDesktop(desk))
                {
                    skipReason = "SetThreadDesktop failed (win32=" + Marshal.GetLastWin32Error() + ").";
                    return;
                }

                main = CreateWindowExW(0, "STATIC", "fixture-main", WS_POPUP | WS_VISIBLE | WS_DISABLED, 0, 0, 200, 100, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (main == IntPtr.Zero)
                {
                    skipReason = "CreateWindowEx(main) failed (win32=" + Marshal.GetLastWin32Error() + ").";
                    return;
                }
                Assert.False(IsWindowEnabled(main)); // modal dialogs only disable their owner/main window

                // Case 1: MB_OK (only IDOK / 确定) => auto-close + record, not Blocking.
                Thread okThread = StartMessageBoxThread(desk, "auto-body", "auto-title", MB_OK);
                IntPtr okDialog = WaitForDialog(desk, 5000);
                Assert.NotEqual(IntPtr.Zero, okDialog);
                Thread.Sleep(100); // let the dialog finish creating its child controls
                var autoState = new GuiDialogState();
                autoState.Observe(desk, main);
                Assert.True(okThread.Join(5000), "auto-close dialog was not dismissed by Observe()");
                Assert.Null(autoState.Blocking);
                Assert.Single(autoState.Closed);
                Assert.Contains("auto-title", autoState.Closed[0]);
                Assert.Contains("auto-body", autoState.Closed[0]);

                // Case 2: MB_OKCANCEL (IDOK + IDCANCEL / 取消) => Blocking, dialog stays open.
                Thread choiceThread = StartMessageBoxThread(desk, "choice-body", "choice-title", MB_OKCANCEL);
                IntPtr choiceDialog = WaitForDialog(desk, 5000);
                Assert.NotEqual(IntPtr.Zero, choiceDialog);
                Thread.Sleep(100);
                var choiceState = new GuiDialogState();
                choiceState.Observe(desk, main);
                Assert.NotNull(choiceState.Blocking);
                Assert.Empty(choiceState.Closed);
                Assert.Contains("choice-title", choiceState.Blocking);
                Assert.Contains("choice-body", choiceState.Blocking);
                Assert.Contains(" / ", choiceState.Blocking);
                // Still open: Observe must not dismiss a real choice.
                Assert.True(IsWindow(choiceDialog));

                // A second Observe must stay Blocking and must not close it.
                choiceState.Observe(desk, main);
                Assert.True(IsWindow(choiceDialog));

                // Test cleanup: close the dialog so the message-box thread can exit.
                PostMessageW(choiceDialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                Assert.True(choiceThread.Join(5000), "choice dialog did not close during test cleanup");

                // Case 3: main window enabled => dialogs are not observed (documented limitation).
                EnableWindow(main, true);
                Assert.True(IsWindowEnabled(main));
                Thread enabledThread = StartMessageBoxThread(desk, "enabled-body", "enabled-title", MB_OKCANCEL);
                IntPtr enabledDialog = WaitForDialog(desk, 5000);
                Assert.NotEqual(IntPtr.Zero, enabledDialog);
                Thread.Sleep(100);
                var enabledState = new GuiDialogState();
                enabledState.Observe(desk, main);
                Assert.Null(enabledState.Blocking);
                Assert.Empty(enabledState.Closed);
                PostMessageW(enabledDialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                Assert.True(enabledThread.Join(5000), "enabled-main dialog did not close during test cleanup");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (main != IntPtr.Zero) DestroyWindow(main);
                if (desk != IntPtr.Zero) CloseDesktop(desk);
            }
        });
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(20000), "dialog fixture thread timed out");
        Skip.If(skipReason != null, skipReason ?? "");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Thread StartMessageBoxThread(IntPtr desk, string body, string title, uint type)
    {
        var t = new Thread(() =>
        {
            SetThreadDesktop(desk);
            MessageBoxW(IntPtr.Zero, body, title, type);
        });
        t.IsBackground = true;
        t.Start();
        return t;
    }

    private static IntPtr WaitForDialog(IntPtr desk, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            IntPtr found = IntPtr.Zero;
            EnumDesktopWindows(desk, (h, l) =>
            {
                if (IsWindowVisible(h) && ClassOf(h).Equals("#32770", StringComparison.OrdinalIgnoreCase))
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero) return found;
            Thread.Sleep(25);
        }
        return IntPtr.Zero;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(64);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private const uint DESKTOP_ALL_ACCESS = 0x01FF;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_DISABLED = 0x08000000;
    private const uint MB_OK = 0x00000000;
    private const uint MB_OKCANCEL = 0x00000001;
    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktopW(string lpszDesktop, IntPtr hDevice, IntPtr pDevmode, int dwFlags, uint dwDesiredAccess, IntPtr lpsaSecurity);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr hDesktop);
    [DllImport("user32.dll")]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumWindowsDelegate lpfn, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
