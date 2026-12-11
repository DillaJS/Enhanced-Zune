using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZuneMusic;

// Bounded private-file audit mode. Every comparison uses an independently
// decoded continuous reference; differences remain explicit, never tolerated away.
internal static class RealFileAudit
{
    static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    public static int Run(string[] args)
    {
        if (args.Length != 3) return 2;
        string input = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[2]);
        try
        {
            string before = Hash(input);
            var process = Process.GetCurrentProcess(); var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            using var decoder = new FfmpegDecoder(input, 48000);
            double openSeconds = timer.Elapsed.TotalSeconds, openCpu = (process.TotalProcessorTime - cpu).TotalSeconds;
            long advertised = decoder.Length;
            using var reference = File.OpenRead(args[1]);
            long referenceFrames = reference.Length / 8;
            float[] actual = new float[8192 * 2], expected = new float[actual.Length];
            float[] first = new float[64], last = new float[64];
            byte[] bytes = new byte[actual.Length * 4], nativeBytes = new byte[actual.Length * 4];
            using var nativeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long frames = 0, nonfinite = 0; float maximumError = 0, peak = 0; bool lengthMismatch = false;
            int got;
            while ((got = decoder.Read(actual, 0, actual.Length / 2)) > 0)
            {
                int needed = got * 8, read = 0;
                while (read < needed) { int count = reference.Read(bytes, read, needed - read); if (count == 0) break; read += count; }
                if (read != needed) lengthMismatch = true;
                Buffer.BlockCopy(bytes, 0, expected, 0, read);
                Buffer.BlockCopy(actual, 0, nativeBytes, 0, needed); nativeHash.AppendData(nativeBytes, 0, needed);
                if (frames == 0) Array.Copy(actual, first, Math.Min(first.Length, got * 2));
                Array.Copy(actual, got * 2 - Math.Min(last.Length, got * 2), last, 0, Math.Min(last.Length, got * 2));
                for (int i = 0; i < got * 2; i++)
                {
                    if (!float.IsFinite(actual[i])) nonfinite++;
                    peak = Math.Max(peak, Math.Abs(actual[i]));
                    if (i < read / 4) maximumError = Math.Max(maximumError, Math.Abs(actual[i] - expected[i]));
                }
                frames += got;
            }
            if (frames != referenceFrames) lengthMismatch = true;
            string pcmSHA256 = Convert.ToHexString(nativeHash.GetHashAndReset());
            int ignored = decoder.IgnoredTrailingTagPackets;
            double completeSeconds = timer.Elapsed.TotalSeconds, completeCpu = (process.TotalProcessorTime - cpu).TotalSeconds;
            var seeks = new List<object>();
            long[] targets = [0, Math.Min(48000, Math.Max(0, frames - 512)), Math.Min(48000 * 60, frames / 2), frames * 3 / 4, Math.Max(0, frames - 4800)];
            bool seekExact = true;
            foreach (long target in targets.Distinct())
            {
                timer.Restart(); decoder.Seek(target); got = decoder.Read(actual, 0, 512);
                double seconds = timer.Elapsed.TotalSeconds;
                reference.Position = target * 8; int needed = got * 8, read = 0;
                while (read < needed) { int count = reference.Read(bytes, read, needed - read); if (count == 0) break; read += count; }
                Buffer.BlockCopy(bytes, 0, expected, 0, read);
                float error = 0;
                for (int i = 0; i < Math.Min(got * 2, read / 4); i++) error = Math.Max(error, Math.Abs(actual[i] - expected[i]));
                bool exact = got > 0 && read == needed && error == 0;
                seekExact &= exact;
                string? diagnostic = null;
                if (!exact)
                {
                    diagnostic = output + ".seek-" + target + ".f32";
                    Buffer.BlockCopy(actual, 0, nativeBytes, 0, needed); File.WriteAllBytes(diagnostic, nativeBytes.AsSpan(0, needed).ToArray());
                }
                seeks.Add(new { frame = target, seconds = target / 48000.0, frames = got, continuousExact = exact, maximumError = error, elapsedSeconds = seconds, diagnostic });
            }
            bool unchanged = Hash(input) == before;
            File.WriteAllText(output, JsonSerializer.Serialize(new { completed = true, noAudioOutputOpened = true, input,
                sourceSHA256 = before, sourceUnchanged = unchanged, decoder.CodecName, decoder.SourceRate, decoder.SourceChannels,
                outputRate = 48000, advertisedFrames = advertised, decodedFrames = frames, referenceFrames,
                referenceSHA256 = Hash(args[1]), pcmSHA256, fullMaximumError = maximumError, fullLengthMismatch = lengthMismatch,
                firstStereoSamples = first, lastStereoSamples = last, peak, nonfiniteSamples = nonfinite,
                ignoredVerifiedTrailingTagPackets = ignored, openSeconds, openCpuSeconds = openCpu,
                completeSeconds, completeCpuSeconds = completeCpu, seekContinuousExact = seekExact, seeks }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(output, JsonSerializer.Serialize(new { completed = false, noAudioOutputOpened = true, input,
                error = error.Message, detail = error.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
    }
}
