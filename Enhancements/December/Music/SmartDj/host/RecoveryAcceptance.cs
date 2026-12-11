using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

internal static class RecoveryAcceptance
{
    internal static AudioRecoveryReport Validate(double expectedSeconds,double decodedSeconds,
        IReadOnlyList<SkippedAudioPacket> packets,bool reachedEof)
    {
        if(!reachedEof||!double.IsFinite(expectedSeconds)||expectedSeconds<=0||
            !double.IsFinite(decodedSeconds)||decodedSeconds<=0||decodedSeconds<expectedSeconds*.99||
            packets.Count is <1 or >10)throw new InvalidDataException("Damaged-audio recovery rejected: full-source coverage or packet-count safeguard failed.");
        double skipped=0;
        foreach(var p in packets)
        {
            if(p.Operation!="send_audio_packet"||p.NativeCode!=-1094995529||p.Position<0||p.Bytes<=0||
                p.Duration<=0||p.TimebaseNumerator<=0||p.TimebaseDenominator<=0)
                throw new InvalidDataException("Damaged-audio recovery rejected: unsupported error or unknown packet duration.");
            skipped+=(double)p.Duration*p.TimebaseNumerator/p.TimebaseDenominator;
        }
        if(!double.IsFinite(skipped)||skipped>1||skipped>expectedSeconds*.01||decodedSeconds+skipped<expectedSeconds*.99)
            throw new InvalidDataException("Damaged-audio recovery rejected: skipped-packet duration safeguard failed.");
        return new(expectedSeconds,decodedSeconds,packets.ToArray());
    }
}
