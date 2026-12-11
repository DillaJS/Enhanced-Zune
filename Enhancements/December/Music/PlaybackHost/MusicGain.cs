namespace ZuneMusic;

// Optional post-mix Music amplification. Look-ahead comes from existing mixed
// PCM, not an additional delay line: frames are neither withheld nor appended.
// Ordinary gain <= 1 uses the old multiply/bypass directly outside this class.
internal sealed class MusicGain
{
    const int Chunk = 1024;
    public const float Ceiling = .999f;
    readonly int rampFrames, holdFrames;
    readonly float attack, release;
    readonly float[] peaks;
    readonly int[] maximum;
    float current = 1, target = 1, rampStart = 1, reduction = 1, exitStart = 1;
    int rampAt, hold, exitAt;
    bool initialized, active, prime, leaving;
    bool protection = true;
    bool forceEligibility;
    float protectionBlend = 1, blendStart = 1;
    int blendAt;
    public int LookAhead { get; }
    public float[] Future { get; }
    public long ProtectedFrames { get; private set; }
    public long SafetyFrames { get; private set; }
    public float MinimumReduction { get; private set; } = 1;
    public bool NeedsLookAhead => protection || protectionBlend > 0;

    public MusicGain(int rate)
    {
        LookAhead = Math.Max(1, (int)Math.Round(rate * .005));
        rampFrames = Math.Max(1, (int)Math.Round(rate * .010));
        holdFrames = Math.Max(1, (int)Math.Round(rate * .030));
        attack = (float)Math.Exp(-1 / (rate * .0005));
        release = (float)Math.Exp(-1 / (rate * .100));
        blendAt = rampFrames;
        Future = new float[LookAhead * 2]; peaks = new float[Chunk + LookAhead]; maximum = new int[peaks.Length];
    }

    public void Reset()
    {
        initialized = active = prime = leaving = false;
        current = target = rampStart = reduction = exitStart = 1; rampAt = hold = exitAt = 0;
        protectionBlend = blendStart = protection ? 1 : 0; blendAt = rampFrames;
    }

    // Called by the sole device reader. An ordinary unboosted change retains
    // its accepted exact scalar mapping; only boost transitions need a ramp.
    public bool Prepare(float requested, bool protect = true, bool forceEligibility = false)
    {
        this.forceEligibility = forceEligibility && protect;
        if (protection != protect)
        {
            protection = protect;
            if (!initialized || (!active && current <= 1 && requested <= 1))
            { protectionBlend = blendStart = protection ? 1 : 0; blendAt = rampFrames; }
            else
            {
                blendStart = protectionBlend; blendAt = 0;
                // Prepare the inner limiter immediately; its contribution is
                // faded in so an already overloaded waveform is not cut hard.
                if (protection && protectionBlend == 0) prime = true;
            }
        }
        if (requested == 0)
        {
            Reset(); initialized = true; current = target = rampStart = 0;
            return false;
        }
        if (!active && requested <= 1 && current <= 1 && !this.forceEligibility)
        {
            initialized = true; current = target = rampStart = requested;
            protectionBlend = blendStart = protection ? 1 : 0; blendAt = rampFrames;
            return false;
        }
        if (!active)
        {
            active = true; prime |= !initialized;
            if (!initialized) { initialized = true; current = target = rampStart = requested; rampAt = rampFrames; }
        }
        if (requested != target)
        {
            rampStart = current; target = requested; rampAt = 0;
        }
        if (!protection && protectionBlend == 0 && blendAt == rampFrames && current == target)
        { active = prime = false; reduction = 1; return false; }
        return true;
    }

    float GainAt(int ahead)
    {
        int at = Math.Min(rampFrames, rampAt + ahead + 1);
        return at == rampFrames ? target : (float)(rampStart + (target - rampStart) * (at / (double)rampFrames));
    }

    public void Apply(float[] data, int offset, int frames, int futureFrames)
    {
        for (int start = 0; start < frames; start += Chunk)
        {
            int count = Math.Min(Chunk, frames - start), length = count + LookAhead;
            if (!NeedsLookAhead)
            {
                for (int i = 0; i < count; i++)
                {
                    float gain = GainAt(0); int sample = offset + (start + i) * 2;
                    data[sample] *= gain; data[sample + 1] *= gain;
                    current = gain; if (rampAt < rampFrames) rampAt++;
                }
                continue;
            }
            for (int i = 0; i < length; i++)
            {
                int frame = start + i;
                float l, r;
                if (frame < frames) { l = data[offset + frame * 2]; r = data[offset + frame * 2 + 1]; }
                else if (frame - frames < futureFrames) { int tail = (frame - frames) * 2; l = Future[tail]; r = Future[tail + 1]; }
                else { l = r = 0; }
                peaks[i] = Math.Max(Math.Abs(l), Math.Abs(r)) * GainAt(i);
            }
            int head = 0, tailAt = 0;
            for (int i = 0; i < length; i++)
            {
                while (tailAt > head && peaks[maximum[tailAt - 1]] <= peaks[i]) tailAt--;
                maximum[tailAt++] = i;
                if (i < LookAhead) continue;
                int frame = i - LookAhead;
                while (maximum[head] < frame) head++;
                float gain = GainAt(0);
                if (gain > 1 || forceEligibility)
                {
                    leaving = false;
                    float wanted = peaks[maximum[head]] <= Ceiling ? 1 : Ceiling / peaks[maximum[head]];
                    if (prime) { reduction = wanted; prime = false; }
                    if (wanted <= reduction)
                    {
                        reduction = wanted + (reduction - wanted) * attack; hold = holdFrames;
                    }
                    else if (hold > 0) hold--;
                    else reduction = wanted + (reduction - wanted) * release;
                    int at = offset + (start + frame) * 2;
                    float now = Math.Max(Math.Abs(data[at]), Math.Abs(data[at + 1])) * gain;
                    float safe = now <= Ceiling ? 1 : Ceiling / now;
                    if (safe < reduction) { reduction = safe; hold = holdFrames; SafetyFrames++; }
                    ProtectedFrames++; MinimumReduction = Math.Min(MinimumReduction, reduction);
                }
                else if (reduction < 1)
                {
                    if (!leaving) { leaving = true; exitStart = reduction; exitAt = 0; }
                    reduction = (float)(exitStart + (1 - exitStart) * (++exitAt / (double)rampFrames));
                    if (exitAt >= rampFrames) { reduction = 1; leaving = false; }
                }
                if (blendAt < rampFrames)
                {
                    protectionBlend = (float)(blendStart + ((protection ? 1 : 0) - blendStart) * (++blendAt / (double)rampFrames));
                    if (blendAt == rampFrames) protectionBlend = protection ? 1 : 0;
                }
                float appliedReduction = protectionBlend == 1 ? reduction : protectionBlend == 0 ? 1 : 1 + (reduction - 1) * protectionBlend;
                float scalar = gain * appliedReduction;
                int sample = offset + (start + frame) * 2;
                data[sample] *= scalar; data[sample + 1] *= scalar;
                current = gain; if (rampAt < rampFrames) rampAt++;
            }
        }
        if (!protection && protectionBlend == 0 && blendAt == rampFrames)
        { reduction = 1; leaving = prime = false; hold = 0; if (current == target) active = false; }
        if (target <= 1 && current == target && reduction == 1 && !forceEligibility) active = false;
    }
}
