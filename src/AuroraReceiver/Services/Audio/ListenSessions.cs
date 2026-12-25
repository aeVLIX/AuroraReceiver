using static AuroraReceiver.Services.Audio.CoreAudio;

namespace AuroraReceiver.Services.Audio;

/// <summary>
/// Windows plays a received Bluetooth stream itself, in an audio session named after the
/// phone's hidden capture endpoint, e.g. "Microphone (My iPhone A2DP SNK)".
/// While Aurora plays the stream with its own buffer, that session is muted (like the Volume
/// Mixer would) so the music isn't heard twice. It is always unmuted again afterwards.
/// </summary>
internal static class ListenSessions
{
    private static Guid _context = Guid.NewGuid();

    public static void SetMuted(string endpointName, bool mute)
        => Apply(name => string.Equals(name, endpointName, StringComparison.OrdinalIgnoreCase), mute);

    /// <summary>Safety net at startup: undo a mute left behind if Aurora was killed while playing.</summary>
    public static void UnmuteAll()
        => Apply(name => name.EndsWith("A2DP SNK)", StringComparison.OrdinalIgnoreCase), false);

    private static void Apply(Func<string, bool> match, bool mute)
    {
        IMMDeviceEnumerator? en = null;
        IMMDeviceCollection? col = null;
        try
        {
            en = NewEnumerator();
            en.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out col);
            col.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                IMMDevice? dev = null; IAudioSessionManager2? mgr = null; IAudioSessionEnumerator? sessions = null;
                try
                {
                    col.Item(i, out dev);
                    mgr = Activate<IAudioSessionManager2>(dev);
                    mgr.GetSessionEnumerator(out sessions);
                    sessions.GetCount(out int n);
                    for (int s = 0; s < n; s++)
                    {
                        sessions.GetSession(s, out var session);
                        try
                        {
                            ((IAudioSessionControl2)session).GetDisplayName(out var name);
                            if (name != null && match(name))
                            {
                                var volume = (ISimpleAudioVolume)session;
                                volume.GetMute(out bool muted);
                                if (muted != mute) volume.SetMute(mute, ref _context);
                            }
                        }
                        catch { /* session went away */ }
                        finally { Release(session); }
                    }
                }
                catch { /* device went away */ }
                finally { Release(sessions); Release(mgr); Release(dev); }
            }
        }
        catch { }
        finally { Release(col); Release(en); }
    }
}
