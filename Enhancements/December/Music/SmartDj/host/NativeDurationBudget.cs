namespace Zune.SmartDj.Host;

// Original NativeLib RVA64A41C: deliver/retain the whole candidate first, then
// add its integer seconds and stop at sum>=positive requested seconds.
// Use a wide sum rather than reproduce original32bit accumulator overflow.
public sealed class NativeDurationBudget
{
    public uint RequestedSeconds {get;}
    public ulong TotalSeconds {get;private set;}
    public int TrackCount {get;private set;}
    public bool Reached=>TotalSeconds>=RequestedSeconds;
    public NativeDurationBudget(uint requestedSeconds)
    {if(requestedSeconds==0)throw new ArgumentOutOfRangeException(nameof(requestedSeconds),"Zero time requests remain unqualified.");RequestedSeconds=requestedSeconds;}
    public void AppendWholeTrack(int durationSeconds)
    {
        if(durationSeconds<0)throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        TrackCount=checked(TrackCount+1);TotalSeconds=checked(TotalSeconds+(uint)durationSeconds);
    }
}
