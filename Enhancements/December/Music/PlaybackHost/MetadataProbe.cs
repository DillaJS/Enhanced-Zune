using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen;

namespace ZuneMusic;

// A separate, short-lived metadata invocation. It never opens Collection APIs,
// modifies media, or starts an audio output. The native caller owns its timeout.
internal static unsafe class MetadataProbe
{
    const uint Size = 9616, Version = 1;
    public static int Run(string[] args)
    {
        if (args.Length != 2) return 2;
        AVFormatContext* format = null;
        AVDictionary* options = null;
        string? art = null;
        try
        {
            string path = Path.GetFullPath(args[0]);
            string result = Path.GetFullPath(args[1]);
            if (path.Length > 1023 || result.Length > 1000 || !Path.IsPathFullyQualified(path)) return 3;
            Directory.CreateDirectory(Path.GetDirectoryName(result)!);
            var before = new FileInfo(path);
            long bytes = before.Length, written = before.LastWriteTimeUtc.ToFileTimeUtc();
            ffmpeg.RootPath = Environment.GetEnvironmentVariable("ZUNE_FFMPEG_PATH") ?? Path.Combine(AppContext.BaseDirectory, "native");
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
            if ((ffmpeg.avformat_version() >> 16) != 61 || (ffmpeg.avcodec_version() >> 16) != 61 || (ffmpeg.avutil_version() >> 16) != 59)
                throw new NotSupportedException("Unqualified FFmpeg ABI.");
            Check(ffmpeg.av_dict_set(&options, "protocol_whitelist", LocalAudioInput.Protocols, 0));
            Check(ffmpeg.av_dict_set(&options, "format_whitelist", LocalAudioInput.Formats, 0));
            Check(ffmpeg.av_dict_set(&options, "probesize", "8388608", 0));
            Check(ffmpeg.av_dict_set(&options, "analyzeduration", "3000000", 0));
            Check(ffmpeg.avformat_open_input(&format, path, null, &options));
            Check(ffmpeg.avformat_find_stream_info(format, null));
            int index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            bool nonMusic = index < 0;
            for (uint i = 0; i < format->nb_streams; i++)
                if (format->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO &&
                    (format->streams[i]->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0) nonMusic = true;
            if (nonMusic)
            {
                ffmpeg.avformat_close_input(&format);
                return WriteNonMusic(path, result, bytes, written);
            }
            AVStream* stream = format->streams[index];
            AVCodecParameters* codec = stream->codecpar;
            string title = Tag(format,stream,"title"), album = Tag(format,stream,"album"), artist = Tag(format,stream,"artist", "author"),
                albumArtist = Tag(format,stream,"album_artist", "albumartist", "ALBUM ARTIST"), genre = Tag(format,stream,"genre"), date = Tag(format,stream,"date", "year");
            uint track = FirstNumber(Tag(format,stream,"track", "tracknumber")), disc = FirstNumber(Tag(format,stream,"disc", "discnumber"));
            uint year = date.Length >= 4 && uint.TryParse(date.AsSpan(0, 4), out uint y) && y is >= 1 and <= 9999 ? y : 0;
            double seconds = stream->duration != ffmpeg.AV_NOPTS_VALUE ? stream->duration * ffmpeg.av_q2d(stream->time_base)
                : format->duration / (double)ffmpeg.AV_TIME_BASE;
            long duration = double.IsFinite(seconds) && seconds >= 0 && seconds * 1000 <= int.MaxValue ? (long)Math.Round(seconds * 1000) : -1;
            long bitrate = codec->bit_rate > 0 ? codec->bit_rate : format->bit_rate;
            string container = Marshal.PtrToStringUTF8((nint)format->iformat->name) ?? "";
            string codecName = ffmpeg.avcodec_get_name(codec->codec_id) ?? "";
            uint rate = (uint)Math.Max(0, codec->sample_rate), channels = (uint)Math.Max(0, codec->ch_layout.nb_channels);
            uint bits = (uint)Math.Max(0, codec->bits_per_raw_sample > 0 ? codec->bits_per_raw_sample : codec->bits_per_coded_sample);
            for (uint i = 0; i < format->nb_streams; i++)
            {
                AVStream* picture = format->streams[i];
                if ((picture->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) == 0 || picture->attached_pic.size <= 0 || picture->attached_pic.size > 8 * 1024 * 1024) continue;
                string? extension = picture->codecpar->codec_id switch { AVCodecID.AV_CODEC_ID_MJPEG => ".jpg", AVCodecID.AV_CODEC_ID_PNG => ".png", AVCodecID.AV_CODEC_ID_WEBP => ".webp", AVCodecID.AV_CODEC_ID_BMP => ".bmp", _ => null };
                if (extension == null) continue;
                art = result + extension;
                byte[] pictureBytes = new ReadOnlySpan<byte>(picture->attached_pic.data, picture->attached_pic.size).ToArray();
                File.WriteAllBytes(art, pictureBytes);
                break;
            }
            // FFmpeg can identify AIFF audio without exposing a trailing ID3 chunk.
            // Read tags only, preserve positive reader facts and retain the same wire.
            if (container == "aiff" && AiffTagFallback.TryRead(path, out var tags))
            {
                if (title.Length == 0) title = tags.Title;
                if (album.Length == 0) album = tags.Album;
                if (artist.Length == 0) artist = tags.Artist;
                if (albumArtist.Length == 0) albumArtist = tags.AlbumArtist;
                if (genre.Length == 0) genre = tags.Genre;
                if (date.Length == 0 && tags.Year != 0) date = tags.Year.ToString(CultureInfo.InvariantCulture);
                if (track == 0) track = tags.Track;
                if (disc == 0) disc = tags.Disc;
                if (year == 0 && date.Length >= 4 && uint.TryParse(date.AsSpan(0, 4), out uint fallbackYear) && fallbackYear is >= 1 and <= 9999) year = fallbackYear;
                if (art == null && tags.Picture != null)
                {
                    string fallbackArt = result + tags.PictureExtension;
                    try { File.WriteAllBytes(fallbackArt, tags.Picture); art = fallbackArt; }
                    catch { try { File.Delete(fallbackArt); } catch { } }
                }
            }
            if (title.Length == 0) title = Path.GetFileNameWithoutExtension(path);
            ffmpeg.avformat_close_input(&format);
            // Reuse the actual reader's bounded tail calibration, so imported
            // duration and the engine agree even when a container estimate is short.
            using (var reader = new FfmpegDecoder(path, rate > 0 ? checked((int)rate) : 48000))
            {
                duration = (long)Math.Round(reader.Length * 1000.0 / (rate > 0 ? rate : 48000));
                if (duration < 0 || duration > int.MaxValue) throw new NotSupportedException("Audio duration exceeds the original Music field.");
            }
            var after = new FileInfo(path);
            if (after.Length != bytes || after.LastWriteTimeUtc.ToFileTimeUtc() != written) throw new IOException("Source changed while reading metadata.");
            Directory.CreateDirectory(Path.GetDirectoryName(result)!);
            using var output = new BinaryWriter(new FileStream(result, FileMode.Create, FileAccess.Write, FileShare.Read), Encoding.Unicode);
            output.Write(Size); output.Write(Version); output.Write(1u); output.Write(3u | (art == null ? 0u : 4u));
            output.Write(0); output.Write(rate); output.Write(channels); output.Write(0u);
            output.Write(duration); output.Write((ulong)bytes); output.Write((ulong)written);
            output.Write((uint)Math.Clamp(bitrate, 0, uint.MaxValue)); output.Write(track); output.Write(disc); output.Write(year); output.Write(bits); output.Write(0u);
            Ascii(output, container, 128); Ascii(output, codecName, 64);
            Wide(output, path, 1024); Wide(output, title, 512); Wide(output, album, 512); Wide(output, artist, 512);
            Wide(output, albumArtist, 512); Wide(output, genre, 512); Wide(output, date, 64); Wide(output, art ?? "", 1024);
            if (output.BaseStream.Position != Size) throw new InvalidDataException("Music metadata protocol size.");
            return 0;
        }
        catch (Exception error)
        {
            if (art != null) { try { File.Delete(art); } catch { } }
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            // Early path/FileInfo failures can happen before FFmpeg is initialized.
            // A null dictionary needs no native cleanup and must not initialize it.
            if (options != null) ffmpeg.av_dict_free(&options);
            if (format != null) ffmpeg.avformat_close_input(&format);
        }
    }
    static int WriteNonMusic(string path, string result, long bytes, long written)
    {
        var after = new FileInfo(path);
        if (after.Length != bytes || after.LastWriteTimeUtc.ToFileTimeUtc() != written) throw new IOException("Source changed while identifying nonmusic.");
        using var output = new BinaryWriter(new FileStream(result, FileMode.Create, FileAccess.Write, FileShare.Read), Encoding.Unicode);
        output.Write(Size); output.Write(Version); output.Write(2u); output.Write(3u);
        output.Write(0); output.Write(0u); output.Write(0u); output.Write(0u);
        output.Write(-1L); output.Write((ulong)bytes); output.Write((ulong)written);
        for (int i = 0; i < 6; i++) output.Write(0u);
        Ascii(output,"",128); Ascii(output,"",64); Wide(output,path,1024);
        for (int i = 0; i < 5; i++) Wide(output,"",512);
        Wide(output,"",64); Wide(output,"",1024);
        if (output.BaseStream.Position != Size) throw new InvalidDataException("Nonmusic metadata wire size.");
        return 0;
    }
    static string Tag(AVFormatContext* format, AVStream* stream, params string[] names)
    {
        foreach (string name in names)
        {
            AVDictionaryEntry* entry = ffmpeg.av_dict_get(format->metadata, name, null, 0);
            if (entry == null) entry = ffmpeg.av_dict_get(stream->metadata, name, null, 0);
            if (entry != null)
            {
                string value = Marshal.PtrToStringUTF8((nint)entry->value)?.Trim() ?? "";
                if (value.Length != 0) return value;
            }
        }
        return "";
    }
    static uint FirstNumber(string text)
    {
        string first = text.Split('/')[0].Trim();
        return uint.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) ? value : 0;
    }
    static void Wide(BinaryWriter writer, string value, int count)
    {
        int length = Math.Min(value.Length, count - 1);
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        byte[] data = new byte[count * 2];
        Encoding.Unicode.GetBytes(value.AsSpan(0, length), data);
        writer.Write(data);
    }
    static void Ascii(BinaryWriter writer, string value, int count)
    {
        byte[] data = new byte[count];
        Encoding.ASCII.GetBytes(value.AsSpan(0, Math.Min(value.Length, count - 1)), data);
        writer.Write(data);
    }
    static void Check(int error)
    {
        if (error >= 0) return;
        byte* message = stackalloc byte[512]; ffmpeg.av_strerror(error, message, 512);
        throw new InvalidDataException(Marshal.PtrToStringUTF8((nint)message) ?? "Music metadata read failed.");
    }
}
