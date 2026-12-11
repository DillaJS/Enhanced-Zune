using NAudio.Dsp;

namespace ZuneMusic;

// Owned by the decoder worker. Process each mixed frame once, before enqueue;
// device reads and limiter previews must never run these stateful filters again.
internal sealed class StereoBass
{
    internal readonly record struct Parameters(bool Enabled, float Frequency, float Slope, float GainDb);
    sealed class Pair(int rate, Parameters value)
    {
        readonly BiQuadFilter left = BiQuadFilter.LowShelf(rate, value.Frequency, value.Slope, value.GainDb);
        readonly BiQuadFilter right = BiQuadFilter.LowShelf(rate, value.Frequency, value.Slope, value.GainDb);
        public float Left(float sample) => left.Transform(sample);
        public float Right(float sample) => right.Transform(sample);
    }
    readonly int rate, rampFrames;
    Parameters desired, settled, transition;
    Pair? current, incoming;
    int rampAt;
    bool changing;

    public StereoBass(int rate)
    {
        if (rate <= 0) throw new ArgumentOutOfRangeException(nameof(rate));
        this.rate = rate; rampFrames = Math.Max(1, (int)Math.Round(rate * .010));
    }
    public void Configure(Parameters value)
    {
        if (!float.IsFinite(value.Frequency) || value.Frequency <= 0 || value.Frequency >= rate / 2f ||
            !float.IsFinite(value.Slope) || value.Slope <= 0 || value.Slope > 1 ||
            !float.IsFinite(value.GainDb) || Math.Abs(value.GainDb) > 120)
            throw new ArgumentOutOfRangeException(nameof(value));
        // The generous dB bound is numerical validation, not a product slider range.
        desired = value;
    }
    static bool Audible(Parameters value) => value.Enabled && value.GainDb != 0;
    public void Reset()
    {
        current = incoming = null; settled = transition = default;
        rampAt = 0; changing = false;
        // Preserve desired settings; a new playback segment fades in afresh.
    }
    public bool Process(float[] data, int offset, int frames)
    {
        if (offset < 0 || frames < 0 || offset > data.Length - (long)frames * 2)
            throw new ArgumentOutOfRangeException(nameof(frames));
        bool processed = false;
        for (int frame = 0; frame < frames; frame++)
        {
            if (!changing && desired != settled)
            {
                if (!Audible(desired) && current == null) settled = desired;
                else
                {
                    transition = desired; incoming = Audible(transition) ? new Pair(rate, transition) : null;
                    rampAt = 0; changing = true;
                }
            }
            // Literal bypass preserves signed zero and every input bit when off.
            if (current == null && !changing) continue;
            processed = true;
            int at = offset + frame * 2;
            float left = data[at], right = data[at + 1];
            float oldLeft = current?.Left(left) ?? left, oldRight = current?.Right(right) ?? right;
            if (changing)
            {
                float newLeft = incoming?.Left(left) ?? left, newRight = incoming?.Right(right) ?? right;
                float blend = ++rampAt / (float)rampFrames;
                data[at] = oldLeft + (newLeft - oldLeft) * blend;
                data[at + 1] = oldRight + (newRight - oldRight) * blend;
                if (rampAt == rampFrames)
                {
                    current = incoming; incoming = null; settled = transition; changing = false;
                    // Exact endpoint, especially the final frame of a disable ramp.
                    data[at] = newLeft; data[at + 1] = newRight;
                }
            }
            else { data[at] = oldLeft; data[at + 1] = oldRight; }
        }
        return processed;
    }
}
