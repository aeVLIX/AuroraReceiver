using AuroraReceiver.Services.Audio;

/// <summary>
/// Simulates a weak Bluetooth link feeding Aurora's real playback code (<see cref="Playout"/>):
/// lost AAC frames (23 ms of audio each, gone for good), bursty arrival with stalls, a polling
/// player thread and an output device that drains its buffer in real time.
/// </summary>
static class Sim
{
    const int Rate = 44100, Ch = 2;

    public static void Run(float[] music, Func<float[], List<double>> clickTimes)
    {
        Console.WriteLine($"simulating {music.Length / Ch / Rate} s of music per run");
        Console.WriteLine("loss  stretch  underruns  silence  clicks  stretched(+/-)  buffer   ");
        foreach (double loss in new[] { 0.0, 0.01, 0.025, 0.05 })
            foreach (bool stretch in new[] { false, true })
            {
                var r = Once(music, loss, stretch, seed: 42);
                Console.WriteLine($"{loss * 100,3:0.#}%  {(stretch ? "on " : "off")}      {r.underruns,5}    {r.silenceMs,6:0} ms  {clickTimes(r.output).Count,5}   +{r.exp}/-{r.comp,-10}  {r.targetMs} ms");
            }
    }

    static (int underruns, double silenceMs, int exp, int comp, int targetMs, float[] output) Once(float[] music, double loss, bool stretch, int seed)
    {
        var rng = new Random(seed);
        int frames = music.Length / Ch;
        // ---- the link: which 1024-frame AAC frames get through, and when each packet arrives
        var packets = new List<(double arrive, int from, int len)>();
        double stallUntil = 0, nextStall = 2 + rng.NextDouble() * 3;
        for (int f = 0; f < frames; f += 1024)
        {
            if (rng.NextDouble() < loss) continue; // lost for good
            double sent = (double)f / Rate;
            if (sent > nextStall) { stallUntil = sent + 0.08 + rng.NextDouble() * 0.07; nextStall = sent + 2 + rng.NextDouble() * 4; }
            double arrive = Math.Max(sent + 0.015 + rng.NextDouble() * 0.01, stallUntil);
            packets.Add((arrive, f, Math.Min(1024, frames - f)));
        }

        var playout = new Playout(Ch, Rate, 0.30, 0.60) { Stretching = stretch };
        int bufferFrames = Rate * 150 / 1000, padding = 0, next = 0, silenceFrames = 0;
        var output = new List<float>(music.Length + Rate * Ch * 10);
        var outBuf = new float[0];
        double now = 0, endTime = (double)frames / Rate + 2;
        bool started = false;
        while (now < endTime)
        {
            double step = 0.031 + (rng.NextDouble() - 0.5) * 0.01; // the player wakes ~32x/s
            now += step;
            // the output device plays what it has
            int consumed = (int)(step * Rate * (started ? playout.Ratio : 1));
            if (started)
            {
                if (consumed > padding) { int starve = consumed - padding; output.AddRange(new float[starve * Ch]); silenceFrames += starve; padding = 0; }
                else padding -= consumed;
            }
            // everything that arrived goes into the jitter buffer
            while (next < packets.Count && packets[next].arrive <= now)
            {
                var (_, from, len) = packets[next++];
                var blk = new float[len * Ch];
                Array.Copy(music, from * Ch, blk, 0, len * Ch);
                playout.Push(blk, len, packets[next - 1].arrive);
            }
            int take = playout.Pull(bufferFrames - padding, padding, now, ref outBuf, out int silence);
            if (take > 0) { started = true; for (int i = 0; i < take * Ch; i++) output.Add(outBuf[i]); }
            if (silence > 0) { output.AddRange(new float[silence * Ch]); silenceFrames += silence; }
            padding += take + silence;
        }
        return (playout.Underruns, silenceFrames * 1000.0 / Rate, playout.Expansions, playout.Compressions, playout.TargetFrames * 1000 / Rate, output.ToArray());
    }
}
