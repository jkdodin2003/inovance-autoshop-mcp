using System.Runtime.InteropServices;
using System.Text;

namespace InovanceAutoshop.Worker;

// Tracks unexpected #32770 dialogs while waiting on AutoShop. Acknowledgement-only dialogs are
// closed (WM_CLOSE) and recorded; a dialog that offers a real choice is recorded as Blocking
// and the caller fails fast with E_BLOCKING_DIALOG instead of dismissing it silently.
// Kept in its own P/Invoke-only file so unit tests can link it and drive Observe() against a
// synthetic #32770 window on a private desktop (no AutoShop required).
internal sealed class GuiDialogState
{
    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

    public readonly List<string> Closed = new();
    public string? Blocking;

    public void Observe(IntPtr desktop, IntPtr main)
    {
        if (Blocking != null || main == IntPtr.Zero) return;
        try
        {
            if (IsWindowEnabled(main)) return;
            EnumDesktopWindows(desktop, (h, l) =>
            {
                if (Blocking != null) return false;
                if (!IsWindowVisible(h) || !WindowClass(h).Equals("#32770", StringComparison.OrdinalIgnoreCase)) return true;
                string title = WindowText(h).Trim();
                string body = FirstChildText(h);
                var buttons = new List<(int Id, string Text)>();
                EnumChildWindows(h, (c, l2) =>
                {
                    if (IsWindowVisible(c) && WindowClass(c).Equals("Button", StringComparison.OrdinalIgnoreCase))
                    {
                        string t = WindowText(c).Trim();
                        if (t.Length > 0) buttons.Add((GetDlgCtrlID(c), t));
                    }
                    return true;
                }, IntPtr.Zero);
                string label = (title.Length > 0 ? title : "(untitled dialog)")
                    + (body.Length > 0 ? ": " + body : "")
                    + (buttons.Count > 0 ? " [" + string.Join(" / ", buttons.Select(b => b.Text)) + "]" : "");
                if (AutoshopEngine.ClassifyCaptureDialog(buttons) == AutoshopEngine.CaptureDialogAction.AutoClose)
                {
                    if (!Closed.Contains(label)) Closed.Add(label);
                    PostMessageW(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
                else
                {
                    Blocking = label;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    private static string WindowClass(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string WindowText(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(hWnd, sb, sb.Capacity);
        return sb.ToString();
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hWnd);
}
