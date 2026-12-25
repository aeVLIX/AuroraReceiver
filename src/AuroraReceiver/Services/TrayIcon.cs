using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AuroraReceiver.Services;

/// <summary>
/// Minimal native tray icon (Shell_NotifyIcon). Avoids loading WinForms, which keeps memory low.
/// Also listens for system theme changes and Explorer restarts.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_TRAY = 0x8001;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_RBUTTONUP = 0x0205;
    private const int NIN_SELECT = 0x0400;
    private const int NIN_KEYSELECT = 0x0401;

    private readonly HwndSource _window;
    private readonly uint _taskbarCreated;
    private IntPtr _icon;
    private string _tooltip;
    private bool _added;

    public event Action? Click;
    public event Action? OpenRequested;
    public event Action? QuitRequested;
    public event Action? SystemThemeChanged;

    public TrayIcon(string tooltip)
    {
        _tooltip = tooltip;
        var p = new HwndSourceParameters("AuroraReceiverTray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
            ExtendedWindowStyle = 0x00000080,          // WS_EX_TOOLWINDOW
        };
        _window = new HwndSource(p);
        _window.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        LoadIcon();
        Add();
    }

    private void LoadIcon()
    {
        uint dpi = GetDpiForSystem();
        int size = GetSystemMetricsForDpi(49 /*SM_CXSMICON*/, dpi);
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        _icon = LoadImage(IntPtr.Zero, path, 1 /*IMAGE_ICON*/, size, size, 0x10 /*LR_LOADFROMFILE*/);
    }

    private NOTIFYICONDATA NewData(int flags)
    {
        return new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _window.Handle,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WM_TRAY,
            hIcon = _icon,
            szTip = _tooltip,
            szInfo = "",
            szInfoTitle = "",
        };
    }

    private void Add()
    {
        var data = NewData(0x01 | 0x02 | 0x04 | 0x80); // MESSAGE | ICON | TIP | SHOWTIP
        _added = Shell_NotifyIcon(0 /*NIM_ADD*/, ref data);
        data.uVersion = 4;
        Shell_NotifyIcon(4 /*NIM_SETVERSION*/, ref data);
    }

    public void SetTooltip(string text)
    {
        _tooltip = text.Length > 127 ? text[..127] : text;
        var data = NewData(0x04 | 0x80);
        Shell_NotifyIcon(1 /*NIM_MODIFY*/, ref data);
    }

    /// <summary>Shows a Windows notification from the tray icon.</summary>
    public void Notify(string title, string message)
    {
        var data = NewData(0x10); // NIF_INFO
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = message.Length > 255 ? message[..255] : message;
        data.dwInfoFlags = 0x04 | 0x20 | 0x80; // NIIF_USER | NIIF_LARGE_ICON | NIIF_RESPECT_QUIET_TIME
        data.hBalloonIcon = _icon;
        Shell_NotifyIcon(1, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int ev = (int)((long)lParam & 0xFFFF);
            if (ev == NIN_SELECT || ev == NIN_KEYSELECT) Click?.Invoke();
            else if (ev == WM_CONTEXTMENU || ev == WM_RBUTTONUP) ShowMenu();
            handled = true;
        }
        else if (msg == WM_SETTINGCHANGE && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            SystemThemeChanged?.Invoke();
        }
        else if (msg == (int)_taskbarCreated)
        {
            Add(); // Explorer restarted
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0, 1, "Open Aurora Receiver");
        AppendMenu(menu, 0x800 /*MF_SEPARATOR*/, 0, null);
        AppendMenu(menu, 0, 2, "Quit");
        GetCursorPos(out var pt);
        SetForegroundWindow(_window.Handle);
        int cmd = TrackPopupMenuEx(menu, 0x0100 /*TPM_RETURNCMD*/ | 0x0020 /*TPM_BOTTOMALIGN*/, pt.X, pt.Y, _window.Handle, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd == 1) OpenRequested?.Invoke();
        else if (cmd == 2) QuitRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = NewData(0);
            Shell_NotifyIcon(2 /*NIM_DELETE*/, ref data);
            _added = false;
        }
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _window.Dispose();
    }

    // ---- Win32 ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int msg, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
}
