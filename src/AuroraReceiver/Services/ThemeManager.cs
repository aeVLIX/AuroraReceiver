using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace AuroraReceiver.Services;

public static class ThemeManager
{
    private static ResourceDictionary? _current;
    public static bool IsDark { get; private set; }

    public static void Apply(string mode)
    {
        bool dark = mode == "Dark" || (mode == "System" && SystemIsDark());
        if (_current != null && dark == IsDark) return;

        var merged = Application.Current.Resources.MergedDictionaries;
        var next = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        if (_current != null) merged.Remove(_current);
        merged.Insert(0, next);
        _current = next;
        IsDark = dark;

        foreach (Window w in Application.Current.Windows) Native.StyleWindow(w);
    }

    private static bool SystemIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }
}

public static class Native
{
    /// <summary>Rounded Windows 11 corners and a matching dark/light frame.</summary>
    public static void StyleWindow(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
        int dark = ThemeManager.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
    }

    /// <summary>Gives memory back to Windows after windows close (the app idles in the tray).</summary>
    public static void TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        using var p = Process.GetCurrentProcess();
        SetProcessWorkingSetSize(p.Handle, -1, -1);
    }

    /// <summary>Private working set: the "Memory" number Task Manager shows for the app.</summary>
    public static double PrivateMemoryMb()
    {
        var c = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
        using var p = Process.GetCurrentProcess();
        if (K32GetProcessMemoryInfo(p.Handle, ref c, c.cb) && c.PrivateWorkingSetSize > 0)
            return c.PrivateWorkingSetSize / 1024.0 / 1024.0;
        return p.WorkingSet64 / 1024.0 / 1024.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                     QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage,
                     PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll")] private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
