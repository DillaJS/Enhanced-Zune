using FFmpeg.AutoGen;
namespace Zune.SmartDj.Host;

// Seekable view of the unchanged source. Only independently validated metadata
// ranges are omitted; audio bytes are never substituted or repaired.
internal unsafe sealed class Mp3MetadataInput : IDisposable
{
    private readonly FileStream source;
    private readonly IReadOnlyList<Mp3MetadataRange> ranges;
    private readonly CancellationToken cancellation;
    private readonly avio_alloc_context_read_packet read;
    private readonly avio_alloc_context_seek seek;
    private AVIOContext* context;
    private long position;
    internal long Length {get;}
    internal AVIOContext* Context=>context;
    internal Exception? Failure {get;private set;}
    internal Mp3MetadataInput(string path,long expectedBytes,Mp3MetadataLayout layout,CancellationToken cancellation)
    {
        this.cancellation=cancellation;ranges=layout.RemovableRanges;
        source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(source.Length!=expectedBytes)throw new InvalidDataException("source_changed_before_metadata_view");
            Length=expectedBytes-ranges.Sum(r=>r.Length);read=Read;seek=Seek;
            byte* buffer=(byte*)ffmpeg.av_malloc(32768);if(buffer==null)throw new OutOfMemoryException();
            context=ffmpeg.avio_alloc_context(buffer,32768,0,null,read,null,seek);
            if(context==null){ffmpeg.av_free(buffer);throw new OutOfMemoryException();}
        }
        catch{source.Dispose();throw;}
    }
    internal long PhysicalPosition(long logical)
    {
        long physical=logical;
        foreach(var range in ranges){if(physical<range.Start)break;physical=checked(physical+range.Length);}
        return physical;
    }
    internal bool IsContiguousPhysicalPacket(long logical,int bytes)=>logical>=0&&bytes>0&&
        logical<=Length-bytes&&PhysicalPosition(logical+bytes-1)-PhysicalPosition(logical)==bytes-1;
    private int Read(void* opaque,byte* buffer,int count)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();if(position==Length)return ffmpeg.AVERROR_EOF;
            long physical=PhysicalPosition(position),available=Length-position;
            foreach(var range in ranges)if(range.Start>physical){available=Math.Min(available,range.Start-physical);break;}
            int take=(int)Math.Min(count,available);source.Position=physical;
            int got=source.Read(new Span<byte>(buffer,take));
            if(got==0)throw new EndOfStreamException("source_ended_inside_validated_metadata_view");
            position+=got;return got;
        }
        catch(Exception e){Failure=e;return ffmpeg.AVERROR(5);}
    }
    private long Seek(void* opaque,long offset,int whence)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();if((whence&ffmpeg.AVSEEK_SIZE)!=0)return Length;
            whence&=~ffmpeg.AVSEEK_FORCE;
            long next=whence switch{0=>offset,1=>checked(position+offset),2=>checked(Length+offset),_=>throw new IOException("Unsupported metadata view seek.")};
            if(next<0||next>Length)throw new IOException("Metadata view seek out of bounds.");
            position=next;return position;
        }
        catch(Exception e){Failure=e;return ffmpeg.AVERROR(5);}
    }
    public void Dispose()
    {
        if(context!=null){ffmpeg.av_free(context->buffer);context->buffer=null;AVIOContext* current=context;ffmpeg.avio_context_free(&current);context=null;}
        source.Dispose();GC.KeepAlive(read);GC.KeepAlive(seek);
    }
}

internal sealed class KnownMp3MetadataException : Exception
{
    internal Mp3MetadataLayout Layout {get;}
    internal KnownMp3MetadataException(Mp3MetadataLayout layout,Exception original):base(original.Message,original){Layout=layout;}
}
