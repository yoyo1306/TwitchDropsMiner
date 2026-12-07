using System.Runtime.InteropServices;
using TwitchDropsMiner.Core;
using TwitchDropsMiner.Core.Models;

namespace TwitchDropsMiner.App.Helpers;

public sealed class TrayIconManager : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NifShowTip = 0x00000080;

    private const uint NiifInfo = 0x00000001;
    private const uint NotifyIconVersion4 = 4;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint TpmLeftAlign = 0x0000;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmReturnCmd = 0x0100;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;

    private const uint CmdShow = 1001;
    private const uint CmdReload = 1002;
    private const uint CmdQuit = 1003;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly object _sync = new();
    private readonly Dictionary<TrayIconState, IntPtr> _icons = [];
    private TrayIconState _currentState = TrayIconState.Pickaxe;
    private string _currentTip = "Twitch Drops Miner";
    private bool _added;
    private bool _disposed;
    private int _tempBalloonGen;
    private CancellationTokenSource? _tempBalloonHideCts;

    public bool IsVisible => _added;

    public string ShowLabel { get; set; } = "Afficher";
    public string ReloadLabel { get; set; } = "Recharger";
    public string QuitLabel { get; set; } = "Quitter";

    public event Action? RestoreRequested;
    public event Action? ReloadRequested;
    public event Action? QuitRequested;

    public TrayIconManager(IntPtr hwnd)
    {
        _hwnd = hwnd;
        LoadIcons();
    }

    private void LoadIcons()
    {
        TryLoadIcon(TrayIconState.Pickaxe, "pickaxe.ico");
        TryLoadIcon(TrayIconState.Active, "active.ico");
        TryLoadIcon(TrayIconState.Idle, "idle.ico");
        TryLoadIcon(TrayIconState.Maintenance, "maint.ico");
        TryLoadIcon(TrayIconState.Error, "error.ico");
    }

    private void TryLoadIcon(TrayIconState state, string fileName)
    {
        string path = Path.Combine(AppPaths.IconsDir, fileName);
        if (!File.Exists(path)) return;
        IntPtr hIcon = LoadImageW(IntPtr.Zero, path, ImageIcon, 32, 32, LrLoadFromFile | LrDefaultSize);
        if (hIcon != IntPtr.Zero)
        {
            _icons[state] = hIcon;
        }
    }

    private IntPtr GetActiveIconHandle()
    {
        if (_icons.TryGetValue(_currentState, out IntPtr h)) return h;
        if (_icons.TryGetValue(TrayIconState.Pickaxe, out IntPtr fallback)) return fallback;
        return IntPtr.Zero;
    }

    public void EnsureShown()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _tempBalloonGen++;
            CancelTempBalloonHideLocked();
            if (_added) return;
            var nid = CreateBaseData(NifMessage | NifIcon | NifTip | NifShowTip);
            if (Shell_NotifyIconW(NimAdd, ref nid))
            {
                _added = true;
                nid.uTimeoutOrVersion = NotifyIconVersion4;
                Shell_NotifyIconW(NimSetVersion, ref nid);
            }
        }
    }

    public void Hide()
    {
        lock (_sync)
        {
            _tempBalloonGen++;
            CancelTempBalloonHideLocked();
            if (!_added) return;
            var nid = CreateBaseData(0);
            Shell_NotifyIconW(NimDelete, ref nid);
            _added = false;
        }
    }

    public void SetState(TrayIconState state)
    {
        lock (_sync)
        {
            _currentState = state;
            if (_disposed || !_added) return;
            var nid = CreateBaseData(NifIcon | NifShowTip);
            Shell_NotifyIconW(NimModify, ref nid);
        }
    }

    public void UpdateTooltip(TimedDrop? drop)
    {
        string tip = FormatTooltip(drop);
        lock (_sync)
        {
            _currentTip = tip;
            if (_disposed || !_added) return;
            var nid = CreateBaseData(NifTip | NifShowTip);
            Shell_NotifyIconW(NimModify, ref nid);
        }
    }

    public void ShowBalloonNotification(string title, string message, bool keepIconVisible)
    {
        int scheduledGen = 0;
        CancellationTokenSource? cts = null;

        lock (_sync)
        {
            if (_disposed) return;
            bool wasAdded = _added;
            if (!wasAdded)
            {
                var addNid = CreateBaseData(NifMessage | NifIcon | NifTip | NifShowTip);
                if (Shell_NotifyIconW(NimAdd, ref addNid))
                {
                    _added = true;
                    addNid.uTimeoutOrVersion = NotifyIconVersion4;
                    Shell_NotifyIconW(NimSetVersion, ref addNid);
                }
            }
            if (!_added) return;

            var nid = CreateBaseData(NifInfo | NifShowTip);
            nid.szInfoTitle = Truncate(title, 63);
            nid.szInfo = Truncate(message, 255);
            nid.dwInfoFlags = NiifInfo;
            Shell_NotifyIconW(NimModify, ref nid);

            // If the window is visible (not minimized to tray), auto-remove the temporary icon once the balloon finishes.
            if (!keepIconVisible && !wasAdded)
            {
                CancelTempBalloonHideLocked();
                scheduledGen = ++_tempBalloonGen;
                cts = new CancellationTokenSource();
                _tempBalloonHideCts = cts;
            }
        }

        if (cts is not null)
        {
            CancellationToken token = cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
                    lock (_sync)
                    {
                        if (!_disposed && _added && _tempBalloonGen == scheduledGen)
                        {
                            var nid = CreateBaseData(0);
                            Shell_NotifyIconW(NimDelete, ref nid);
                            _added = false;
                            CancelTempBalloonHideLocked();
                        }
                    }
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    private void CancelTempBalloonHideLocked()
    {
        if (_tempBalloonHideCts is not null)
        {
            try { _tempBalloonHideCts.Cancel(); } catch { }
            _tempBalloonHideCts.Dispose();
            _tempBalloonHideCts = null;
        }
    }

    public void HandleTrayCallback(IntPtr lParam)
    {
        int evt = unchecked((int)(lParam.ToInt64() & 0xFFFF));
        if (evt == WmLButtonUp || evt == WmLButtonDblClk)
        {
            RestoreRequested?.Invoke();
        }
        else if (evt == WmRButtonUp || evt == WmContextMenu)
        {
            ShowContextMenu();
        }
    }

    private void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MfString, new UIntPtr(CmdShow), ShowLabel);
            AppendMenuW(menu, MfString, new UIntPtr(CmdReload), ReloadLabel);
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, new UIntPtr(CmdQuit), QuitLabel);

            GetCursorPos(out PointStruct pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(menu, TpmLeftAlign | TpmBottomAlign | TpmReturnCmd, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            switch (cmd)
            {
                case CmdShow:
                    RestoreRequested?.Invoke();
                    break;
                case CmdReload:
                    ReloadRequested?.Invoke();
                    break;
                case CmdQuit:
                    QuitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private NotifyIconData CreateBaseData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = Win32WindowHelper.WmTrayCallback,
        hIcon = GetActiveIconHandle(),
        szTip = Truncate(_currentTip, 127),
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private static string FormatTooltip(TimedDrop? drop)
    {
        if (drop is null) return "Twitch Drops Miner";
        DropsCampaign camp = drop.Campaign;
        string tail = $" {drop.Progress:P1} ({camp.ClaimedDrops}/{camp.TotalDrops})";
        string rewards = drop.RewardsText();
        string game = camp.Game.Name;
        string full = $"Twitch Drops Miner\n{game}\n{rewards}{tail}";
        if (full.Length <= 127) return full;

        int excess = full.Length - 127;
        rewards = Shorten(rewards, excess, 24);
        full = $"Twitch Drops Miner\n{game}\n{rewards}{tail}";
        if (full.Length <= 127) return full;

        excess = full.Length - 127;
        game = Shorten(game, excess, 20);
        return Truncate($"Twitch Drops Miner\n{game}\n{rewards}{tail}", 127);
    }

    private static string Shorten(string text, int byLen, int minLen)
    {
        if (text.Length <= minLen + 3 || byLen <= 0) return text;
        int remove = Math.Min(byLen + 3, text.Length - minLen);
        return text[..^remove] + "...";
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _tempBalloonGen++;
            CancelTempBalloonHideLocked();
            if (_added)
            {
                var nid = CreateBaseData(0);
                Shell_NotifyIconW(NimDelete, ref nid);
                _added = false;
            }
            foreach (IntPtr hIcon in _icons.Values)
            {
                if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            }
            _icons.Clear();
        }
    }
}
