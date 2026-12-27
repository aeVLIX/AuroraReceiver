using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using static AuroraReceiver.Services.Audio.CoreAudio;

namespace AuroraReceiver.Services.Audio;

/// <summary>
/// Smooth playback for one connected phone.
///
/// Windows normally plays a received Bluetooth stream through its own "listen" path, which keeps
/// only a few milliseconds of audio in hand. Bluetooth delivers audio in bursts (packets regularly
/// arrive 50-120 ms late, more with Wi-Fi busy on the same radio), so that path runs dry and the
/// music crackles. This player records the phone's stream itself, keeps ~300 ms in a jitter buffer,
/// and plays it on the default output. The phone's and the sound card's clocks drift apart slowly,
/// so the playback rate is nudged by a few hundredths of a percent to keep the buffer level steady
/// (inaudible, no pitch change you could hear). Windows' own copy is muted meanwhile.
///
/// Cost: one thread that wakes ~32 times a second while music plays, 10 while paused. If anything here fails, Windows' own path is
/// unmuted so audio keeps working.
/// </summary>
internal sealed class StreamPlayer : IDisposable
{
    private const double TargetSeconds = 0.30;   // total buffered audio (jitter buffer + output buffer)
    private const double MaxSeconds = 0.60;      // the buffer grows up to this on a weak Bluetooth link
    private const long RenderBufferHns = 150 * 10_000; // 150 ms output buffer
    private const uint PollMs = 25;              // ~31 ms with the default system timer
    private const double IdleAfterSeconds = 3;   // stop the output stream after this much silence

    private readonly Guid _container;
    private readonly string _deviceName;
    private readonly Thread _thread;
    private readonly IntPtr _wake = CreateEventW(IntPtr.Zero, false, false, null);
    private volatile bool _stop;
    private volatile bool _outputChanged;
    private string? _mutedSession;

    public StreamPlayer(Guid container, string deviceName)
    {
        _container = container;
        _deviceName = deviceName;
        _thread = new Thread(Run) { IsBackground = true, Name = "Aurora audio: " + deviceName, Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public int Underruns { get; private set; }

    /// <summary>True once the player has reached Windows audio (used by a watchdog).</summary>
    public volatile bool Ready;

    public void Start() => _thread.Start();

    public void Dispose()
    {
        _stop = true;
        SetEvent(_wake);
        if (_thread.IsAlive && !_thread.Join(2000)) { /* never block the UI on audio */ }
        Unmute();
    }

    // ---------------------------------------------------------------- thread

    private void Run()
    {
        IntPtr mmcss = AvSetMmThreadCharacteristicsW("Pro Audio", out _);
        var notify = new DefaultDeviceWatcher(this);
        IMMDeviceEnumerator? en = null;
        try
        {
            en = NewEnumerator();
            Ready = true;
            Log($"player for '{_deviceName}' (container {_container}) started");
            try { en.RegisterEndpointNotificationCallback(notify); } catch { }
            int failures = 0;
            while (!_stop)
            {
                // Wait for the phone to start streaming. Windows tells us (OnDeviceStateChanged)
                // when an endpoint becomes active; the 1 s timeout catches streams that start without notice.
                var capture = FindCaptureEndpoint(en);
                if (capture is null) { WaitForSingleObject(_wake, 1000); continue; }
                try { PlayFrom(en, capture.Value.device, capture.Value.name); failures = 0; }
                catch (COMException ex) when (ex.HResult == unchecked((int)0x88890004))
                {
                    // Not streaming (paused or not started). Windows' copy stays muted so that when
                    // music resumes you hear only this player, not a burst of the crackly path first.
                }
                catch (Exception ex)
                {
                    Unmute(); // something unexpected: let Windows play it the old way meanwhile
                    if (failures++ < 3) Log("playback stopped: " + ex.Message);
                }
                finally { Release(capture.Value.device); }
                if (!_stop) WaitForSingleObject(_wake, 1000);
            }
        }
        catch (Exception ex) { Log("player failed: " + ex.Message); }
        finally
        {
            try { en?.UnregisterEndpointNotificationCallback(notify); } catch { }
            Release(en);
            Unmute();
            if (mmcss != IntPtr.Zero) AvRevertMmThreadCharacteristics(mmcss);
        }
    }

    private string? _endpointId; // remembered once found: the phone keeps the same endpoint

    /// <summary>
    /// Finds the phone's "A2DP SNK" capture endpoint. Windows leaves these endpoints out of normal
    /// endpoint enumeration, but each one is a PnP device SWD\MMDEVAPI\{0.0.1.00000000}.{guid}
    /// in the phone's container, and can be opened by that id.
    /// </summary>
    private (IMMDevice device, string name)? FindCaptureEndpoint(IMMDeviceEnumerator en)
    {
        if (_endpointId != null)
        {
            try { en.GetDevice(_endpointId, out var known); return (known, FriendlyName(known)); }
            catch { _endpointId = null; }
        }

        (IMMDevice, string, string)? byName = null;
        foreach (var instance in MmDeviceInstances())
        {
            int cut = instance.LastIndexOf('\\');
            string id = instance[(cut + 1)..];
            if (!id.StartsWith("{0.0.1.", StringComparison.Ordinal)) continue; // capture endpoints only
            IMMDevice dev;
            try { en.GetDevice(id, out dev); } catch { continue; }
            string name = FriendlyName(dev);
            if (name.Contains("A2DP SNK", StringComparison.OrdinalIgnoreCase))
            {
                if (_container != Guid.Empty && ContainerId(dev) == _container)
                {
                    if (byName is { } b) Release(b.Item1);
                    _endpointId = id;
                    return (dev, name);
                }
                if (byName is null && Normalize(name).Contains(Normalize(_deviceName + " A2DP")))
                {
                    byName = (dev, name, id);
                    continue;
                }
            }
            Release(dev);
        }
        if (byName is { } m) { _endpointId = m.Item3; return (m.Item1, m.Item2); }
        return null;
    }

    private static List<string> MmDeviceInstances()
    {
        var list = new List<string>();
        const int CM_GETIDLIST_FILTER_ENUMERATOR = 1;
        if (CM_Get_Device_ID_List_SizeW(out uint len, "SWD\\MMDEVAPI", CM_GETIDLIST_FILTER_ENUMERATOR) != 0 || len == 0) return list;
        var buf = new char[len];
        if (CM_Get_Device_ID_ListW("SWD\\MMDEVAPI", buf, len, CM_GETIDLIST_FILTER_ENUMERATOR) != 0) return list;
        int start = 0;
        for (int i = 0; i < buf.Length; i++)
        {
            if (buf[i] != '\0') continue;
            if (i == start) break;
            list.Add(new string(buf, start, i - start));
            start = i + 1;
        }
        return list;
    }

    private static string Normalize(string s) => s.Replace('\u2019', '\'').Replace('\u2018', '\'').ToLowerInvariant();

    private void PlayFrom(IMMDeviceEnumerator en, IMMDevice captureDevice, string sessionName)
    {
        IAudioClient? cap = null; IAudioCaptureClient? capClient = null;
        var render = new Output();
        IntPtr mix = IntPtr.Zero;
        try
        {
            cap = Activate<IAudioClient>(captureDevice);
            cap.GetMixFormat(out mix);
            int channels = Marshal.ReadInt16(mix, 2);
            int rate = Marshal.ReadInt32(mix, 4);
            int bits = Marshal.ReadInt16(mix, 14);
            bool isFloat = IsFloat(mix);
            // Polled, not event-driven: a 1 s capture buffer lets us wake only ~32x/s (10x/s when paused).
            cap.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, 10_000_000, 0, mix, IntPtr.Zero);
            capClient = Service<IAudioCaptureClient>(cap);

            var ring = new Ring(rate * channels * 2, channels); // 2 s capacity
            int target = (int)(rate * TargetSeconds), maxTarget = (int)(rate * MaxSeconds);
            int lowWater = rate / 100; // 10 ms left in the output = about to run dry
            var scratch = new float[rate * channels / 5];
            var repaired = new float[scratch.Length];
            var concealer = new Concealer(channels, rate);
            int glitches = 0, loggedGaps = 0, loggedClicks = 0, loggedGlitches = 0;
            long nextRepairLog = 0;

            bool playing = false, idle = true;
            double avgLevel = target, appliedRatio = 1;
            int fadeIn = 0, dropCounter = 0, loggedUnderruns = 0;
            long silentSince = Stopwatch.GetTimestamp(), nextOpenTry = 0, nextRateChange = 0, nextLog = 0, lastData = 0;

            cap.Start();
            Log($"playing '{sessionName}' ({rate} Hz)");
            MuteWindowsCopy(sessionName); // from now on this player is what you hear
            while (!_stop)
            {
                WaitForSingleObject(_wake, idle ? 100u : PollMs);
                if (_stop) break;
                long now = Stopwatch.GetTimestamp();

                // ---- 1. move everything the phone sent into the jitter buffer
                capClient.GetNextPacketSize(out uint packet);
                while (packet > 0)
                {
                    capClient.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    if ((flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) != 0) glitches++;
                    bool loud = false;
                    int samples = (int)frames * channels;
                    if (scratch.Length < samples) scratch = new float[samples];
                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) Array.Clear(scratch, 0, samples);
                    else if (isFloat) Marshal.Copy(data, scratch, 0, samples);
                    else ConvertPcm(data, scratch, samples, bits);
                    for (int i = 0; i < samples && !loud; i += 8) loud = Math.Abs(scratch[i]) > 0.00003f;
                    capClient.ReleaseBuffer(frames);

                    if (!idle && playing && lastData != 0)
                    {
                        // Bluetooth just went quiet for this long. Keep at least 1.5x that (+50 ms) in
                        // hand, so the next delay like it is absorbed before it can run the buffer dry.
                        double gap = (now - lastData) / (double)Stopwatch.Frequency;
                        int needed = (int)(rate * (gap * 1.5 + 0.05));
                        if (needed > target && target < maxTarget)
                        {
                            target = Math.Min(maxTarget, needed);
                            Log($"{_deviceName}: Bluetooth delay of {gap * 1000:0} ms, buffer now {target * 1000 / rate} ms");
                        }
                    }
                    lastData = now;
                    if (loud)
                    {
                        silentSince = now;
                        if (idle) { idle = false; playing = false; ring.Clear(); concealer.Reset(); }
                    }
                    if (!idle)
                    {
                        // Patch lost packets and clicks that the weak radio link left in the audio.
                        int ready = concealer.Process(scratch, (int)frames, ref repaired);
                        if (!ring.Write(repaired, ready))
                        {
                            // Far too much buffered (output was stuck): drop back to the target.
                            ring.Skip(ring.Frames - target);
                            ring.Write(repaired, ready);
                        }
                    }
                    capClient.GetNextPacketSize(out packet);
                }

                // ---- 2. long silence (paused): release the output so nothing runs while idle
                if (!idle && Stopwatch.GetElapsedTime(silentSince).TotalSeconds > IdleAfterSeconds)
                {
                    idle = true; playing = false;
                    render.Close();
                    ring.Clear();
                    continue;
                }
                if (idle) continue;

                // ---- 3. (re)open the output on the current default device
                if (render.Client is null || _outputChanged)
                {
                    if (!_outputChanged && now < nextOpenTry) continue;
                    _outputChanged = false;
                    render.Close();
                    if (!render.Open(en, rate, channels))
                    {
                        playing = false;
                        nextOpenTry = now + Stopwatch.Frequency; // no output device: retry in 1 s
                        continue;
                    }
                    playing = false; // pre-buffer again on the new device
                    appliedRatio = 1;
                }

                // ---- 4. keep the output buffer topped up
                try
                {
                    render.Client!.GetCurrentPadding(out uint padding);
                    int space = (int)(render.BufferFrames - padding);
                    int level = ring.Frames + (int)padding;

                    if (!playing)
                    {
                        if (ring.Frames < target) continue; // still filling up (output plays silence)
                        playing = true;
                        fadeIn = rate / 200; // 5 ms fade-in so (re)starting never clicks
                        avgLevel = level;
                        MuteWindowsCopy(sessionName); // a new output device has its own copy to mute
                    }

                    // Clock drift: steer the buffer level towards the target with a tiny rate change.
                    avgLevel += (level - avgLevel) * 0.03; // ~1 s smoothing at 32 polls/s
                    double error = (avgLevel - target) / rate; // seconds away from target
                    if (render.Clock is not null)
                    {
                        double ratio = 1 + Math.Clamp(error * 0.04, -0.004, 0.004);
                        if (now >= nextRateChange && Math.Abs(ratio - appliedRatio) > 0.00002)
                        {
                            try { render.Clock.SetSampleRate((float)(rate * ratio)); appliedRatio = ratio; } catch { }
                            nextRateChange = now + Stopwatch.Frequency / 4;
                        }
                    }
                    else if (Math.Abs(error) > 0.04 && ++dropCounter >= 4)
                    {
                        // No rate control on this device: drop or repeat one frame now and then.
                        dropCounter = 0;
                        if (error > 0) ring.Skip(1); else ring.RepeatLast();
                    }

                    int take = Math.Min(space, ring.Frames);
                    bool runningDry = take == ring.Frames && padding + take < lowWater;
                    // About to run dry: fade the last few ms out, so the music stops softly instead of with a click.
                    if (take > 0) render.Write(ring, take, 0, ref fadeIn, runningDry ? Math.Min(take, rate / 200) : 0);
                    if (padding + take < lowWater)
                    {
                        // Ran dry: fill with silence and build the buffer up again before resuming.
                        Underruns++;
                        // A weak link needs more in hand: grow the buffer 50 ms per underrun, up to 0.6 s.
                        if (target < maxTarget) target = Math.Min(maxTarget, target + rate / 20);
                        playing = false;
                        render.WriteSilence(Math.Min(space - take, rate / 50));
                    }

                    if (now >= nextRepairLog && (concealer.GapsConcealed != loggedGaps || concealer.ClicksRepaired != loggedClicks || glitches != loggedGlitches))
                    {
                        Log($"{_deviceName}: repaired {concealer.GapsConcealed - loggedGaps} dropout(s) and {concealer.ClicksRepaired - loggedClicks} click(s)"
                            + (glitches != loggedGlitches ? $", {glitches - loggedGlitches} capture glitch(es)" : ""));
                        loggedGaps = concealer.GapsConcealed; loggedClicks = concealer.ClicksRepaired; loggedGlitches = glitches;
                        nextRepairLog = now + Stopwatch.Frequency * 60;
                    }
                    if (now >= nextLog && Underruns != loggedUnderruns)
                    {
                        Log($"{_deviceName}: {Underruns - loggedUnderruns} buffer underrun(s), buffer now {target * 1000 / rate} ms");
                        loggedUnderruns = Underruns;
                        nextLog = now + Stopwatch.Frequency * 60;
                    }
                }
                catch (COMException)
                {
                    // Output device unplugged / changed format: reopen it on the next round.
                    render.Close();
                }
            }
        }
        finally
        {
            try { cap?.Stop(); } catch { }
            render.Close();
            Release(capClient); Release(cap);
            if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
        }
    }

    private void MuteWindowsCopy(string sessionName)
    {
        _mutedSession = sessionName;
        ListenSessions.SetMuted(sessionName, true);
    }

    private void Unmute()
    {
        var s = _mutedSession;
        _mutedSession = null;
        if (s != null) ListenSessions.SetMuted(s, false);
    }

    private static bool IsFloat(IntPtr wfx)
    {
        int tag = (ushort)Marshal.ReadInt16(wfx, 0);
        if (tag == 3) return true;
        if (tag == 0xFFFE) return Marshal.PtrToStructure<Guid>(wfx + 24) == new Guid("00000003-0000-0010-8000-00aa00389b71");
        return false;
    }

    private static void ConvertPcm(IntPtr data, float[] dst, int samples, int bits)
    {
        if (bits == 16) for (int i = 0; i < samples; i++) dst[i] = Marshal.ReadInt16(data, i * 2) / 32768f;
        else if (bits == 32) for (int i = 0; i < samples; i++) dst[i] = Marshal.ReadInt32(data, i * 4) / 2147483648f;
        else Array.Clear(dst, 0, samples);
    }

    private static readonly object LogLock = new();

    internal static void Log(string message)
    {
        lock (LogLock) try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuroraReceiver");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "audio.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    // ---------------------------------------------------------------- output stream

    private sealed class Output
    {
        public IAudioClient? Client;
        public IAudioRenderClient? Render;
        public IAudioClockAdjustment? Clock;
        public uint BufferFrames;
        private int _channels;

        public bool Open(IMMDeviceEnumerator en, int rate, int channels)
        {
            IMMDevice? dev = null;
            IntPtr wfx = Marshal.AllocCoTaskMem(18);
            try
            {
                en.GetDefaultAudioEndpoint(eRender, eMultimedia, out dev);
                // 32-bit float at the phone's own rate; Windows converts it to the device format.
                Marshal.WriteInt16(wfx, 0, 3);
                Marshal.WriteInt16(wfx, 2, (short)channels);
                Marshal.WriteInt32(wfx, 4, rate);
                Marshal.WriteInt32(wfx, 8, rate * channels * 4);
                Marshal.WriteInt16(wfx, 12, (short)(channels * 4));
                Marshal.WriteInt16(wfx, 14, 32);
                Marshal.WriteInt16(wfx, 16, 0);

                const int baseFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                foreach (bool rateAdjust in new[] { true, false })
                {
                    try
                    {
                        Client = Activate<IAudioClient>(dev);
                        Client.Initialize(AUDCLNT_SHAREMODE_SHARED, baseFlags | (rateAdjust ? AUDCLNT_STREAMFLAGS_RATEADJUST : 0), RenderBufferHns, 0, wfx, IntPtr.Zero);
                        Client.GetBufferSize(out BufferFrames);
                        Render = Service<IAudioRenderClient>(Client);
                        if (rateAdjust) { try { Clock = Service<IAudioClockAdjustment>(Client); } catch { Clock = null; } }
                        _channels = channels;
                        WriteSilence((int)BufferFrames);
                        Client.Start();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        if (!rateAdjust) Log("can't open output: " + ex.Message);
                        Close();
                    }
                }
                return false;
            }
            catch { Close(); return false; }
            finally { Release(dev); Marshal.FreeCoTaskMem(wfx); }
        }

        public void WriteSilence(int frames)
        {
            if (frames <= 0 || Render is null) return;
            Render.GetBuffer((uint)frames, out _);
            Render.ReleaseBuffer((uint)frames, AUDCLNT_BUFFERFLAGS_SILENT);
        }

        public void Write(Ring ring, int frames, int silence, ref int fadeIn, int fadeOut = 0)
        {
            int total = frames + silence;
            if (total <= 0 || Render is null) return;
            Render.GetBuffer((uint)total, out IntPtr data);
            ring.ReadTo(data, frames, ref fadeIn, fadeOut);
            if (silence > 0)
            {
                // zero the tail
                int bytes = silence * _channels * 4;
                IntPtr tail = data + frames * _channels * 4;
                for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(tail, i, 0);
            }
            Render.ReleaseBuffer((uint)total, 0);
        }

        public void Close()
        {
            try { Client?.Stop(); } catch { }
            Release(Clock); Release(Render); Release(Client);
            Clock = null; Render = null; Client = null;
        }
    }

    // ---------------------------------------------------------------- jitter buffer

    private sealed class Ring
    {
        private readonly float[] _buf;
        private readonly int _ch;
        private long _read, _write; // in samples
        private readonly float[] _copy = new float[4096];

        public Ring(int samples, int channels) { _buf = new float[samples]; _ch = channels; }

        public int Frames => (int)((_write - _read) / _ch);
        public void Clear() => _read = _write;
        public void Skip(int frames) { if (frames > 0) _read = Math.Min(_write, _read + (long)frames * _ch); }

        public void RepeatLast()
        {
            if (Frames == 0) return;
            _read = Math.Max(0, _read - _ch); // play the previous frame once more
        }

        public bool Write(float[] src, int frames)
        {
            int samples = frames * _ch;
            if (_write - _read + samples > _buf.Length) return false;
            for (int i = 0; i < samples; i++) _buf[(_write + i) % _buf.Length] = src[i];
            _write += samples;
            return true;
        }

        public void ReadTo(IntPtr dst, int frames, ref int fadeIn, int fadeOut = 0)
        {
            int samples = frames * _ch, done = 0;
            int fadeFrom = (frames - fadeOut) * _ch; // the last fadeOut frames ramp down to silence
            while (done < samples)
            {
                int chunk = Math.Min(_copy.Length - _copy.Length % _ch, samples - done);
                for (int i = 0; i < chunk; i++)
                {
                    float v = _buf[(_read + i) % _buf.Length];
                    if (fadeIn > 0)
                    {
                        int frameIndex = i / _ch;
                        // linear 0->1 ramp over the remaining fade frames
                        v *= 1f - (float)Math.Max(0, fadeIn - frameIndex) / (fadeIn + 1);
                    }
                    if (fadeOut > 0 && done + i >= fadeFrom)
                        v *= (float)(frames - (done + i) / _ch - 1) / fadeOut;
                    _copy[i] = v;
                }
                if (fadeIn > 0) fadeIn = Math.Max(0, fadeIn - chunk / _ch);
                Marshal.Copy(_copy, 0, dst + done * 4, chunk);
                _read += chunk;
                done += chunk;
            }
        }
    }

    // ---------------------------------------------------------------- default output changes

    [ComVisible(true)]
    private sealed class DefaultDeviceWatcher : IMMNotificationClient
    {
        private readonly WeakReference<StreamPlayer> _owner;
        public DefaultDeviceWatcher(StreamPlayer owner) => _owner = new(owner);

        public void OnDefaultDeviceChanged(int flow, int role, string? id)
        {
            if (flow == eRender && role == eMultimedia && _owner.TryGetTarget(out var p))
            {
                p._outputChanged = true;
                SetEvent(p._wake);
            }
        }
        public void OnDeviceStateChanged(string id, int newState) => Wake(newState);
        public void OnDeviceAdded(string id) => Wake(DEVICE_STATE_ACTIVE);

        private void Wake(int state)
        {
            if (state == DEVICE_STATE_ACTIVE && _owner.TryGetTarget(out var p)) SetEvent(p._wake);
        }
        public void OnDeviceRemoved(string id) { }
        public void OnPropertyValueChanged(string id, PropertyKey key) { }
    }

    // ---------------------------------------------------------------- Win32

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateEventW(IntPtr attrs, bool manualReset, bool initial, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint ms);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, uint length, int flags);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, out uint index);
    [DllImport("avrt.dll")] private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
