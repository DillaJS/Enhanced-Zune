using FFmpeg.AutoGen;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ZuneMusic;

internal static unsafe class DecoderDiagnostic
{
    public static int Run(string[] args)
    {
        if (args.Length is not (2 or 3)) return 2;
        ffmpeg.RootPath = Environment.GetEnvironmentVariable("ZUNE_FFMPEG_PATH") ?? Path.Combine(AppContext.BaseDirectory, "native");
        AVFormatContext* format = null; AVCodecContext* codec = null; AVFrame* frame = null; AVPacket* packet = null;
        var failures = new List<object>();
        var firstPackets = new List<object>(); var firstFrames = new List<object>();
        try
        {
            AVDictionary* options = null;
            ffmpeg.av_dict_set(&options, "protocol_whitelist", LocalAudioInput.Protocols, 0);
            ffmpeg.av_dict_set(&options, "format_whitelist", LocalAudioInput.Formats, 0);
            int open;
            try { open = ffmpeg.avformat_open_input(&format, Path.GetFullPath(args[0]), null, &options); }
            finally { ffmpeg.av_dict_free(&options); }
            if (open < 0) throw new InvalidDataException("avformat_open_input " + open);
            int info = ffmpeg.avformat_find_stream_info(format, null);
            AVCodec* implementation = null;
            int stream = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, &implementation, 0);
            if (stream < 0) throw new InvalidDataException("av_find_best_stream " + stream);
            codec = ffmpeg.avcodec_alloc_context3(implementation);
            ffmpeg.avcodec_parameters_to_context(codec, format->streams[stream]->codecpar);
            codec->pkt_timebase = format->streams[stream]->time_base; codec->thread_count = 1;
            if (ffmpeg.avcodec_open2(codec, implementation, null) < 0) throw new InvalidDataException("avcodec_open2");
            int? seekZeroResult = null;
            if (args.Length == 3 && args[2] == "seek-zero")
            {
                long origin = format->streams[stream]->start_time;
                if (origin == ffmpeg.AV_NOPTS_VALUE) origin = 0;
                seekZeroResult = ffmpeg.avformat_seek_file(format, stream, long.MinValue, origin, origin, ffmpeg.AVSEEK_FLAG_BACKWARD);
            }
            frame = ffmpeg.av_frame_alloc(); packet = ffmpeg.av_packet_alloc();
            long frames = 0, packets = 0;
            void Failure(string stage, int error, AVPacket* p)
            {
                byte* message = stackalloc byte[512]; ffmpeg.av_strerror(error, message, 512);
                failures.Add(new { stage, error, message = Marshal.PtrToStringUTF8((nint)message), packetIndex = packets,
                    position = p->pos, bytes = p->size, pts = p->pts, duration = p->duration });
            }
            int result;
            while ((result = ffmpeg.av_read_frame(format, packet)) >= 0)
            {
                if (packet->stream_index == stream)
                {
                    packets++;
                    if (firstPackets.Count < 8) firstPackets.Add(new { index = packets, position = packet->pos, bytes = packet->size,
                        pts = packet->pts, dts = packet->dts, duration = packet->duration });
                    int sent = ffmpeg.avcodec_send_packet(codec, packet);
                    if (sent < 0) Failure("avcodec_send_packet", sent, packet);
                    else
                    {
                        int received;
                        while ((received = ffmpeg.avcodec_receive_frame(codec, frame)) >= 0)
                        {
                            if (firstFrames.Count < 8) firstFrames.Add(new { pts = frame->pts, best = frame->best_effort_timestamp,
                                samples = frame->nb_samples, frameRate = frame->sample_rate, channels = frame->ch_layout.nb_channels });
                            frames += frame->nb_samples; ffmpeg.av_frame_unref(frame);
                        }
                        if (received != ffmpeg.AVERROR_EOF && received != ffmpeg.AVERROR(ffmpeg.EAGAIN)) Failure("avcodec_receive_frame", received, packet);
                    }
                }
                ffmpeg.av_packet_unref(packet);
            }
            File.WriteAllText(args[1], JsonSerializer.Serialize(new { input = Path.GetFullPath(args[0]), info, sourceRate = codec->sample_rate,
                channels = codec->ch_layout.nb_channels, codecProfile = codec->profile, frameSize = codec->frame_size,
                timeBaseNumerator = format->streams[stream]->time_base.num, timeBaseDenominator = format->streams[stream]->time_base.den,
                streamStart = format->streams[stream]->start_time, seekZeroResult, frames, packets,
                firstPackets, firstFrames, terminalReadCode = result, failures }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        finally { ffmpeg.av_packet_free(&packet); ffmpeg.av_frame_free(&frame); ffmpeg.avcodec_free_context(&codec); ffmpeg.avformat_close_input(&format); }
    }
}
