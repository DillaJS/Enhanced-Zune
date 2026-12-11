using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace ZuneMusic;

// All calls into FFmpeg belong to the decoder worker, never the device thread.
internal unsafe sealed class FfmpegDecoder : IDisposable
{
    AVFormatContext* format;
    AVCodecContext* codec;
    SwrContext* resampler;
    AVPacket* packet;
    AVFrame* frame;
    readonly int stream;
    readonly int rate;
    readonly long inputBytes;
    readonly float[] converted = new float[65536 * 2];
    int buffered, offset;
    bool inputEnded, decoderEnded, resamplerEnded;
    bool locateTimestamp;
    long timestampOrigin;
    long seekAlignment;
    public long Position { get; private set; }
    public long Length { get; private set; }
    public int SourceRate { get; }
    public int OutputRate => rate;
    public int SourceChannels { get; }
    public string CodecName { get; }
    public string Path { get; }
    public int IgnoredTrailingTagPackets { get; private set; }

    static FfmpegDecoder()
    {
        ffmpeg.RootPath = Environment.GetEnvironmentVariable("ZUNE_FFMPEG_PATH")
            ?? System.IO.Path.Combine(AppContext.BaseDirectory, "native");
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
        if ((ffmpeg.avcodec_version() >> 16) != 61 || (ffmpeg.avformat_version() >> 16) != 61 ||
            (ffmpeg.avutil_version() >> 16) != 59 || (ffmpeg.swresample_version() >> 16) != 5)
            throw new NotSupportedException("This Music host requires the qualified FFmpeg 7 native libraries (61/61/59/5).");
    }

    public FfmpegDecoder(string path, int outputRate)
    {
        path = System.IO.Path.GetFullPath(path);
        Path = path; rate = outputRate;
        try
        {
            if (!System.IO.Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new FileNotFoundException("A local audio file is required.", path);
            inputBytes = new FileInfo(path).Length;
            AVFormatContext* f = null;
            AVDictionary* options = null;
            Check(ffmpeg.av_dict_set(&options, "protocol_whitelist", LocalAudioInput.Protocols, 0));
            Check(ffmpeg.av_dict_set(&options, "format_whitelist", LocalAudioInput.Formats, 0));
            try { Check(ffmpeg.avformat_open_input(&f, path, null, &options)); }
            finally { ffmpeg.av_dict_free(&options); format = f; }
            Check(ffmpeg.avformat_find_stream_info(format, null));
            AVCodec* decoder = null;
            stream = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, &decoder, 0);
            Check(stream);
            codec = ffmpeg.avcodec_alloc_context3(decoder);
            if (codec == null) throw new OutOfMemoryException();
            Check(ffmpeg.avcodec_parameters_to_context(codec, format->streams[stream]->codecpar));
            codec->pkt_timebase = format->streams[stream]->time_base;
            // One ordinary audio decoder does not need a video-sized codec thread pool.
            codec->thread_count = 1;
            Check(ffmpeg.avcodec_open2(codec, decoder, null));
            SourceRate = codec->sample_rate; SourceChannels = codec->ch_layout.nb_channels;
            CodecName = Marshal.PtrToStringAnsi((nint)decoder->name) ?? "audio";
            AVStream* s = format->streams[stream];
            timestampOrigin = s->start_time == ffmpeg.AV_NOPTS_VALUE ? 0 : s->start_time;
            seekAlignment = SourceRate / Gcd(SourceRate, rate);
            double duration = s->duration != ffmpeg.AV_NOPTS_VALUE ? s->duration * ffmpeg.av_q2d(s->time_base)
                : format->duration / (double)ffmpeg.AV_TIME_BASE;
            if (!double.IsFinite(duration) || duration <= 0) throw new NotSupportedException("The audio file has no usable finite duration.");
            Length = checked((long)Math.Round(duration * rate));
            packet = ffmpeg.av_packet_alloc(); frame = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null) throw new OutOfMemoryException();
            CreateResampler();
            // Container/bitrate duration can be an estimate (including the user's
            // VBR MP3). Decode a timestamp-located tail to find the real endpoint;
            // do not trim a file according to its estimated duration.
            SeekCore(Math.Max(0, Length - 3L * rate), true);
            float[] tail = new float[8192 * 2];
            while (Read(tail, 0, 8192) > 0) { }
            SeekCore(0, false);
        }
        catch { Dispose(); throw; }
    }

    void CreateResampler()
    {
        AVChannelLayout stereo;
        ffmpeg.av_channel_layout_default(&stereo, 2);
        SwrContext* r = null;
        try { Check(ffmpeg.swr_alloc_set_opts2(&r, &stereo, AVSampleFormat.AV_SAMPLE_FMT_FLT, rate,
            &codec->ch_layout, codec->sample_fmt, codec->sample_rate, 0, null)); }
        finally { ffmpeg.av_channel_layout_uninit(&stereo); }
        resampler = r;
        if (codec->ch_layout.nb_channels == 1)
        {
            // Preserve the accepted MonoToStereoSampleProvider behavior: copy
            // mono to both channels at unity, rather than SWR's -3 dB pan law.
            double* mono = stackalloc double[2] { 1, 1 };
            Check(ffmpeg.swr_set_matrix(resampler, mono, 1));
        }
        Check(ffmpeg.swr_init(resampler));
    }

    public int Read(float[] destination, int destinationOffset, int frames)
    {
        int written = 0;
        while (written < frames)
        {
            if (offset == buffered && !Fill()) break;
            int take = Math.Min(frames - written, buffered - offset);
            Array.Copy(converted, offset * 2, destination, destinationOffset + written * 2, take * 2);
            offset += take; written += take; Position += take;
        }
        if (written == 0 && resamplerEnded) Length = Position;
        return written;
    }

    bool Fill()
    {
        offset = buffered = 0;
        int planes = ffmpeg.av_sample_fmt_is_planar(codec->sample_fmt) != 0 ? SourceChannels : 1;
        byte** input = stackalloc byte*[planes];
        fixed (float* output = converted)
        {
            byte* dst = (byte*)output;
            while (!decoderEnded)
            {
                int result = ffmpeg.avcodec_receive_frame(codec, frame);
                if (result >= 0)
                {
                    int skip = 0;
                    // Audio frame PTS incorporates codec skip/priming. The
                    // best-effort field can retain the pre-skip packet time
                    // (notably Opus's 312-sample preskip) and shift a seek.
                    long timestamp = frame->pts != ffmpeg.AV_NOPTS_VALUE ? frame->pts : frame->best_effort_timestamp;
                    if (timestamp != ffmpeg.AV_NOPTS_VALUE)
                    {
                        long absolute = ffmpeg.av_rescale_q(timestamp - timestampOrigin, format->streams[stream]->time_base,
                            new AVRational { num = 1, den = SourceRate });
                        if (locateTimestamp)
                        {
                            long aligned = Math.Max(0, (absolute + seekAlignment - 1) / seekAlignment * seekAlignment);
                            skip = checked((int)(aligned - absolute));
                            if (skip >= frame->nb_samples) { ffmpeg.av_frame_unref(frame); continue; }
                            Position = aligned * rate / SourceRate;
                            locateTimestamp = false;
                        }
                    }
                    else if (locateTimestamp) { ffmpeg.av_frame_unref(frame); throw new NotSupportedException("This audio stream cannot be located by timestamp."); }
                    if (ffmpeg.swr_get_out_samples(resampler, frame->nb_samples) > converted.Length / 2)
                        throw new NotSupportedException("The audio decoder produced an unusually large frame.");
                    int bytes = ffmpeg.av_get_bytes_per_sample(codec->sample_fmt);
                    for (int p = 0; p < planes; p++) input[p] = frame->extended_data[p] + skip * bytes * (planes == 1 ? SourceChannels : 1);
                    try { buffered = ffmpeg.swr_convert(resampler, &dst, converted.Length / 2, input, frame->nb_samples - skip); Check(buffered); }
                    finally { ffmpeg.av_frame_unref(frame); }
                    if (buffered > 0) return true;
                    continue;
                }
                if (result == ffmpeg.AVERROR_EOF) { decoderEnded = true; break; }
                if (result != ffmpeg.AVERROR(ffmpeg.EAGAIN)) Check(result);
                if (inputEnded) { Check(ffmpeg.avcodec_send_packet(codec, null)); continue; }
                while (true)
                {
                    result = ffmpeg.av_read_frame(format, packet);
                    if (result == ffmpeg.AVERROR_EOF) { inputEnded = true; Check(ffmpeg.avcodec_send_packet(codec, null)); break; }
                    Check(result);
                    if (packet->stream_index != stream) { ffmpeg.av_packet_unref(packet); continue; }
                    try
                    {
                        if (IsTrailingMp3Metadata(packet))
                        {
                            // Some MP3 demuxers expose a terminal Lyrics3/ID3v1
                            // tag as one last audio packet. It contains no audio;
                            // rejecting the whole track here loses a valid file.
                            IgnoredTrailingTagPackets++;
                            continue;
                        }
                        int sent = ffmpeg.avcodec_send_packet(codec, packet);
                        Check(sent);
                    }
                    finally { ffmpeg.av_packet_unref(packet); }
                    break;
                }
            }
            if (!resamplerEnded)
            {
                buffered = ffmpeg.swr_convert(resampler, &dst, converted.Length / 2, null, 0); Check(buffered);
                if (buffered > 0) return true;
                resamplerEnded = true;
            }
        }
        return false;
    }

    static int Gcd(int a, int b) { while (b != 0) { int c = a % b; a = b; b = c; } return a; }

    bool IsTrailingMp3Metadata(AVPacket* candidate)
    {
        if (codec->codec_id != AVCodecID.AV_CODEC_ID_MP3 || candidate->pos < 0 || candidate->size < 11 ||
            candidate->pos + candidate->size != inputBytes) return false;
        var bytes = new ReadOnlySpan<byte>(candidate->data, candidate->size);
        bool id3v1 = bytes.Length >= 128 && bytes.Slice(bytes.Length - 128, 3).SequenceEqual("TAG"u8);
        int lyricsEnd = bytes.Length - (id3v1 ? 128 : 0);
        if (lyricsEnd == 0) return id3v1;
        // Some files leave a literal {} immediately before the final ID3v1 tag.
        if (id3v1 && lyricsEnd == 2 && bytes.StartsWith("{}"u8)) return true;
        if (lyricsEnd < 26 || !bytes.StartsWith("LYRICSBEGIN"u8) ||
            !bytes.Slice(lyricsEnd - 9, 9).SequenceEqual("LYRICS200"u8)) return false;
        int declared = 0;
        foreach (byte digit in bytes.Slice(lyricsEnd - 15, 6))
        {
            if (digit is < (byte)'0' or > (byte)'9') return false;
            declared = declared * 10 + digit - (byte)'0';
        }
        return declared == lyricsEnd - 15;
    }

    void ReopenCodec()
    {
        AVCodecContext* old = codec; ffmpeg.avcodec_free_context(&old); codec = null;
        AVCodec* decoder = ffmpeg.avcodec_find_decoder(format->streams[stream]->codecpar->codec_id);
        codec = ffmpeg.avcodec_alloc_context3(decoder);
        if (codec == null) throw new OutOfMemoryException();
        Check(ffmpeg.avcodec_parameters_to_context(codec, format->streams[stream]->codecpar));
        codec->pkt_timebase = format->streams[stream]->time_base; codec->thread_count = 1;
        Check(ffmpeg.avcodec_open2(codec, decoder, null));
    }

    void ReopenAtFileBeginning()
    {
        // Seeking to timestamp zero is not equivalent to opening the file.
        // MOV/AAC may need negative-timestamp priming packets before time zero;
        // skipping them also changes later AAC noise-substitution state.
        AVFormatContext* fresh = null;
        AVDictionary* options = null;
        Check(ffmpeg.av_dict_set(&options, "protocol_whitelist", LocalAudioInput.Protocols, 0));
        Check(ffmpeg.av_dict_set(&options, "format_whitelist", LocalAudioInput.Formats, 0));
        try
        {
            Check(ffmpeg.avformat_open_input(&fresh, Path, null, &options));
            Check(ffmpeg.avformat_find_stream_info(fresh, null));
            int selected = ffmpeg.av_find_best_stream(fresh, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (selected != stream) throw new InvalidDataException("The audio stream changed while reopening the local file.");
            AVFormatContext* previous = format; format = fresh; fresh = null;
            ffmpeg.avformat_close_input(&previous);
        }
        finally { ffmpeg.av_dict_free(&options); if (fresh != null) ffmpeg.avformat_close_input(&fresh); }
    }

    // Backseek with two seconds of decoder/filter preroll. Starting the resampler
    // on a source-rate/output-rate common phase preserves continuous SRC alignment.
    // Very early seeks use the original beginning and its codec priming instead.
    public void Seek(long target)
    {
        target = Math.Clamp(target, 0, Length);
        SeekCore(target, true);
    }
    void SeekCore(long target, bool fast)
    {
        AVStream* s = format->streams[stream];
        // ASF/WMA packet timestamps are millisecond based and do not uniquely
        // identify 2048-sample frame boundaries. Until a qualified packet index
        // exists, decode from the beginning for accurate WMA seeks and duration.
        bool coarseWma = codec->codec_id is AVCodecID.AV_CODEC_ID_WMAV1 or AVCodecID.AV_CODEC_ID_WMAV2
            or AVCodecID.AV_CODEC_ID_WMAPRO or AVCodecID.AV_CODEC_ID_WMALOSSLESS or AVCodecID.AV_CODEC_ID_WMAVOICE;
        long from = fast && !coarseWma && target > 3L * rate ? target - 2L * rate : 0;
        long timestamp = timestampOrigin + ffmpeg.av_rescale_q(from, new AVRational { num = 1, den = rate }, s->time_base);
        ffmpeg.av_packet_unref(packet); ffmpeg.av_frame_unref(frame);
        if (from == 0) ReopenAtFileBeginning();
        else Check(ffmpeg.avformat_seek_file(format, stream, long.MinValue, timestamp, timestamp, ffmpeg.AVSEEK_FLAG_BACKWARD));
        // Recreate codec state so independent seeks are repeatable, including
        // AAC's noise-substitution generator and Opus's initial preskip.
        ReopenCodec();
        ffmpeg.av_packet_unref(packet); ffmpeg.av_frame_unref(frame);
        SwrContext* r = resampler; ffmpeg.swr_free(&r); resampler = null; CreateResampler();
        offset = buffered = 0; inputEnded = decoderEnded = resamplerEnded = false; Position = 0;
        IgnoredTrailingTagPackets = 0;
        locateTimestamp = from > 0;
        float[] discard = new float[8192 * 2];
        while (Position < target && Read(discard, 0, (int)Math.Min(8192, target - Position)) > 0) { }
    }

    static void Check(int result)
    {
        if (result >= 0) return;
        byte* message = stackalloc byte[512]; ffmpeg.av_strerror(result, message, 512);
        throw new InvalidDataException(Marshal.PtrToStringUTF8((nint)message) ?? "FFmpeg audio operation failed.");
    }

    public void Dispose()
    {
        SwrContext* r = resampler; if (r != null) ffmpeg.swr_free(&r); resampler = null;
        AVFrame* f = frame; if (f != null) ffmpeg.av_frame_free(&f); frame = null;
        AVPacket* p = packet; if (p != null) ffmpeg.av_packet_free(&p); packet = null;
        AVCodecContext* c = codec; if (c != null) ffmpeg.avcodec_free_context(&c); codec = null;
        AVFormatContext* a = format; if (a != null) ffmpeg.avformat_close_input(&a); format = null;
    }
}

