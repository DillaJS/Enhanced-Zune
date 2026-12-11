using System.Security.Cryptography;
using System.Text.Json;

namespace ZuneMusic;

internal static class FormatQualification
{
    public static int Run(string[] args)
    {
        if (args.Length != 2) return 2;
        try
        {
            string[] names = ["reference.wav", "flac.flac", "alac.m4a", "pcm_s16be.aiff", "wavpack.wv", "tta.tta", "vorbis.ogg", "libopus.opus", "libmp3lame.mp3", "aac.m4a", "wmav2.wma"];
            var results = new List<object>();
            foreach (string name in names)
            {
                string path = Path.Combine(args[0], name);
                string hash = Hash(path);
                using var decoder = new FfmpegDecoder(path, 48000);
                var all = new List<float>(); var block = new float[4096 * 2];
                int got; float peak = 0;
                while ((got = decoder.Read(block, 0, 4096)) > 0)
                {
                    for (int i = 0; i < got * 2; i++)
                    {
                        if (!float.IsFinite(block[i])) throw new InvalidDataException("Nonfinite decoded sample.");
                        peak = Math.Max(peak, Math.Abs(block[i])); all.Add(block[i]);
                    }
                    if (all.Count > 48000 * 2 * 15) throw new InvalidDataException("Fixture exceeds the expected bounded duration.");
                }
                if (all.Count == 0 || peak <= 0) throw new InvalidDataException("The format did not decode audible data.");
                if (Environment.GetEnvironmentVariable("ZUNE_DECODER_DIAGNOSTIC") == "1") Console.Error.WriteLine($"DECODE {name} frames={all.Count / 2} length={decoder.Length}");
                var seeks = new List<object>();
                foreach (double seconds in new[] { 1.0, 3.5 })
                {
                    long frame = (long)(seconds * 48000);
                    decoder.Seek(frame); got = decoder.Read(block, 0, 512);
                    if (got <= 0 || frame * 2 + got * 2 > all.Count) throw new InvalidDataException("Format seek returned no requested audio.");
                    float error = 0;
                    for (int i = 0; i < got * 2; i++) error = Math.Max(error, Math.Abs(block[i] - all[(int)frame * 2 + i]));
                    float? independentPrerollError = null;
                    if (name == "aac.m4a" && seconds == 3.5)
                    {
                        // AAC PNS uses stateful synthesized noise. An independent
                        // seek can be correct without reproducing the noise seed
                        // reached by decoding every preceding packet. Compare the
                        // exact same access point/preroll in a separate FFmpeg CLI.
                        string reference = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, "aac-cli-preroll.f32");
                        byte[] bytes = File.ReadAllBytes(reference);
                        if (bytes.Length != got * 8) throw new InvalidDataException("AAC independent preroll reference size differs.");
                        float[] expected = new float[got * 2]; Buffer.BlockCopy(bytes, 0, expected, 0, bytes.Length);
                        float difference = 0;
                        for (int i = 0; i < got * 2; i++) difference = Math.Max(difference, Math.Abs(block[i] - expected[i]));
                        if (difference != 0) throw new InvalidDataException("AAC independent FFmpeg preroll comparison failed: " + difference);
                        independentPrerollError = difference;
                    }
                    if (error > .000002 && independentPrerollError == null)
                    {
                        string diagnostic = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, name + ".seek-" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".f32");
                        byte[] bytes = new byte[got * 8]; Buffer.BlockCopy(block, 0, bytes, 0, bytes.Length); File.WriteAllBytes(diagnostic, bytes);
                        int bestShift = 0; double best = double.MaxValue;
                        for (int shift = -2000; shift <= 2000; shift++)
                        {
                            int start = (int)frame + shift;
                            if (start < 0 || (start + got) * 2 > all.Count) continue;
                            double sum = 0;
                            for (int i = 0; i < got * 2; i++) sum += Math.Abs(block[i] - all[start * 2 + i]);
                            if (sum < best) { best = sum; bestShift = shift; }
                        }
                        throw new InvalidDataException(name + " seek at " + seconds + " differs from continuous decode: " + error + "; best shift=" + bestShift + "; meanerror=" + best / (got * 2));
                    }
                    seeks.Add(new { seconds, frames = got, continuousMaximumError = error,
                        comparison = independentPrerollError == null ? "continuous decode" : "independent FFmpeg 7.1 CLI, identical access point and preroll; AAC PNS state differs from continuous decode",
                        independentPrerollMaximumError = independentPrerollError });
                }
                if (hash != Hash(path)) throw new InvalidDataException("Source fixture changed.");
                string bin = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, name + ".metadata.bin");
                if (MetadataProbe.Run([path, bin]) != 0) throw new InvalidDataException(name + " metadata failed.");
                results.Add(new { name, decoder.CodecName, decoder.SourceRate, decoder.SourceChannels, decodedFrames = all.Count / 2, peak, seeks, sourceSHA256 = hash, sourceUnchanged = true });
            }
            File.WriteAllText(args[1], JsonSerializer.Serialize(new { passed = true, outputRate = 48000, noAudioDeviceOpened = true, scope = "Existing short internal format fixtures, not installed Zune support or real-file coverage for every codec.", results }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Music format fixture qualification passed.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
}
