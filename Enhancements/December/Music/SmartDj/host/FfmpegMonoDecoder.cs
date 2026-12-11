using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Zune.SmartDj.Core;
namespace Zune.SmartDj.Host;

// Analysis-specific isolated adaptation of accepted FfmpegDecoder: one continuous
// decode from actual beginning to EOF, no seek/tail calibration, standard SWR mono.
internal unsafe sealed class FfmpegMonoDecoder : IDisposable
{
    private AVFormatContext* format;
    private AVCodecContext* codec;
    private SwrContext* resampler;
    private AVPacket* packet;
    private AVFrame* frame;
    private readonly int stream;
    private readonly long inputBytes;
    private readonly long packetSpaceBytes;
    private Mp3MetadataInput? metadataInput;
    private readonly string sourcePath;
    private readonly long terminalId3Start=-1;
    private readonly CancellationToken cancellation;
    private readonly AVIOInterruptCB_callback interrupt;
    private readonly float[] converted=new float[65536];
    private int buffered,offset;
    private bool inputEnded,decoderEnded,resamplerEnded;
    private readonly double expectedSeconds;
    private double decodedSeconds;
    private readonly List<SkippedAudioPacket> skippedPackets=new();
    private InvalidDataException? firstSkippedError;
    public AudioRecoveryReport? Recovery {get;private set;}
    public int SourceRate {get;}
    public int SourceChannels {get;}
    public FfmpegMonoDecoder(string path,long inputBytes,CancellationToken cancellation,Mp3MetadataLayout? metadataLayout=null)
    {
        sourcePath=path;this.inputBytes=inputBytes;packetSpaceBytes=inputBytes;this.cancellation=cancellation;interrupt=_=>this.cancellation.IsCancellationRequested?1:0;
        try
        {
            cancellation.ThrowIfCancellationRequested();AVFormatContext* f=ffmpeg.avformat_alloc_context();AVDictionary* options=null;
            if(f==null)throw new OutOfMemoryException();format=f;f->interrupt_callback.callback=interrupt;
            if(metadataLayout is not null)
            {
                metadataInput=new Mp3MetadataInput(path,inputBytes,metadataLayout,cancellation);packetSpaceBytes=metadataInput.Length;
                f->pb=metadataInput.Context;f->flags|=ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            }
            try
            {
                Check(ffmpeg.av_dict_set(&options,"protocol_whitelist",AnalysisAudioInput.Protocols,0),"configure_protocol_whitelist");
                Check(ffmpeg.av_dict_set(&options,"format_whitelist",AnalysisAudioInput.Formats,0),"configure_format_whitelist");
                Check(ffmpeg.avformat_open_input(&f,path,metadataLayout is null?null:ffmpeg.av_find_input_format("mp3"),&options),"open_input");
            }
            finally {ffmpeg.av_dict_free(&options);format=f;}
            // FFmpeg may mistake artwork inside a second leading ID3 tag for
            // MPEG program-stream content. Require a complete MP3 frame chain
            // before correcting this specific unsuccessful format selection.
            if(metadataLayout is null&&Marshal.PtrToStringUTF8((nint)format->iformat->name)=="mpeg")
            {
                var verified=Mp3MetadataLayout.Inspect(path,inputBytes,cancellation);
                if(verified is not null&&verified.LeadingId3Count>=2)
                {
                    ffmpeg.avformat_close_input(&f);format=null;f=ffmpeg.avformat_alloc_context();
                    if(f==null)throw new OutOfMemoryException();format=f;f->interrupt_callback.callback=interrupt;
                    AVDictionary* verifiedOptions=null;
                    try
                    {
                        Check(ffmpeg.av_dict_set(&verifiedOptions,"protocol_whitelist",AnalysisAudioInput.Protocols,0),"configure_protocol_whitelist");
                        Check(ffmpeg.av_dict_set(&verifiedOptions,"format_whitelist",AnalysisAudioInput.Formats,0),"configure_format_whitelist");
                        Check(ffmpeg.avformat_open_input(&f,path,ffmpeg.av_find_input_format("mp3"),&verifiedOptions),"open_verified_mp3");
                    }
                    finally{ffmpeg.av_dict_free(&verifiedOptions);format=f;}
                }
            }
            cancellation.ThrowIfCancellationRequested();Check(ffmpeg.avformat_find_stream_info(format,null),"find_stream_info");
            AVCodec* decoder=null;stream=ffmpeg.av_find_best_stream(format,AVMediaType.AVMEDIA_TYPE_AUDIO,-1,-1,&decoder,0);Check(stream,"find_audio_stream");
            AVStream* audioStream=format->streams[stream];
            expectedSeconds=audioStream->duration>0&&audioStream->time_base.num>0&&audioStream->time_base.den>0?
                (double)audioStream->duration*audioStream->time_base.num/audioStream->time_base.den:double.NaN;
            codec=ffmpeg.avcodec_alloc_context3(decoder);if(codec==null)throw new OutOfMemoryException();
            Check(ffmpeg.avcodec_parameters_to_context(codec,format->streams[stream]->codecpar),"copy_codec_parameters");
            codec->pkt_timebase=format->streams[stream]->time_base;codec->thread_count=1;Check(ffmpeg.avcodec_open2(codec,decoder,null),"open_decoder");
            SourceRate=codec->sample_rate;SourceChannels=codec->ch_layout.nb_channels;
            if(SourceRate<=0||SourceChannels<=0)throw new InvalidDataException("Invalid audio channel/rate metadata.");
            if(codec->codec_id==AVCodecID.AV_CODEC_ID_MP3&&inputBytes>=128)
            {
                long physicalTag=KnownTerminalId3Start(path,inputBytes);
                terminalId3Start=physicalTag<0?-1:physicalTag-(inputBytes-packetSpaceBytes);
            }
            AVChannelLayout mono;ffmpeg.av_channel_layout_default(&mono,1);SwrContext* r=null;
            try {Check(ffmpeg.swr_alloc_set_opts2(&r,&mono,AVSampleFormat.AV_SAMPLE_FMT_FLT,22050,&codec->ch_layout,codec->sample_fmt,codec->sample_rate,0,null),"configure_resampler");}
            finally {ffmpeg.av_channel_layout_uninit(&mono);resampler=r;}
            Check(ffmpeg.swr_init(resampler),"initialize_resampler");packet=ffmpeg.av_packet_alloc();frame=ffmpeg.av_frame_alloc();
            if(packet==null||frame==null)throw new OutOfMemoryException();
        }
        catch {Dispose();throw;}
    }
    public int Read(float[] destination)
    {
        int written=0;
        while(written<destination.Length)
        {
            cancellation.ThrowIfCancellationRequested();if(offset==buffered&&!Fill())break;
            int take=Math.Min(destination.Length-written,buffered-offset);Array.Copy(converted,offset,destination,written,take);offset+=take;written+=take;
        }
        return written;
    }
    private bool Fill()
    {
        offset=buffered=0;int planes=ffmpeg.av_sample_fmt_is_planar(codec->sample_fmt)!=0?SourceChannels:1;
        byte** input=stackalloc byte*[planes];
        fixed(float* output=converted)
        {
            byte* dst=(byte*)output;
            while(!decoderEnded)
            {
                cancellation.ThrowIfCancellationRequested();int result=ffmpeg.avcodec_receive_frame(codec,frame);
                if(result>=0)
                {
                    if(frame->sample_rate>0)decodedSeconds+=(double)frame->nb_samples/frame->sample_rate;
                    if(ffmpeg.swr_get_out_samples(resampler,frame->nb_samples)>converted.Length)throw new NotSupportedException("Unusually large decoded audio frame.");
                    for(int p=0;p<planes;p++)input[p]=frame->extended_data[p];
                    try {buffered=ffmpeg.swr_convert(resampler,&dst,converted.Length,input,frame->nb_samples);Check(buffered,"convert_audio_frame");}
                    finally {ffmpeg.av_frame_unref(frame);}
                    if(buffered>0)return true;continue;
                }
                if(result==ffmpeg.AVERROR_EOF){decoderEnded=true;break;}
                if(result!=ffmpeg.AVERROR(ffmpeg.EAGAIN))Check(result,"receive_audio_frame");
                if(inputEnded){Check(ffmpeg.avcodec_send_packet(codec,null),"flush_decoder");continue;}
                while(true)
                {
                    cancellation.ThrowIfCancellationRequested();result=ffmpeg.av_read_frame(format,packet);
                    if(result==ffmpeg.AVERROR_EOF){inputEnded=true;Check(ffmpeg.avcodec_send_packet(codec,null),"flush_decoder_at_eof");break;}
                    Check(result,"read_packet");if(packet->stream_index!=stream){ffmpeg.av_packet_unref(packet);continue;}
                    try
                    {
                        if(IsTrailingMp3Metadata(packet))continue;
                        int sent=ffmpeg.avcodec_send_packet(codec,packet);
                        try{Check(sent,"send_audio_packet");}
                        catch(InvalidDataException error)when(sent==ffmpeg.AVERROR_INVALIDDATA)
                        {
                            firstSkippedError??=error;
                            long position=packet->pos;
                            if(position>=0&&metadataInput is not null)
                                position=metadataInput.IsContiguousPhysicalPacket(position,packet->size)?metadataInput.PhysicalPosition(position):-1;
                            var skipped=new SkippedAudioPacket(position,packet->size,packet->duration,codec->pkt_timebase.num,codec->pkt_timebase.den);
                            skippedPackets.Add(skipped);
                            // Reject unknown durations/counts immediately; full coverage
                            // remains mandatory when the complete decode reaches EOF.
                            if(skipped.Duration<=0||skipped.TimebaseNumerator<=0||skipped.TimebaseDenominator<=0||
                                skipped.Position<0||skipped.Bytes<=0||skippedPackets.Count>10)throw;
                        }
                    }
                    finally {ffmpeg.av_packet_unref(packet);}
                    break;
                }
            }
            if(!resamplerEnded)
            {
                buffered=ffmpeg.swr_convert(resampler,&dst,converted.Length,null,0);Check(buffered,"flush_resampler");
                if(buffered>0)return true;
                if(skippedPackets.Count>0)
                {
                    try{Recovery=RecoveryAcceptance.Validate(expectedSeconds,decodedSeconds,skippedPackets,inputEnded&&decoderEnded);}
                    catch(InvalidDataException rejected){throw new InvalidDataException(rejected.Message,firstSkippedError);}
                }
                resamplerEnded=true;
            }
        }
        return false;
    }
    // Retained accepted guard: a terminal Lyrics3/ID3v1 packet is metadata, not audio.
    private bool IsTrailingMp3Metadata(AVPacket* candidate)
    {
        // The MP3 parser can split an ID3v1 footer into apparent short frames.
        // Skip only packets wholly inside a separately verified final tag region.
        if(codec->codec_id==AVCodecID.AV_CODEC_ID_MP3&&terminalId3Start>=0&&candidate->pos>=terminalId3Start&&
            candidate->size>=0&&candidate->pos<=packetSpaceBytes-candidate->size)return true;
        if(codec->codec_id!=AVCodecID.AV_CODEC_ID_MP3||candidate->pos<0||candidate->size<11||candidate->pos+candidate->size!=packetSpaceBytes)return false;
        var bytes=new ReadOnlySpan<byte>(candidate->data,candidate->size);
        bool id3v1=bytes.Length>=128&&bytes.Slice(bytes.Length-128,3).SequenceEqual("TAG"u8);int lyricsEnd=bytes.Length-(id3v1?128:0);
        if(lyricsEnd==0)return id3v1;
        // Observed complete non-audio trailer: an empty JSON object immediately
        // before the final ID3v1 block. Do not generalize to damaged MP3 frames.
        if(id3v1&&lyricsEnd==2&&bytes[..2].SequenceEqual("{}"u8))return true;
        // Some downloaders accidentally append complete printable PHP/getID3
        // deprecation lines before that envelope. Validate every line; arbitrary
        // binary data, audio-spanning packets and incomplete text still fail.
        if(id3v1&&lyricsEnd>2&&bytes.Slice(lyricsEnd-2,2).SequenceEqual("{}"u8)&&
            IsGetId3DiagnosticText(bytes[..(lyricsEnd-2)]))return true;
        if(lyricsEnd<26||!bytes.StartsWith("LYRICSBEGIN"u8)||!bytes.Slice(lyricsEnd-9,9).SequenceEqual("LYRICS200"u8))return false;
        int declared=0;foreach(byte digit in bytes.Slice(lyricsEnd-15,6)){if(digit is <(byte)'0' or >(byte)'9')return false;declared=declared*10+digit-(byte)'0';}
        return declared==lyricsEnd-15;
    }
    private static bool IsGetId3DiagnosticText(ReadOnlySpan<byte> text)
    {
        if(text.Length==0||text.Length>1024*1024)return false;
        foreach(byte value in text)if(value is not (9 or 10 or 13)&&value is <32 or >126)return false;
        int lines=0;
        while(!text.IsEmpty)
        {
            int newline=text.IndexOf((byte)10);var line=newline<0?text:text[..newline];text=newline<0?default:text[(newline+1)..];
            if(!line.IsEmpty&&line[^1]==13)line=line[..^1];
            if(line.IsEmpty)continue;
            if(!line.StartsWith("Deprecated: Array and string offset access syntax with curly braces is deprecated in /"u8)&&
                !line.StartsWith("Deprecated: Function get_magic_quotes_runtime() is deprecated in /"u8))return false;
            if(line.IndexOf("/vendor/getID3/"u8)<0)return false;
            int suffix=line.LastIndexOf(".php on line "u8);
            if(suffix<0)return false;
            var number=line[(suffix+13)..];if(number.IsEmpty)return false;
            foreach(byte value in number)if(value is <(byte)'0' or >(byte)'9')return false;
            lines++;
        }
        return lines>0;
    }
    private static long KnownTerminalId3Start(string path,long expectedBytes)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length!=expectedBytes)throw new InvalidDataException("source_changed_before_metadata_check");
        int count=(int)Math.Min(expectedBytes,130);byte[] tail=new byte[count];input.Position=expectedBytes-count;input.ReadExactly(tail);
        int tag=count-128;
        if(!tail.AsSpan(tag,3).SequenceEqual("TAG"u8))return -1;
        return expectedBytes-128-(tag==2&&tail.AsSpan(0,2).SequenceEqual("{}"u8)?2:0);
    }
    private void Check(int result,string operation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(metadataInput?.Failure is Exception ioFailure)throw new IOException("Validated metadata input failed.",ioFailure);
        if(result>=0)return;byte* message=stackalloc byte[512];ffmpeg.av_strerror(result,message,512);
        string description=Marshal.PtrToStringUTF8((nint)message)??"FFmpeg audio operation failed.";
        string codecName=codec==null?"unopened":codec->codec_id.ToString();
        long packetPosition=packet==null?-1:packet->pos;
        if(packetPosition>=0&&metadataInput is not null)packetPosition=metadataInput.PhysicalPosition(packetPosition);
        var failure=new InvalidDataException($"FFmpeg operation={operation}; nativeCode={result}; codec={codecName}; packetPosition={packetPosition}; packetBytes={(packet==null?0:packet->size)}; sourceBytes={inputBytes}; {description}");
        if(result==ffmpeg.AVERROR_INVALIDDATA&&metadataInput is null&&codec!=null&&codec->codec_id==AVCodecID.AV_CODEC_ID_MP3&&operation=="send_audio_packet")
        {
            var layout=Mp3MetadataLayout.Inspect(sourcePath,inputBytes,cancellation);
            if(layout is not null&&layout.RemovableRanges.Count>0)throw new KnownMp3MetadataException(layout,failure);
        }
        throw failure;
    }
    public void Dispose()
    {
        SwrContext* r=resampler;if(r!=null)ffmpeg.swr_free(&r);resampler=null;
        AVFrame* f=frame;if(f!=null)ffmpeg.av_frame_free(&f);frame=null;
        AVPacket* p=packet;if(p!=null)ffmpeg.av_packet_free(&p);packet=null;
        AVCodecContext* c=codec;if(c!=null)ffmpeg.avcodec_free_context(&c);codec=null;
        AVFormatContext* a=format;if(a!=null)ffmpeg.avformat_close_input(&a);format=null;
        metadataInput?.Dispose();metadataInput=null;
        GC.KeepAlive(interrupt);
    }
}
