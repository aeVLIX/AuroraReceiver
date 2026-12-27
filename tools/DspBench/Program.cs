using System.Diagnostics;
using AuroraReceiver.Services.Audio;

// Damages real audio the way a weak Bluetooth link does, runs Aurora's Concealer, and measures.
// Usage: DspBench [folder with .wav files]   (default: C:\Windows\Media)

const int Rate = 44100, Ch = 2;
bool sim = args.Length > 0 && args[0] == "sim";
string dir = args.Length > (sim ? 1 : 0) ? args[sim ? 1 : 0] : @"C:\Windows\Media";
var clean = LoadAll(dir);
if (sim) { Sim.Run(clean, ClickTimes); return; }
int frames = clean.Length / Ch;
Console.WriteLine($"test audio: {frames / (double)Rate:0.0} s from {dir}");

var rng = new Random(1234);
var damaged = (float[])clean.Clone();
var events = new List<(int pos, int len, string kind)>();
// lost packets (digital silence): AAC-frame sized and smaller
foreach (int ms in new[] { 3, 6, 12, 23, 23, 23, 46, 80 })
    for (int i = 0; i < 12; i++) Inject(ms);
// skipped samples (waveform jumps)
for (int i = 0; i < 120; i++) Splice(rng.Next(1, 300));
// single corrupt samples
for (int i = 0; i < 60; i++) Spike();

Report("clean   ", clean, clean, null);
Report("damaged ", damaged, clean, events);
var (repDam, cd) = Run(damaged);
Report("repaired", repDam, clean, events, cd);
foreach (var g in ClickTimes(repDam).Select(t => (int)(t * Rate)).Select(pos => events.OrderBy(e => Math.Abs(e.pos - pos)).Select(e => (e.kind, e.len, d: pos - e.pos)).First())
                 .GroupBy(x => x.kind + (x.kind == "gap" ? $"{x.len * 1000 / Rate}ms" : "") + (Math.Abs(x.d) > 2000 ? "(none near)" : x.d < 0 ? "(before)" : "(at/after)")))
    Console.WriteLine($"   left: {g.Key} x{g.Count()}");
if (Environment.GetEnvironmentVariable("BENCH_DETAIL") == "1")
    foreach (var t in ClickTimes(repDam)) { int pos = (int)(t * Rate); var e = events.OrderBy(v => Math.Abs(v.pos - pos)).First();
        Console.WriteLine($"     click at {pos}: nearest {e.kind} at {e.pos} (d={pos - e.pos}) level before {Rms(clean, pos - 256, 256):0.000} after {Rms(clean, pos + 8, 256):0.000}"); }
{
    // packet sizes must not matter: random sizes (incl. huge ones) give exactly the same audio
    var c2 = new Concealer(Ch, Rate); var r2 = new List<float>(); var outBuf = new float[0]; var rnd = new Random(7);
    for (int pos = 0; pos < damaged.Length;)
    {
        int fr = rnd.Next(4) == 0 ? rnd.Next(1, 20000) : rnd.Next(1, 1500);
        fr = Math.Min(fr, (damaged.Length - pos) / Ch); if (fr <= 0) break;
        var blk = new float[fr * Ch]; Array.Copy(damaged, pos, blk, 0, blk.Length); pos += blk.Length;
        int n = c2.Process(blk, fr, ref outBuf); r2.AddRange(outBuf.Take(n * Ch));
    }
    int same = 0, cmp = Math.Min(r2.Count, repDam.Length - Rate * Ch);
    for (int i = 0; i < cmp; i++) if (r2[i] == repDam[i]) same++;
    Console.WriteLine($"   random packet sizes: {(same == cmp ? "identical output" : $"DIFFERENT at {cmp - same} samples")} ({cmp / Ch / Rate} s compared)");
}
{
    // synth waves (chiptune / EDM): sharp edges every cycle are music, not clicks
    var synth = new float[Rate * 12 * Ch]; double ph = 0;
    for (int i = 0; i < synth.Length / Ch; i++)
    {
        int seg = i / (Rate * 2); double fq = new[] { 110.0, 220, 440, 880, 1760, 330 }[seg];
        ph += fq / Rate; ph -= Math.Floor(ph);
        float v = seg % 2 == 0 ? (ph < 0.5 ? 0.3f : -0.3f) : (float)(0.6 * ph - 0.3); // square / saw
        synth[i * Ch] = synth[i * Ch + 1] = v;
    }
    var cs = new Concealer(Ch, Rate); var o = new float[0]; int n = 0;
    for (int pos = 0; pos < synth.Length; pos += 441 * Ch) { var blk = new float[441 * Ch]; Array.Copy(synth, pos, blk, 0, Math.Min(blk.Length, synth.Length - pos)); n += cs.Process(blk, 441, ref o); }
    Console.WriteLine($"   synth waves (12 s, should be ~0): {cs.ClicksRepaired} click repairs");
}
var (repClean, cc) = Run(clean);
Report("clean->repaired (should stay the same)", repClean, clean, null, cc);

void Inject(int ms)
{
    int len = Rate * ms / 1000;
    for (int tries = 0; tries < 200; tries++)
    {
        int p = rng.Next(Rate, frames - Rate);
        if (Rms(clean, p - Rate / 50, Rate / 50) < 0.01 || Rms(clean, p + len, Rate / 50) < 0.01) continue; // only inside music
        Array.Clear(damaged, p * Ch, len * Ch);
        events.Add((p, len, "gap"));
        return;
    }
}

void Splice(int skip)
{
    for (int tries = 0; tries < 200; tries++)
    {
        int p = rng.Next(Rate, frames - Rate);
        if (Rms(clean, p - Rate / 50, Rate / 50) < 0.01) continue;
        int len = Rate / 50; // for 20 ms the audio from 'skip' frames later plays: a jump in, and a jump back out
        for (int k = 0; k < len; k++) for (int c = 0; c < Ch; c++) damaged[(p + k) * Ch + c] = clean[(p + k + skip) * Ch + c];
        events.Add((p, 1, "jump")); events.Add((p + len, 1, "jump"));
        return;
    }
}

void Spike()
{
    int p = rng.Next(Rate, frames - Rate);
    for (int c = 0; c < Ch; c++) damaged[p * Ch + c] = Math.Clamp(damaged[p * Ch + c] + 0.4f * (rng.Next(2) * 2 - 1), -1, 1);
    events.Add((p, 1, "spike"));
}

(float[] outp, Concealer c) Run(float[] input)
{
    var c = new Concealer(Ch, Rate);
    var result = new float[input.Length + c.LatencyFrames * Ch * 4 + 441 * Ch * 4];
    int written = 0; var block = new float[441 * Ch]; var outBuf = new float[0];
    var sw = Stopwatch.StartNew();
    for (int pos = 0; pos < input.Length + c.LatencyFrames * Ch * 2; pos += block.Length)
    {
        Array.Clear(block);
        int take = Math.Max(0, Math.Min(block.Length, input.Length - pos));
        if (take > 0) Array.Copy(input, pos, block, 0, take);
        int n = c.Process(block, block.Length / Ch, ref outBuf);
        Array.Copy(outBuf, 0, result, written, n * Ch); written += n * Ch;
    }
    sw.Stop();
    double audioSec = input.Length / Ch / (double)Rate;
    Console.WriteLine($"   [{sw.Elapsed.TotalMilliseconds:0} ms CPU for {audioSec:0} s of audio = {sw.Elapsed.TotalMilliseconds / 10 / audioSec:0.000}% of one core; delay {c.LatencyFrames * 1000.0 / Rate:0.0} ms]");
    var aligned = new float[input.Length]; // output frames come out in order (just later in time)
    Array.Copy(result, 0, aligned, 0, Math.Min(aligned.Length, written));
    return (aligned, c);
}

void Report(string name, float[] x, float[] reference, List<(int pos, int len, string kind)>? ev, Concealer? c = null)
{
    int clicks = Clicks(x);
    string extra = c != null ? $"  repairs: {c.GapsConcealed} gaps, {c.ClicksRepaired} clicks" : "";
    double errAll = 0, refAll = 0;
    for (int i = 0; i < x.Length; i++) { double d = x[i] - reference[i]; errAll += d * d; refAll += reference[i] * reference[i]; }
    string snr = ReferenceEquals(x, reference) ? "" : $"  SNR vs clean {10 * Math.Log10(refAll / (errAll + 1e-12)):0.0} dB";
    string local = "";
    if (ev != null)
    {
        foreach (var kind in new[] { "gap", "jump", "spike" })
        {
            double e = 0, r = 0;
            foreach (var v in ev.Where(v => v.kind == kind))
                for (int f = v.pos - 64; f < v.pos + v.len + 64; f++)
                    for (int ch = 0; ch < Ch; ch++) { double d = x[f * Ch + ch] - reference[f * Ch + ch]; e += d * d; r += reference[f * Ch + ch] * reference[f * Ch + ch]; }
            local += $" {kind} {10 * Math.Log10(r / (e + 1e-12)):0.0}dB";
        }
        local = "  | near damage:" + local;
    }
    Console.WriteLine($"{name}: clicks {clicks}{extra}{snr}{local}");
}

static double Rms(float[] x, int f, int len)
{
    double s = 0; for (int k = 0; k < len; k++) for (int c = 0; c < Ch; c++) { double v = x[(f + k) * Ch + c]; s += v * v; }
    return Math.Sqrt(s / (len * Ch));
}

static int Clicks(float[] x) => ClickTimes(x).Count;

// the same detector as the Probe tool uses on live audio
static List<double> ClickTimes(float[] x)
{
    int N = x.Length / Ch, win = Rate / 500; var m = new float[N]; var d2 = new double[N];
    for (int i = 0; i < N; i++) { float s = 0; for (int c = 0; c < Ch; c++) s += x[i * Ch + c]; m[i] = s / Ch; }
    for (int i = 2; i < N; i++) d2[i] = Math.Abs(m[i] - 2 * m[i - 1] + m[i - 2]);
    double sum = 0; for (int i = 0; i < Math.Min(N, 2 * win + 1); i++) sum += d2[i];
    var times = new List<double>(); double last = -1;
    for (int i = win; i < N - win; i++)
    {
        if (i > win) sum += d2[i + win] - d2[i - win - 1];
        double local = (sum - d2[i]) / (2 * win);
        if (d2[i] > 0.02 && d2[i] > 14 * local) { double t = (double)i / Rate; if (t - last > 0.005) times.Add(t); last = t; }
    }
    return times;
}

static float[] LoadAll(string dir)
{
    var all = new List<float>();
    foreach (var file in Directory.GetFiles(dir, "*.wav").OrderBy(f => f))
    {
        var w = ReadWav(file);
        if (w == null || w.Length < Rate * Ch / 2) continue;
        all.AddRange(w);
        all.AddRange(new float[Rate * Ch * 3 / 10]); // 300 ms of real silence between clips
        if (all.Count > Rate * Ch * 240) break;      // 4 minutes is plenty
    }
    return all.ToArray();
}

static float[]? ReadWav(string path)
{
    try
    {
        using var br = new BinaryReader(File.OpenRead(path));
        if (new string(br.ReadChars(4)) != "RIFF") return null;
        br.ReadInt32(); if (new string(br.ReadChars(4)) != "WAVE") return null;
        int fmt = 0, chans = 0, rate = 0, bits = 0; byte[]? data = null;
        while (br.BaseStream.Position < br.BaseStream.Length - 8)
        {
            string id = new string(br.ReadChars(4)); int size = br.ReadInt32();
            if (id == "fmt ") { fmt = (ushort)br.ReadInt16(); chans = br.ReadInt16(); rate = br.ReadInt32(); br.ReadInt32(); br.ReadInt16(); bits = br.ReadInt16(); br.ReadBytes(size - 16); }
            else if (id == "data") { data = br.ReadBytes(size); break; }
            else br.ReadBytes(size + (size & 1));
        }
        if (data == null || (fmt != 1 && fmt != 3 && fmt != 0xFFFE) || chans < 1 || rate < 8000) return null;
        int bps = bits / 8, n = data.Length / (bps * chans);
        var src = new float[n * 2];
        for (int i = 0; i < n; i++)
            for (int c = 0; c < 2; c++)
            {
                int o = (i * chans + Math.Min(c, chans - 1)) * bps;
                src[i * 2 + c] = bits switch
                {
                    16 => BitConverter.ToInt16(data, o) / 32768f,
                    24 => (data[o] | data[o + 1] << 8 | (sbyte)data[o + 2] << 16) / 8388608f,
                    32 when fmt == 3 => BitConverter.ToSingle(data, o),
                    32 => BitConverter.ToInt32(data, o) / 2147483648f,
                    8 => (data[o] - 128) / 128f,
                    _ => 0
                };
            }
        int outN = (int)((long)n * Rate / rate); // resample to 44.1 kHz (linear)
        var dst = new float[outN * 2];
        for (int i = 0; i < outN; i++)
        {
            double t = (double)i * rate / Rate; int k = (int)t; double fr = t - k; int k2 = Math.Min(k + 1, n - 1);
            for (int c = 0; c < 2; c++) dst[i * 2 + c] = (float)(src[k * 2 + c] * (1 - fr) + src[k2 * 2 + c] * fr);
        }
        return dst;
    }
    catch { return null; }
}
