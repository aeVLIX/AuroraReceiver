namespace AuroraReceiver.Services.Audio;

/// <summary>
/// Repairs damage that a weak Bluetooth link leaves in the received audio, before it is played.
///
/// 1. Lost packets: Windows fills a lost Bluetooth packet with digital silence, which sounds like
///    a hard "tick" and a hole in the music. A gap that starts while music is playing is filled
///    by repeating the last pitch period of the music (the classic packet-loss-concealment trick
///    used by phone calls), fading out over ~60 ms, and cross-fading back when audio resumes.
/// 2. Clicks: isolated jumps in the waveform (corrupt or skipped samples) are found with the same
///    test our measurements use (an outlier in the second difference) and the few samples around
///    each one are re-drawn by linear prediction from both sides.
///
/// Works on interleaved float audio, adds ~12 ms of delay, and costs very little CPU: the heavy
/// math only runs at the rare spots that need repair.
/// </summary>
internal sealed class Concealer
{
    private readonly int _ch, _rate;
    private float[] _buf;          // interleaved samples, frames [0, _n)
    private int _n;                // frames in buffer
    private int _gapPos;           // next frame for the gap stage
    private int _detPos;           // next frame for the click detector
    private int _emitPos;          // next frame to hand out

    // gap stage state
    private bool _inGap;
    private int _gapLen, _period, _resumeLeft, _resumeTotal;
    private double _energy;        // recent signal power (EMA)
    private double[] _d2 = new double[0];
    private float[] _template = new float[0];

    private readonly int _history, _lookahead, _detLead, _gapLookahead, _win;
    private const int LpcOrder = 16, LpcContext = 256, MaxRepair = 64;

    public int GapsConcealed { get; private set; }
    public int ClicksRepaired { get; private set; }
    public int LatencyFrames => _lookahead + _detLead;

    public Concealer(int channels, int rate)
    {
        _ch = channels; _rate = rate;
        _history = Math.Max(2048, rate / 20 + LpcContext);   // >= 50 ms of past audio
        _lookahead = rate / 100;                              // 10 ms of future audio
        _detLead = MaxRepair + 16;                            // repairs may reach back this far
        _gapLookahead = 16;
        _win = rate / 500;                                    // +-2 ms for the local average
        _buf = new float[(_history + _lookahead + _detLead + rate / 5) * channels];
    }

    public void Reset()
    {
        _n = _gapPos = _detPos = _emitPos = 0;
        _inGap = false; _resumeLeft = 0; _energy = 0;
    }

    /// <summary>Adds <paramref name="frames"/> frames; writes repaired, delayed frames to output. Returns how many.</summary>
    public int Process(float[] input, int frames, ref float[] output)
    {
        Append(input, frames);
        GapStage(_n - _gapLookahead);
        ClickStage(_n - _lookahead);

        int emitEnd = Math.Max(_emitPos, _detPos - _detLead);
        int count = emitEnd - _emitPos;
        if (output.Length < count * _ch) output = new float[count * _ch];
        Array.Copy(_buf, _emitPos * _ch, output, 0, count * _ch);
        _emitPos = emitEnd;
        Compact();
        return count;
    }

    private void Append(float[] input, int frames)
    {
        int need = (_n + frames) * _ch;
        if (need > _buf.Length) Array.Resize(ref _buf, need * 2);
        Array.Copy(input, 0, _buf, _n * _ch, frames * _ch);
        _n += frames;
    }

    private void Compact()
    {
        int keepFrom = Math.Max(0, _emitPos - _history);
        if (keepFrom < _rate / 10) return; // compact in chunks, not on every call
        Array.Copy(_buf, keepFrom * _ch, _buf, 0, (_n - keepFrom) * _ch);
        _n -= keepFrom; _gapPos -= keepFrom; _detPos -= keepFrom; _emitPos -= keepFrom;
    }

    private bool IsZero(int f)
    {
        int o = f * _ch;
        for (int c = 0; c < _ch; c++) if (_buf[o + c] != 0f) return false;
        return true;
    }

    // ------------------------------------------------------------ lost packets

    private void GapStage(int end)
    {
        int quietLimit = _rate * 3 / 50;      // concealment fades to silence by 60 ms
        int fadeStart = _rate / 100;          // full level for the first 10 ms
        for (int f = _gapPos; f < end; f++)
        {
            if (!_inGap && _resumeLeft == 0)
            {
                if (IsZero(f) && _energy > 1e-6 && f >= _history / 2 && ZeroRun(f, _gapLookahead))
                {
                    _period = FindPeriod(f);
                    if (_template.Length < _period * _ch) _template = new float[_period * _ch];
                    Array.Copy(_buf, (f - _period) * _ch, _template, 0, _period * _ch);
                    _inGap = true; _gapLen = 0;
                    GapsConcealed++;
                }
                else
                {
                    double p = 0; int o = f * _ch;
                    for (int c = 0; c < _ch; c++) p += _buf[o + c] * _buf[o + c];
                    _energy += (p / _ch - _energy) * 0.005;
                    continue;
                }
            }

            double gain = _gapLen < fadeStart ? 1 : Math.Max(0, 1 - (double)(_gapLen - fadeStart) / (quietLimit - fadeStart));
            if (_inGap && !IsZero(f))
            {
                // audio is back: cross-fade from the concealment into it (5 ms)
                _inGap = false;
                _resumeTotal = _resumeLeft = _rate / 200;
            }
            int o2 = f * _ch, src = (_gapLen % _period) * _ch; // repeat the last period before the gap
            if (_inGap)
            {
                for (int c = 0; c < _ch; c++) _buf[o2 + c] = (float)(_template[src + c] * gain);
                _gapLen++;
                if (_gapLen > _rate) { _inGap = false; _energy = 0; } // a real pause: stop concealing
            }
            else if (_resumeLeft > 0)
            {
                double a = 1 - (double)_resumeLeft / _resumeTotal; // 0 -> 1
                a = 0.5 - 0.5 * Math.Cos(Math.PI * a);
                for (int c = 0; c < _ch; c++)
                    _buf[o2 + c] = (float)(_template[src + c] * gain * (1 - a) + _buf[o2 + c] * a);
                _resumeLeft--;
                _gapLen++;
            }
        }
        if (end > _gapPos) _gapPos = end;
    }

    private bool ZeroRun(int f, int len)
    {
        for (int k = 0; k < len; k++) if (f + k >= _n || !IsZero(f + k)) return false;
        return true;
    }

    /// <summary>Best repetition period (2.5-25 ms) of the music just before frame f.</summary>
    private int FindPeriod(int f)
    {
        int minP = _rate / 400, maxP = _rate / 40, len = _rate / 100;
        if (f - maxP - len < 0) return Math.Max(minP, Math.Min(maxP, f / 2));
        int best = minP; double bestScore = double.MinValue;
        for (int p = minP; p <= maxP; p++)
        {
            double xy = 0, xx = 0, yy = 0;
            for (int k = 1; k <= len; k++)
            {
                double x = Mono(f - k), y = Mono(f - k - p);
                xy += x * y; xx += x * x; yy += y * y;
            }
            double score = xy / Math.Sqrt(xx * yy + 1e-12);
            if (score > bestScore) { bestScore = score; best = p; }
        }
        return best;
    }

    private double Mono(int f)
    {
        int o = f * _ch;
        if (_ch == 2) return (_buf[o] + (double)_buf[o + 1]) * 0.5;
        double s = 0;
        for (int c = 0; c < _ch; c++) s += _buf[o + c];
        return s / _ch;
    }

    // ------------------------------------------------------------ clicks

    private void ClickStage(int end)
    {
        // second difference of the (gap-repaired) signal, and its local average
        if (_d2.Length < _n) _d2 = new double[_buf.Length / _ch];
        int from = Math.Max(2, _detPos - _win - 2);
        int upto = Math.Min(_gapPos, end + _win);
        double m2 = Mono(from - 2), m1 = Mono(from - 1);
        for (int f = from; f < upto; f++)
        {
            double m = Mono(f);
            _d2[f] = Math.Abs(m - 2 * m1 + m2);
            m2 = m1; m1 = m;
        }

        // Everything here depends only on the audio, never on how it was split into packets.
        int start = Math.Max(_detPos, Math.Max(LpcContext + 2, _win + 2));
        int stop = Math.Min(end, upto - _win);
        int next = stop;
        for (int f = start; f < stop; f++)
        {
            double d = _d2[f];
            if (d < 0.02) continue;
            double sum = 0; int cnt = 0;
            for (int k = f - _win; k <= f + _win; k++)
            {
                if (k >= f - 3 && k <= f + 3) continue;
                sum += _d2[k]; cnt++;
            }
            double local = sum / cnt;
            if (d <= 14 * local) continue;

            // merge nearby outliers into one repair span
            int a = f - 8, b = f + 8;
            for (int k = f + 1; k < f + 24; k++)
                if (_d2[k] > 0.02 && _d2[k] > 14 * local) b = k + 8;
            if (b - a > MaxRepair) b = a + MaxRepair;
            if (a - LpcContext < 0 || b + LpcContext >= _gapPos) continue;
            if (HasZeros(b, b + LpcContext)) continue; // a gap right after: leave it to the gap stage
            if (!Steady(a, b)) continue;               // a real attack (a drum hit, a note onset): keep it
            if (Recurring(f, d)) continue;             // a sharp edge of a synth wave repeats every cycle: keep it
            Repair(a, b);
            ClicksRepaired++;
            for (int k = a; k <= b + 2; k++) _d2[k] = Math.Abs(Mono(k) - 2 * Mono(k - 1) + Mono(k - 2));
            f = b + 2;
            next = Math.Max(next, b + 3);
        }
        _detPos = Math.Max(_detPos, next);
    }

    /// <summary>
    /// A click is a short break in otherwise steady sound: the level is similar on both sides.
    /// A musical attack goes from quiet to loud (or the reverse) and must not be touched.
    /// </summary>
    private bool Steady(int a, int b)
    {
        double before = 0, after = 0;
        for (int k = 1; k <= LpcContext; k++) { double x = Mono(a - k); before += x * x; double y = Mono(b + k); after += y * y; }
        before /= LpcContext; after /= LpcContext;
        if (before < 1e-6 || after < 1e-6) return false;
        double ratio = before > after ? before / after : after / before;
        return ratio < 4; // within 6 dB
    }

    /// <summary>A Bluetooth click is a one-off; the same kind of edge earlier in the last 25 ms means it is part of the music.</summary>
    private bool Recurring(int f, double d)
    {
        int from = Math.Max(2, f - _rate / 40); // (just after a reset there is less history)
        double prev2 = Mono(from - 2), prev1 = Mono(from - 1);
        for (int k = from; k < f - 24; k++)
        {
            double x = Mono(k);
            double e = Math.Abs(x - 2 * prev1 + prev2);
            if (e > 0.5 * d && e < 2 * d) return true;
            prev2 = prev1; prev1 = x;
        }
        return false;
    }

    private bool HasZeros(int from, int to)
    {
        int run = 0;
        for (int f = from; f < to && f < _n; f++) { run = IsZero(f) ? run + 1 : 0; if (run >= 8) return true; }
        return false;
    }

    private readonly double[] _ctx = new double[LpcContext];
    private readonly double[] _fwd = new double[MaxRepair + 1];
    private readonly double[] _bwd = new double[MaxRepair + 1];
    private readonly double[] _coef = new double[LpcOrder + 1];
    private readonly double[] _hist = new double[LpcOrder];

    /// <summary>Re-draws frames [a, b] in every channel by linear prediction from both sides.</summary>
    private void Repair(int a, int b)
    {
        int len = b - a + 1;
        for (int c = 0; c < _ch; c++)
        {
            // forward: from the samples before a
            for (int k = 0; k < LpcContext; k++) _ctx[k] = _buf[(a - LpcContext + k) * _ch + c];
            Predict(_ctx, len, _fwd);
            // backward: from the samples after b, time-reversed
            for (int k = 0; k < LpcContext; k++) _ctx[k] = _buf[(b + LpcContext - k) * _ch + c];
            Predict(_ctx, len, _bwd);
            for (int k = 0; k < len; k++)
            {
                double w = 0.5 - 0.5 * Math.Cos(Math.PI * (k + 1) / (len + 1)); // 0 -> 1
                double v = _fwd[k] * (1 - w) + _bwd[len - 1 - k] * w;
                _buf[(a + k) * _ch + c] = (float)Math.Clamp(v, -1.0, 1.0);
            }
        }
    }

    /// <summary>Fits an LPC model to ctx and extrapolates <paramref name="count"/> samples after it.</summary>
    private void Predict(double[] ctx, int count, double[] dst)
    {
        // autocorrelation with a Hann window
        Span<double> r = stackalloc double[LpcOrder + 1];
        Span<double> wx = stackalloc double[LpcContext];
        for (int k = 0; k < LpcContext; k++) wx[k] = ctx[k] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * (k + 0.5) / LpcContext));
        for (int lag = 0; lag <= LpcOrder; lag++)
        {
            double s = 0;
            for (int k = lag; k < LpcContext; k++) s += wx[k] * wx[k - lag];
            r[lag] = s;
        }
        if (r[0] < 1e-12) { Array.Clear(dst, 0, count); return; }
        r[0] *= 1.0001; // a little white noise keeps the model stable

        // Levinson-Durbin
        Array.Clear(_coef);
        _coef[0] = 1;
        double err = r[0];
        Span<double> tmp = stackalloc double[LpcOrder + 1];
        for (int i = 1; i <= LpcOrder; i++)
        {
            double acc = r[i];
            for (int j = 1; j < i; j++) acc += _coef[j] * r[i - j];
            double k = -acc / err;
            for (int j = 0; j <= i; j++) tmp[j] = _coef[j];
            for (int j = 1; j < i; j++) _coef[j] = tmp[j] + k * tmp[i - j];
            _coef[i] = k;
            err *= 1 - k * k;
            if (err <= 0) break;
        }

        // extrapolate
        for (int j = 0; j < LpcOrder; j++) _hist[j] = ctx[LpcContext - 1 - j]; // _hist[0] = newest
        for (int t = 0; t < count; t++)
        {
            double y = 0;
            for (int j = 1; j <= LpcOrder; j++) y -= _coef[j] * _hist[j - 1];
            dst[t] = y;
            for (int j = LpcOrder - 1; j > 0; j--) _hist[j] = _hist[j - 1];
            _hist[0] = y;
        }
    }
}
