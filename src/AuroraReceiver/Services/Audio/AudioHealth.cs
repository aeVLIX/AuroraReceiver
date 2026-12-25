using System.Runtime.InteropServices;
using static AuroraReceiver.Services.Audio.CoreAudio;

namespace AuroraReceiver.Services.Audio;

/// <summary>
/// Right after Windows starts (or restarts for an update), the Windows Audio service may not be
/// ready yet. A process that touches Core Audio too early can be left with a broken connection to
/// it for the rest of its life ("No speakers found", no smooth playback, crackly sound).
/// Aurora therefore waits until audio answers before it starts, and can test it later.
/// </summary>
internal static class AudioHealth
{
    /// <summary>Waits (up to ~2 minutes) until the audio service runs and Core Audio answers.</summary>
    public static async Task<bool> WaitUntilReadyAsync()
    {
        var until = DateTime.UtcNow.AddMinutes(2);
        bool waited = false;
        while (DateTime.UtcNow < until)
        {
            if (IsServiceRunning("Audiosrv") && await RespondsAsync(3000))
            {
                if (waited)
                {
                    StreamPlayer.Log("Windows audio is ready");
                    await Task.Delay(2000); // let the endpoints settle
                }
                return true;
            }
            if (!waited) StreamPlayer.Log("waiting for Windows audio to start...");
            waited = true;
            await Task.Delay(1000);
        }
        StreamPlayer.Log("Windows audio did not become ready in time");
        return false;
    }

    /// <summary>True if Core Audio answers a simple question within the timeout, from a throwaway thread.</summary>
    public static Task<bool> RespondsAsync(int timeoutMs)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            IMMDeviceEnumerator? en = null; IMMDeviceCollection? col = null;
            try
            {
                en = NewEnumerator();
                en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out col);
                col.GetCount(out _);
                done.TrySetResult(true);
            }
            catch { done.TrySetResult(false); }
            finally { Release(col); Release(en); }
        }) { IsBackground = true, Name = "Aurora audio check" };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        return Task.WhenAny(done.Task, Task.Delay(timeoutMs)).ContinueWith(w => w.Result == done.Task && done.Task.Result);
    }

    public static bool IsServiceRunning(string name)
    {
        IntPtr scm = OpenSCManagerW(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (scm == IntPtr.Zero) return true; // can't tell: don't block startup
        try
        {
            IntPtr svc = OpenServiceW(scm, name, 0x0004 /* SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero) return true;
            try { return QueryServiceStatus(svc, out var st) && st.dwCurrentState == 4 /* SERVICE_RUNNING */; }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS { public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManagerW(string? machine, string? db, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenServiceW(IntPtr scm, string name, int access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(IntPtr svc, out SERVICE_STATUS status);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr h);
}
