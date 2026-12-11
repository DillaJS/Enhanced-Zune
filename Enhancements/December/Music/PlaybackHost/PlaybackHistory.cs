namespace ZuneMusic;

// Already processed PCM only. No delay or track retention; bounded to twice
// the largest actual output buffer seen during this output session.
internal sealed class PlaybackHistory
{
    float[] samples;
    public int Capacity => samples.Length / 2;
    public long End { get; private set; }
    public long Start { get; private set; }
    public PlaybackHistory(int frames) => samples = new float[checked(frames * 2)];
    public void EnsureCapacity(int frames)
    {
        if (frames <= Capacity) return;
        var replacement = new float[checked(frames * 2)];
        for (long at = Start; at < End; at++)
        {
            int old = (int)(at % Capacity) * 2, next = (int)(at % frames) * 2;
            replacement[next] = samples[old]; replacement[next + 1] = samples[old + 1];
        }
        samples = replacement;
    }
    public void Reset() => Start = End = 0;
    public void Append(float[] source, int offset, int frames)
    {
        int at = 0;
        while (at < frames)
        {
            int slot = (int)(End % Capacity), take = Math.Min(frames - at, Capacity - slot);
            Array.Copy(source, offset + at * 2, samples, slot * 2, take * 2); End += take; at += take;
        }
        Start = Math.Max(Start, End - Capacity);
    }
    public void Copy(long frame, float[] target, int offset, int frames)
    {
        if (frame < Start || frame + frames > End) throw new InvalidOperationException("Unheard audio is outside the bounded device history.");
        int at = 0;
        while (at < frames)
        {
            int slot = (int)((frame + at) % Capacity), take = Math.Min(frames - at, Capacity - slot);
            Array.Copy(samples, slot * 2, target, offset + at * 2, take * 2); at += take;
        }
    }
}
