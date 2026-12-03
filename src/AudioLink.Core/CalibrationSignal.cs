namespace AudioLink.Core;

public sealed class CalibrationSignal(double firstTime100ns, int sourceRate)
{
    public const int SampleRate = 12000;
    public const int Repetitions = 3;
    public const int SpacingMs = 950;
    private static readonly float[] Sweep = CreateSweep();

    // Sample the probe at the same source-time cursor as normal playback.
    public double FrameAt(double time100ns) => (time100ns - firstTime100ns) * sourceRate / 10_000_000;

    public float Sample(double sourceFrame)
    {
        double time = sourceFrame / sourceRate;
        double end = (Repetitions - 1) * SpacingMs / 1000d + Sweep.Length / (double)SampleRate;
        if (time < -0.45 || time >= end || !double.IsFinite(time)) return 0;
        double warmup = Math.Clamp(Math.Min(time + 0.45, end - time) / 0.015, 0, 1);
        float background = (float)(0.003 * warmup * Math.Sin(2 * Math.PI * 300 * time));
        if (time < 0) return background;
        int pulse = (int)(time * 1000 / SpacingMs);
        double index = (time - pulse * SpacingMs / 1000d) * SampleRate;
        int i = (int)index;
        return i + 1 < Sweep.Length
            ? background + 0.12f * (Sweep[i] + (Sweep[i + 1] - Sweep[i]) * (float)(index - i))
            : background;
    }

    public static double? FindArrival(ReadOnlySpan<float> capture, int first, int last, CancellationToken token)
    {
        first = Math.Max(first, 0);
        last = Math.Min(last, capture.Length - Sweep.Length);
        if (last < first) return null;

        var scores = new double[last - first + 1];
        double referenceEnergy = 0;
        foreach (float sample in Sweep) referenceEnergy += sample * sample;
        double energy = 0;
        for (int i = 0; i < Sweep.Length; i++) energy += capture[first + i] * capture[first + i];
        int best = 0;
        for (int offset = first; offset <= last; offset++)
        {
            if ((offset & 127) == 0) token.ThrowIfCancellationRequested();
            double score = 0;
            if (energy > 0.000001)
            {
                double dot = 0;
                for (int i = 0; i < Sweep.Length; i++) dot += capture[offset + i] * Sweep[i];
                score = Math.Abs(dot) / Math.Sqrt(energy * referenceEnergy);
            }
            scores[offset - first] = score;
            if (score > scores[best]) best = offset - first;
            int next = offset + Sweep.Length;
            if (next < capture.Length) energy += (double)capture[next] * capture[next] - (double)capture[offset] * capture[offset];
        }

        if (scores[best] < 0.32 || best == 0 || best == scores.Length - 1) return null;
        // A similarly strong delayed reflection makes this reading ambiguous.
        for (int i = 0; i < scores.Length; i++)
            if (Math.Abs(i - best) > SampleRate * 0.012 && scores[i] > scores[best] * 0.88) return null;
        return (first + best) * 1000d / SampleRate;
    }

    public static int[] Compensation(IReadOnlyList<double> arrivals, int maximumMs)
    {
        if (arrivals.Count < 2 || arrivals.Any(x => !double.IsFinite(x)))
            throw new ArgumentException("At least two valid arrivals are required.", nameof(arrivals));
        double latest = arrivals.Max();
        if (latest - arrivals.Min() > maximumMs)
            throw new InvalidOperationException($"设备延迟差超过 {maximumMs} ms，未修改同步微调。");
        return arrivals.Select(x => (int)Math.Round(latest - x, MidpointRounding.AwayFromZero)).ToArray();
    }

    private static float[] CreateSweep()
    {
        const double duration = 0.064;
        var samples = new float[(int)(duration * SampleRate)];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = i / (double)SampleRate;
            double envelope = Math.Pow(Math.Sin(Math.PI * t / duration), 2);
            samples[i] = (float)(envelope * Math.Sin(2 * Math.PI * (450 * t + 0.5 * 2350 * t * t / duration)));
        }
        return samples;
    }
}
