using System.Text;
namespace Zune.SmartDj.Host;

internal readonly record struct Mp3MetadataRange(long Start,long Length);

// A content proof, not an extension-based demux guess or a damaged-frame policy.
// Ranges are removable only when every remaining byte is a complete MPEG1 Layer3
// frame, a complete leading tag, or a separately verified terminal ID3v1 footer.
internal sealed class Mp3MetadataLayout
{
    private static readonly int[] Rates={44100,48000,32000};
    private static readonly int[] Bitrates={0,32,40,48,56,64,80,96,112,128,160,192,224,256,320};
    public bool VerifiedFrameChain => true;
    public int LeadingId3Count {get;}
    public long LeadingId3End {get;}
    public IReadOnlyList<Mp3MetadataRange> RemovableRanges {get;}
    private Mp3MetadataLayout(int leading,long end,List<Mp3MetadataRange> ranges)
    {LeadingId3Count=leading;LeadingId3End=end;RemovableRanges=ranges.AsReadOnly();}

    internal static Mp3MetadataLayout? Inspect(string path,long expectedBytes,CancellationToken cancellation)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.SequentialScan);
        if(file.Length!=expectedBytes||expectedBytes<4)return null;
        long contentEnd=expectedBytes;
        if(expectedBytes>=128){file.Position=expectedBytes-128;Span<byte> signature=stackalloc byte[3];file.ReadExactly(signature);if(signature.SequenceEqual("TAG"u8))contentEnd-=128;}
        long? apeStart=FindTerminalApe(file,contentEnd,cancellation);
        long audioEnd=apeStart??contentEnd;
        file.Position=0;
        using var input=new BufferedStream(file,131072);
        var ranges=new List<Mp3MetadataRange>();
        if(apeStart is long ape)ranges.Add(new(ape,contentEnd-ape));
        long position=0,leadingEnd=0,frames=0;int leading=0,rate=0,channels=0;
        byte[] header=new byte[10],discard=new byte[32768];
        while(position<audioEnd)
        {
            cancellation.ThrowIfCancellationRequested();
            int head=(int)Math.Min(10,audioEnd-position);
            input.ReadExactly(header.AsSpan(0,head));
            if(head>=10&&header.AsSpan(0,3).SequenceEqual("ID3"u8))
            {
                int version=header[3],flags=header[5];
                if(version is <2 or >4||header[4]==255||
                   (flags&~(version==2?0xc0:version==3?0xe0:0xf0))!=0)return null;
                long size=Synchsafe(header.AsSpan(6,4));if(size<0)return null;
                long length=10+size+(version==4&&(flags&16)!=0?10:0);
                if(length>audioEnd-position)return null;
                if(frames==0)
                {
                    if(!Skip(input,length-10,discard,cancellation))return null;
                    leading++;position+=length;leadingEnd=position;continue;
                }
                // Mid-stream removal is deliberately limited to ordinary v2.4
                // frame records. Unsupported compression/unsync/footer stays an error.
                if(version!=4||flags!=0||!ValidateId3Frames(input,size,cancellation))return null;
                ranges.Add(new(position,length));position+=length;continue;
            }
            if(head<4)return null;
            uint h=((uint)header[0]<<24)|((uint)header[1]<<16)|((uint)header[2]<<8)|header[3];
            int versionBits=(int)((h>>19)&3),layer=(int)((h>>17)&3),bitrateIndex=(int)((h>>12)&15),sampleIndex=(int)((h>>10)&3);
            if(h>>21!=2047||versionBits!=3||layer!=1||bitrateIndex is 0 or 15||sampleIndex==3)return null;
            int sampleRate=Rates[sampleIndex];
            int bitrate=Bitrates[bitrateIndex];
            int channelCount=((h>>6)&3)==3?1:2;
            if(frames>0&&(rate!=sampleRate||channels!=channelCount))return null;
            rate=sampleRate;channels=channelCount;
            int frameBytes=144000*bitrate/sampleRate+(int)((h>>9)&1);
            if(frameBytes<head||frameBytes>audioEnd-position)return null;
            if(!Skip(input,frameBytes-head,discard,cancellation))return null;
            position+=frameBytes;frames++;
        }
        if(position!=audioEnd||frames<3)return null;
        ranges.Sort((a,b)=>a.Start.CompareTo(b.Start));
        return new(leading,leadingEnd,ranges);
    }
    private static long Synchsafe(ReadOnlySpan<byte> bytes)
    {long n=0;foreach(byte b in bytes){if(b>127)return -1;n=(n<<7)|b;}return n;}
    private static bool Skip(Stream input,long count,byte[] scratch,CancellationToken cancellation)
    {while(count>0){cancellation.ThrowIfCancellationRequested();int n=input.Read(scratch,0,(int)Math.Min(count,scratch.Length));if(n==0)return false;count-=n;}return true;}
    private static bool ValidateId3Frames(Stream input,long size,CancellationToken cancellation)
    {
        byte[] header=new byte[10],scratch=new byte[32768];long left=size;
        while(left>0)
        {
            cancellation.ThrowIfCancellationRequested();int n=(int)Math.Min(left,10);input.ReadExactly(header.AsSpan(0,n));left-=n;
            if(header[0]==0)
            {if(header.AsSpan(0,n).IndexOfAnyExcept((byte)0)>=0)return false;while(left>0){int read=input.Read(scratch,0,(int)Math.Min(left,scratch.Length));if(read==0||scratch.AsSpan(0,read).IndexOfAnyExcept((byte)0)>=0)return false;left-=read;}return true;}
            if(n!=10)return false;
            for(int i=0;i<4;i++)if(!((header[i]>=65&&header[i]<=90)||(header[i]>=48&&header[i]<=57)))return false;
            if(header[8]!=0||header[9]!=0)return false;
            long value=Synchsafe(header.AsSpan(4,4));if(value<0||value>left)return false;
            if(!Skip(input,value,scratch,cancellation))return false;left-=value;
        }
        return true;
    }
    private static long? FindTerminalApe(FileStream file,long end,CancellationToken cancellation)
    {
        if(end<64)return null;
        byte[] footer=new byte[32],header=new byte[32];file.Position=end-32;file.ReadExactly(footer);
        if(!footer.AsSpan(0,8).SequenceEqual("APETAGEX"u8)||BitConverter.ToUInt32(footer,8)!=2000||BitConverter.ToUInt32(footer,20)!=0x80000000||footer.AsSpan(24,8).IndexOfAnyExcept((byte)0)>=0)return null;
        uint size=BitConverter.ToUInt32(footer,12),items=BitConverter.ToUInt32(footer,16);
        if(size<32||size>end-32||items>(size-32)/10)return null;
        long start=end-size-32;file.Position=start;file.ReadExactly(header);
        if(!header.AsSpan(0,20).SequenceEqual(footer.AsSpan(0,20))||BitConverter.ToUInt32(header,20)!=0xa0000000||header.AsSpan(24,8).IndexOfAnyExcept((byte)0)>=0)return null;
        long stop=end-32;byte[] fields=new byte[8];
        for(uint item=0;item<items;item++)
        {
            cancellation.ThrowIfCancellationRequested();if(file.Position>stop-8)return null;file.ReadExactly(fields);
            uint length=BitConverter.ToUInt32(fields,0),flags=BitConverter.ToUInt32(fields,4);if((flags&~7u)!=0||((flags>>1)&3)==3)return null;
            int keyLength=0,b=-1;while(file.Position<stop&&(b=file.ReadByte())!=0){if(b<32||b>126||b==61||++keyLength>255)return null;}
            if(b!=0||keyLength<2||file.Position>stop-length)return null;file.Position+=length;
        }
        return file.Position==stop?start:null;
    }
}
