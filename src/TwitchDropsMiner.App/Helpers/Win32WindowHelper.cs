using System.Runtime.InteropServices;

namespace TwitchDropsMiner.App.Helpers;

public sealed class Win32WindowHelper : IDisposable
{
    public const int WmGetMinMaxInfo = 0x0024;
    public const int WmQueryEndSession = 0x0011;
    public const int WmEndSession = 0x0016;
    public const int WmTrayCallback = 0x8000 + 1; // WM_APP + 1
    public const int WmCommand = 0x0111;
    public const int WmSysCommand = 0x0112;
    public const int ScMinimize = 0xF020;

    private const int GwlWndProc = -4;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const int SwHide = 0;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointStruct Reserved;
        public PointStruct MaxSize;
        public PointStruct MaxPosition;
        public PointStruct MinTrackSize;
        public PointStruct MaxTrackSize;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

    [DllImport("user32.dll")]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

    private readonly IntPtr _hwnd;
    private readonly int _minDipWidth;
    private readonly int _minDipHeight;
    private readonly WndProcDelegate _wndProc;
    private IntPtr _oldWndProc;
    private bool _disposed;

    public event Action<uint, IntPtr, IntPtr>? TrayMessageReceived;
    public event Action? WindowsShutdownRequested;
    public event Action? MinimizeRequested;
    public Func<bool>? ShouldInterceptMinimize { get; set; }

    public Win32WindowHelper(IntPtr hwnd, int minDipWidth, int minDipHeight)
    {
        _hwnd = hwnd;
        _minDipWidth = minDipWidth;
        _minDipHeight = minDipHeight;
        _wndProc = WindowProc;
        _oldWndProc = SetWindowLongPtr(_hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_wndProc));
        try { ShutdownBlockReasonCreate(_hwnd, "Fermeture propre de Twitch Drops Miner..."); } catch { }
    }

    public static void HideWindow(IntPtr hwnd) => ShowWindow(hwnd, SwHide);

    public static void ShowAndFocus(IntPtr hwnd)
    {
        ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
        SetForegroundWindow(hwnd);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmGetMinMaxInfo)
        {
            uint dpi = GetDpiForWindow(hWnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            MinMaxInfo mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            mmi.MinTrackSize.X = (int)Math.Round(_minDipWidth * scale);
            mmi.MinTrackSize.Y = (int)Math.Round(_minDipHeight * scale);
            Marshal.StructureToPtr(mmi, lParam, false);
            return IntPtr.Zero;
        }

        if (msg == WmTrayCallback)
        {
            TrayMessageReceived?.Invoke(msg, wParam, lParam);
            return IntPtr.Zero;
        }

        if (msg == WmSysCommand && ((wParam.ToInt64() & 0xFFF0) == ScMinimize))
        {
            if (MinimizeRequested is not null && (ShouldInterceptMinimize?.Invoke() ?? true))
            {
                MinimizeRequested.Invoke();
                return IntPtr.Zero;
            }
        }

        if (msg == WmQueryEndSession || msg == WmEndSession)
        {
            WindowsShutdownRequested?.Invoke();
            return new IntPtr(1);
        }

        return CallWindowProc(_oldWndProc, hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { ShutdownBlockReasonDestroy(_hwnd); } catch { }
        if (_oldWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GwlWndProc, _oldWndProc);
            _oldWndProc = IntPtr.Zero;
        }
    }
}
