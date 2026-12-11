using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZuneMusic;

internal static class ReaderRegression
{
    static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }
    public static int Run(string[] args)
    {
        if (args.Length != 3) return 2;
        try
        {
            string input = Path.GetFullPath(args[0]), reference = Path.GetFullPath(args[1]);
            string before = Hash(input); long sourceBytes = new FileInfo(input).Length;
            using var golden = File.OpenRead(reference);
            using var decoder = new FfmpegDecoder(input, 48000);
            long advertised = decoder.Length;
            float[] data = new float[8192 * 2], expected = new float[data.Length]; byte[] bytes = new byte[data.Length * 4];
            long frames = 0; float maximumError = 0, peak = 0; int got;
            var timer = Stopwatch.StartNew();
            while ((got = decoder.Read(data, 0, data.Length / 2)) > 0)
            {
                golden.ReadExactly(bytes.AsSpan(0, got * 8)); Buffer.BlockCopy(bytes, 0, expected, 0, got * 8);
                for (int i = 0; i < got * 2; i++) { maximumError = Math.Max(maximumError, Math.Abs(data[i] - expected[i])); peak = Math.Max(peak, Math.Abs(data[i])); }
                frames += got;
            }
            timer.Stop();
            if (golden.Position != golden.Length || frames != advertised || maximumError != 0) throw new InvalidDataException("Recovered file does not reproduce the independent complete PCM exactly.");
            int skipped = decoder.IgnoredTrailingTagPackets;
            var seeks = new List<object>();
            foreach (double seconds in new[] { 0.0, 1.0, 60.0, 220.0, 230.5 })
            {
                long frame = (long)Math.Round(seconds * 48000); var seekTimer = Stopwatch.StartNew();
                decoder.Seek(frame); got = decoder.Read(data, 0, 512); seekTimer.Stop();
                golden.Position = frame * 8; golden.ReadExactly(bytes.AsSpan(0, got * 8)); Buffer.BlockCopy(bytes, 0, expected, 0, got * 8);
                float error = 0; for (int i = 0; i < got * 2; i++) error = Math.Max(error, Math.Abs(data[i] - expected[i]));
                if (error != 0) throw new InvalidDataException("Recovered file seek changed continuous PCM.");
                seeks.Add(new { seconds, frames = got, maximumError = error, elapsedSeconds = seekTimer.Elapsed.TotalSeconds });
            }
            if (Hash(input) != before) throw new InvalidDataException("Original media changed.");
            File.WriteAllText(args[2], JsonSerializer.Serialize(new { passed = true, noAudioDeviceOpened = true,
                input, sourceBytes, sourceSHA256 = before, sourceUnchanged = true,
                reference, referenceSHA256 = Hash(reference), outputRate = 48000, decoder.CodecName,
                decodedFrames = frames, seconds = frames / 48000.0, maximumError, peak,
                ignoredVerifiedTrailingMetadataPackets = skipped, elapsedSeconds = timer.Elapsed.TotalSeconds, seeks }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Actual-file reader regression passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
