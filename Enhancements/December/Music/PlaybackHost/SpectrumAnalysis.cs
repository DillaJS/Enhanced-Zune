using NAudio.Dsp;

namespace ZuneMusic;

internal readonly record struct SpectrumFrame(long Epoch, long Context, long RenderedFrame, int Rate, float[] Values);

// Optional visual-only tap. The device path copies actual pre-master mixed PCM
// into a fixed ring; FFT and IPC run on the separate optional visual thread.
internal sealed class SpectrumAnalysis
{
    public const int Bands = 256, WindowFrames = 2048;
    readonly object gate = new();
    readonly float[] ring, input = new float[WindowFrames * 2], values = new float[Bands * 2];
    readonly Complex[] left = new Complex[WindowFrames], right = new Complex[WindowFrames];
    readonly float[] window = new float[WindowFrames];
    readonly int capacity, mask, rate;
    readonly float normalization;
    long epoch, context, first, end, acceptedAudioGeneration;
    long computedContext = -1, computedFrame = -1;
    bool active, computedZero;
    long transforms, copiedFrames;
    public long TransformCount => Interlocked.Read(ref transforms);
    public long CopiedFrames => Interlocked.Read(ref copiedFrames);
    public int CapacityFrames => capacity;

    public SpectrumAnalysis(int rate)
    {
        this.rate = rate; capacity = 1;
        while (capacity < Math.Max(rate / 2, WindowFrames * 2)) capacity <<= 1;
        mask = capacity - 1; ring = new float[capacity * 2];
        double sum = 0;
        for (int i = 0; i < window.Length; i++) { window[i] = (float)FastFourierTransform.HannWindow(i, window.Length); sum += window[i]; }
        // NAudio's forward FFT already divides by N.
        normalization = (float)(2 * WindowFrames / sum);
    }

    public void Reset(bool enabled, long uiEpoch, long audioGeneration, long submittedFrame)
    {
        lock (gate)
        {
            active = enabled; epoch = uiEpoch; acceptedAudioGeneration = audioGeneration;
            first = end = submittedFrame; context++;
        }
    }

    public bool IsCurrent(SpectrumFrame frame)
    {
        lock (gate) return active && frame.Epoch == epoch && frame.Context == context;
    }

    public void Append(float[] samples, int offset, int frames, long start, long audioGeneration)
    {
        if (frames <= 0) return;
        lock (gate)
        {
            if (!active || audioGeneration != acceptedAudioGeneration) return;
            if (start != end) { first = end = start; context++; }
            int skip = Math.Max(0, frames - capacity); start += skip; offset += skip * 2; frames -= skip;
            int slot = (int)(start & mask), firstPart = Math.Min(frames, capacity - slot);
            Array.Copy(samples, offset, ring, slot * 2, firstPart * 2);
            if (firstPart < frames) Array.Copy(samples, offset + firstPart * 2, ring, 0, (frames - firstPart) * 2);
            end = start + frames; first = Math.Max(first, end - capacity);
            Interlocked.Add(ref copiedFrames, frames);
        }
    }

    // One analysis consumer; no frame queue. The returned vector is reused by
    // that consumer and must be serialized before requesting the next frame.
    public bool TryBuild(long heardFrame, bool forceZero, out SpectrumFrame frame)
    {
        long currentContext, currentEpoch;
        lock (gate)
        {
            frame = default;
            if (!active) return false;
            currentContext = context; currentEpoch = epoch;
            if (computedContext == context && computedFrame == heardFrame && computedZero == forceZero) return false;
            Array.Clear(input);
            long start = heardFrame - WindowFrames;
            long lo = Math.Max(start, first), hi = Math.Min(heardFrame, end);
            if (!forceZero && hi > lo)
            {
                int available = (int)(hi - lo), slot = (int)(lo & mask);
                int part = Math.Min(available, capacity - slot), destination = (int)(lo - start) * 2;
                Array.Copy(ring, slot * 2, input, destination, part * 2);
                if (part < available) Array.Copy(ring, 0, input, destination + part * 2, (available - part) * 2);
            }
        }
        bool reset = computedContext != currentContext;
        if (reset || forceZero) Array.Clear(values);
        float peak = 0;
        for (int i = 0; i < WindowFrames; i++)
        {
            float l = float.IsFinite(input[i * 2]) ? input[i * 2] : 0;
            float r = float.IsFinite(input[i * 2 + 1]) ? input[i * 2 + 1] : 0;
            peak = Math.Max(peak, Math.Max(Math.Abs(l), Math.Abs(r)));
            left[i].X = l * window[i]; left[i].Y = 0;
            right[i].X = r * window[i]; right[i].Y = 0;
        }
        bool silence = forceZero || peak < 1e-10f;
        if (!silence)
        {
            FastFourierTransform.FFT(true, 11, left); FastFourierTransform.FFT(true, 11, right);
            Interlocked.Add(ref transforms, 2);
        }
        double dt = reset ? .04 : Math.Clamp((heardFrame - computedFrame) / (double)rate, 0, .2);
        for (int band = 0; band < Bands; band++)
        {
            float l = 0, r = 0;
            if (!silence)
            {
                for (int bin = band * 4; bin < band * 4 + 4; bin++)
                {
                    l = Math.Max(l, MathF.Sqrt(left[bin].X * left[bin].X + left[bin].Y * left[bin].Y) * normalization);
                    r = Math.Max(r, MathF.Sqrt(right[bin].X * right[bin].X + right[bin].Y * right[bin].Y) * normalization);
                }
                l = Normalize(l); r = Normalize(r);
            }
            if (forceZero) { values[band] = values[band + Bands] = 0; continue; }
            values[band] = Smooth(values[band], l, dt);
            values[band + Bands] = Smooth(values[band + Bands], r, dt);
        }
        computedContext = currentContext; computedFrame = heardFrame; computedZero = forceZero;
        frame = new(currentEpoch, currentContext, Math.Max(0, heardFrame), rate, values);
        return IsCurrent(frame);
    }

    static float Normalize(float amplitude) => amplitude <= 0.00025118864f ? 0 : Math.Clamp((20 * MathF.Log10(amplitude) + 72) / 72, 0, 1);
    static float Smooth(float old, float target, double dt)
    {
        double coefficient = 1 - Math.Exp(-dt / (target > old ? .010 : .120));
        float value = (float)(old + (target - old) * coefficient);
        return value < .00001f ? 0 : Math.Clamp(value, 0, 1);
    }
}
