namespace Flow.Services.Lyrics;

// Diagnostic only. Keep 10 ms band-energy bins, never the samples. Loopback
// includes other apps and instruments, so a strong onset need not be a voice.
internal sealed class OnsetProbe(long playback, long zero)
{
    public readonly long Playback = playback;
    public readonly long Zero = zero;
    readonly double[] _energy = new double[3000];
    int _rate, _bin, _samples, _phase;
    double _low, _high, _sum, _a, _b;
    bool _invalid;

    public void Add(float[] mono, int count, int rate) =>
        Feed(mono, count, rate, Environment.TickCount64 - Zero - count * 1000d / rate);

    internal void Feed(float[] mono, int count, int rate, double start)
    {
        lock (_energy)
        {
            if (_invalid || _bin >= _energy.Length) return;
            if (_rate == 0)
            {
                _rate = rate;
                _bin = Math.Max(0, (int)Math.Round(start / 10));
                _a = 1 - Math.Exp(-2 * Math.PI * 300 / rate);
                _b = 1 - Math.Exp(-2 * Math.PI * 3300 / rate);
            }
            // Missing packets would shift every subsequent onset.
            if (_rate != rate || Math.Abs(start - _bin * 10) > 160) { _invalid = true; return; }
            for (int i = 0; i < count && _bin < _energy.Length; i++)
            {
                _low += _a * (mono[i] - _low);
                _high += _b * (mono[i] - _high);
                var band = _high - _low;
                _sum += band * band;
                ++_samples;
                _phase += 100;
                if (_phase < rate) continue;
                _phase -= rate;
                _energy[_bin++] = Math.Sqrt(_sum / _samples);
                _samples = 0;
                _sum = 0;
            }
        }
    }

    internal record struct Estimate(int OffsetMs, int Hits, int Count, double Ratio, bool Confident);

    public Estimate Finish(IEnumerable<double> starts)
    {
        lock (_energy)
            return _invalid || _bin < 2950 ? default : Compare(_energy, starts);
    }

    internal static Estimate Compare(double[] energy, IEnumerable<double> starts)
    {
        var lines = starts.Where(t => t is >= 3100 and <= 26800)
            .Select(t => (int)Math.Round(t / 10)).Distinct().Take(32).ToArray();
        if (lines.Length < 5 || energy.Max() < .00001) return default;
        var flux = new double[energy.Length];
        for (int i = 5; i < flux.Length; i++)
        {
            double baseline = (energy[i - 5] + energy[i - 4] + energy[i - 3]) / 3;
            flux[i] = Math.Max(0, energy[i] - baseline);
        }
        var floor = flux.Average();
        if (floor <= 0) return default;

        // Cross-correlate sparse lyric entrances with the attack envelope.
        // Limit the vote of any one drum hit, reject competing periodic peaks.
        Span<double> scores = stackalloc double[601];
        var best = 0;
        for (int d = -300; d <= 300; d++)
        {
            double score = 0;
            foreach (int line in lines) score += Math.Min(5, flux[line + d] / floor);
            scores[d + 300] = score;
            if (score > scores[best]) best = d + 300;
        }
        double other = 0;
        for (int i = 0; i < scores.Length; i++)
            if (Math.Abs(i - best) > 20) other = Math.Max(other, scores[i]);
        int hits = lines.Count(t => flux[t + best - 300] > 2 * floor);
        var ratio = scores[best] / Math.Max(1, other);
        // A late sound needs a negative Flow offset.
        return new((300 - best) * 10, hits, lines.Length, ratio,
            hits >= .8 * lines.Length && ratio >= 1.35 && best is > 2 and < 598);
    }
}
