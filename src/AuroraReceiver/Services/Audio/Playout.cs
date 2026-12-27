namespace AuroraReceiver.Services.Audio;

/// <summary>
/// The audio brain of a <see cref="StreamPlayer"/>, kept free of Windows calls so it can be tested
/// offline (tools/DspBench simulates a weak Bluetooth link against it).
///
/// Received audio goes through the <see cref="Concealer"/> (patches dropouts and clicks) into a
/// jitter buffer; the output takes it from there. Keeping that buffer at its target level is what
/// makes playback smooth:
///  - Clock drift (tiny, steady) is followed by nudging the output rate (at most 0.4%).
///  - Lost Bluetooth packets are not: a weak link can lose 2-5% of the audio, which drains any
///    buffer within seconds and used to end in silence while it refilled. Instead, when the buffer
///    runs low, one pitch period (5-20 ms) of the music is played twice, cross-faded so it can't be
///    heard; when it holds too much, one period is skipped the same way. Real-time call apps keep
///    their audio flowing over bad networks the same way, and the pitch never changes.
/// </summary>
internal sealed class Playout
{
    private readonly int _ch, _rate, _minTarget, _maxTarget, _lowWater, _minPeriod, _maxPeriod;
    private readonly Ring _ring;
    private readonly Concealer _concealer;
    private float[] _repaired = new float[0];

    private bool _playing;
    private int _target, _fadeIn, _dropCounter;
    private double _avgLevel, _lastData = double.NaN, _nextStretch;

    public Playout(int channels, int rate, double targetSeconds, double maxSeconds)
    {
        _ch = channels; _rate = rate;
        _minTarget = _target = (int)(rate * targetSeconds);
        _maxTarget = (int)(rate * maxSeconds);
        _lowWater = rate / 100;          // 10 ms left in the output = about to run dry
        _minPeriod = rate / 200;         // 5 ms
        _maxPeriod = rate / 50;          // 20 ms
        _ring = new Ring(rate * channels * 2, channels); // 2 s
        _concealer = new Concealer(channels, rate);
    }

    /// <summary>Wanted output rate, as a ratio to nominal (used when the output can adjust its rate).</summary>
    public double Ratio { get; private set; } = 1;
    public bool HasRateControl { get; set; } = true;
    /// <summary>Lets the stretching be switched off (tests compare with and without).</summary>
    public bool Stretching { get; set; } = true;

    public int TargetFrames => _target;
    public int Buffered => _ring.Frames;
    public int Underruns { get; private set; }
    public int Expansions { get; private set; }
    public int Compressions { get; private set; }
    public int GapsConcealed => _concealer.GapsConcealed;
    public int ClicksRepaired => _concealer.ClicksRepaired;
    /// <summary>Set when the buffer grew because Bluetooth paused this long (seconds); cleared by the reader.</summary>
    public double? GrewForGap { get; set; }
    /// <summary>True on the poll where playback (re)starts after pre-buffering.</summary>
    public bool JustStarted { get; private set; }

    /// <summary>Forget everything (music paused for a while, or a new stream).</summary>
    public void Reset()
    {
        _ring.Clear();
        _concealer.Reset();
        _playing = false;
        _lastData = double.NaN;
    }

    /// <summary>Restart pre-buffering (e.g. after switching output device).</summary>
    public void Rebuffer() { _playing = false; Ratio = 1; }

    /// <summary>Adds audio that just arrived from the phone. <paramref name="now"/> is in seconds.</summary>
    public void Push(float[] samples, int frames, double now)
    {
        if (_playing && !double.IsNaN(_lastData))
        {
            // Bluetooth just went quiet for this long. Keep at least 1.5x that (+50 ms) in hand,
            // so the next pause like it is absorbed before it can run the buffer dry.
            double gap = now - _lastData;
            int needed = (int)(_rate * (gap * 1.5 + 0.05));
            if (needed > _target && _target < _maxTarget)
            {
                _target = Math.Min(_maxTarget, needed);
                GrewForGap = gap;
            }
        }
        _lastData = now;

        int ready = _concealer.Process(samples, frames, ref _repaired);
        if (!_ring.Write(_repaired, ready))
        {
            // Far too much buffered (the output was stuck): drop back to the target.
            _ring.Skip(_ring.Frames - _target);
            _ring.Write(_repaired, ready);
        }
    }

    /// <summary>
    /// Decides what to play next. <paramref name="space"/> and <paramref name="padding"/> describe the
    /// output buffer (free and queued frames). Fills dst with up to <paramref name="space"/> frames
    /// and returns how many; <paramref name="silence"/> is extra silence to queue after them.
    /// </summary>
    public int Pull(int space, int padding, double now, ref float[] dst, out int silence)
    {
        silence = 0;
        JustStarted = false;
        int level = _ring.Frames + padding;
        if (!_playing)
        {
            if (_ring.Frames < _target) return 0; // still filling up (the output plays silence)
            _playing = true;
            JustStarted = true;
            _fadeIn = _rate / 200; // 5 ms fade-in so (re)starting never clicks
            _avgLevel = level;
        }

        _avgLevel += (level - _avgLevel) * 0.03; // ~1 s smoothing at 32 polls/s
        double error = (_avgLevel - _target) / _rate; // seconds away from the target
        if (HasRateControl)
            Ratio = 1 + Math.Clamp(error * 0.04, -0.004, 0.004);
        else if (Math.Abs(error) > 0.04 && ++_dropCounter >= 4)
        {
            // No rate control on this output: drop or repeat one frame now and then.
            _dropCounter = 0;
            if (error > 0) _ring.Skip(1); else _ring.RepeatLast();
        }

        if (Stretching && now >= _nextStretch && _ring.Frames >= 3 * _maxPeriod)
        {
            if (_avgLevel < _target - _rate / 20)            // 50 ms short: play a period twice
            {
                int added = _ring.Expand(_minPeriod, _maxPeriod);
                if (added > 0) { Expansions++; _avgLevel += added; level += added; _nextStretch = now + 0.05; }
            }
            else if (_avgLevel > _target + _rate * 3 / 20)   // 150 ms too much: skip a period
            {
                int removed = _ring.Compress(_minPeriod, _maxPeriod);
                if (removed > 0) { Compressions++; _avgLevel -= removed; level -= removed; _nextStretch = now + 0.05; }
            }
        }

        int take = Math.Min(space, _ring.Frames);
        // About to run dry: fade the last few ms out, so the music stops softly instead of with a click.
        bool runningDry = take == _ring.Frames && padding + take < _lowWater;
        if (dst.Length < take * _ch) dst = new float[Math.Max(take, space) * _ch];
        if (take > 0) _ring.ReadTo(dst, take, ref _fadeIn, runningDry ? Math.Min(take, _rate / 200) : 0);
        if (padding + take < _lowWater)
        {
            // Ran dry: queue a little silence and build the buffer up again before resuming.
            Underruns++;
            // A weak link needs more in hand: grow the buffer 50 ms per underrun, up to the maximum.
            if (_target < _maxTarget) _target = Math.Min(_maxTarget, _target + _rate / 20);
            _playing = false;
            silence = Math.Max(0, Math.Min(space - take, _rate / 50));
        }
        return take;
    }

    // ---------------------------------------------------------------- jitter buffer

    internal sealed class Ring
    {
        private readonly float[] _buf;
        private readonly int _ch;
        private long _read, _write; // in samples
        private long _readSinceClear; // frames played since Clear: how much real history is behind _read

        public Ring(int samples, int channels) { _buf = new float[samples]; _ch = channels; }

        public int Frames => (int)((_write - _read) / _ch);
        public void Clear() { _read = _write; _readSinceClear = 0; }
        public void Skip(int frames) { if (frames > 0) _read = Math.Min(_write, _read + (long)frames * _ch); }

        public void RepeatLast()
        {
            if (Frames == 0 || _readSinceClear == 0) return;
            _read -= _ch; // play the previous frame once more
            _readSinceClear--;
        }

        public bool Write(float[] src, int frames)
        {
            int samples = frames * _ch;
            if (_write - _read + samples > _buf.Length) return false;
            for (int i = 0; i < samples; i++) _buf[(_write + i) % _buf.Length] = src[i];
            _write += samples;
            return true;
        }

        public void ReadTo(float[] dst, int frames, ref int fadeIn, int fadeOut = 0)
        {
            int samples = frames * _ch;
            int fadeFrom = (frames - fadeOut) * _ch; // the last fadeOut frames ramp down to silence
            for (int i = 0; i < samples; i++)
            {
                float v = _buf[(_read + i) % _buf.Length];
                int frame = i / _ch;
                if (fadeIn > 0 && frame < fadeIn) v *= (float)(frame + 1) / (fadeIn + 1);
                if (fadeOut > 0 && i >= fadeFrom) v *= (float)(frames - frame - 1) / fadeOut;
                dst[i] = v;
            }
            fadeIn = Math.Max(0, fadeIn - frames);
            _read += samples;
            _readSinceClear += frames;
        }

        private double S(long frame) // mono sample at an absolute frame position
        {
            long o = frame * _ch;
            double s = 0;
            for (int c = 0; c < _ch; c++) s += _buf[(int)((o + c) % _buf.Length)];
            return s;
        }

        private float At(long frame, int c) => _buf[(int)((frame * _ch + c) % _buf.Length)];
        private void Set(long frame, int c, float v) => _buf[(int)((frame * _ch + c) % _buf.Length)] = v;

        /// <summary>Best period T in [min, max] where the audio at p+offset*T looks like the audio at p.</summary>
        private int BestPeriod(long p, int min, int max, int sign)
        {
            int len = Math.Max(min, max / 2);
            int best = min; double bestScore = double.MinValue;
            for (int pass = 0; pass < 2; pass++)
            {
                // coarse search on every 2nd lag/sample, then refine around the winner
                int from = pass == 0 ? min : Math.Max(min, best - 2), to = pass == 0 ? max : Math.Min(max, best + 2);
                int step = pass == 0 ? 2 : 1;
                for (int t = from; t <= to; t += step)
                {
                    double xy = 0, xx = 0, yy = 0;
                    for (int k = 0; k < len; k += step)
                    {
                        double x = S(p + k), y = S(p + k + sign * t);
                        xy += x * y; xx += x * x; yy += y * y;
                    }
                    double score = xy / Math.Sqrt(xx * yy + 1e-9);
                    if (score > bestScore) { bestScore = score; best = t; }
                }
            }
            return best;
        }

        /// <summary>Plays one period twice (cross-faded) at the read position. Returns frames added.</summary>
        public int Expand(int min, int max)
        {
            long p = _read / _ch;
            if (_readSinceClear < max || Frames < 2 * max) return 0;      // need real audio on both sides
            if (_write - _read + (long)max * _ch > _buf.Length) return 0; // history must not be overwritten
            int t = BestPeriod(p, min, max, -1);
            // new audio for [p - t, p + t): fades from the original (continuing what was played) to the
            // original delayed by t (continuing into what follows)
            int n = 2 * t;
            var tmp = new float[n * _ch];
            for (int k = 0; k < n; k++)
            {
                double w = 0.5 - 0.5 * Math.Cos(Math.PI * (k + 0.5) / n);
                for (int c = 0; c < _ch; c++)
                    tmp[k * _ch + c] = (float)((1 - w) * At(p + k, c) + w * At(p + k - t, c));
            }
            // [p - t, p) was played already: rewind over it and lay the new audio there
            for (int k = 0; k < n; k++) for (int c = 0; c < _ch; c++) Set(p - t + k, c, tmp[k * _ch + c]);
            _read -= (long)t * _ch;
            _readSinceClear -= t;
            return t;
        }

        /// <summary>Skips one period (cross-faded) at the read position. Returns frames removed.</summary>
        public int Compress(int min, int max)
        {
            long p = _read / _ch;
            if (Frames < 3 * max) return 0;
            int t = BestPeriod(p, min, max, +1);
            // [p, p + 2t) becomes t frames: fades from the original into the original t later
            for (int k = 0; k < t; k++)
            {
                double w = 0.5 - 0.5 * Math.Cos(Math.PI * (k + 0.5) / t);
                for (int c = 0; c < _ch; c++)
                    Set(p + t + k, c, (float)((1 - w) * At(p + k, c) + w * At(p + k + t, c)));
            }
            _read += (long)t * _ch;
            return t;
        }
    }
}
