using System.Text.Json;

namespace ZuneMusic;

internal static class MonoOverlapQualification
{
    static float[] Floats(string path) { byte[] bytes = File.ReadAllBytes(path); float[] result = new float[bytes.Length / 4]; Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length); return result; }
    public static int Run(string[] args)
    {
        if (args.Length != 5) return 2;
        try
        {
            float[] mono = Floats(args[2]), stereo = Floats(args[3]);
            int aFrames = mono.Length / 2, bFrames = stereo.Length / 2;
            int overlap = Math.Min(48000 * 5, Math.Min(aFrames / 2, bFrames / 2));
            int total = aFrames + bFrames - overlap;
            using var mixer = new BufferedMixer(); mixer.Load(701, args[0]); mixer.QueueAfter(701, 702, args[1]);
            mixer.Configure(true, 5); mixer.Prefill();
            float[] block = new float[1024 * 2]; int produced = 0; float error = 0;
            while (true)
            {
                mixer.Prefill(); int samples = mixer.Read(block, 0, block.Length);
                if (samples == 0) break;
                for (int sample = 0; sample < samples; sample++)
                {
                    int f = produced + sample / 2, channel = sample % 2;
                    if (f >= total) throw new InvalidDataException("Mono overlap exceeded its exact expected duration.");
                    float expected;
                    if (f < aFrames - overlap) expected = mono[f * 2 + channel];
                    else if (f < aFrames)
                    {
                        float gain = (float)((f - (aFrames - overlap)) / (double)(overlap - 1));
                        expected = mono[f * 2 + channel] * (1 - gain) + stereo[(f - (aFrames - overlap)) * 2 + channel] * gain;
                    }
                    else expected = stereo[(f - (aFrames - overlap)) * 2 + channel];
                    error = Math.Max(error, Math.Abs(block[sample] - expected));
                }
                produced += samples / 2;
            }
            if (produced != total || error != 0 || mixer.UnderrunFrames != 0) throw new InvalidDataException("Mono-to-stereo overlap differs from the exact independent unity-reference mix.");
            var end = mixer.Snapshot(produced);
            if (end.Id != 702 || !end.Ended || end.Frame != bFrames) throw new InvalidDataException("Mono overlap lost its incoming continuation or EOF identity.");
            File.WriteAllText(args[4], JsonSerializer.Serialize(new { passed = true, noAudioOutputOpened = true,
                referencePolicy = "Mono explicitly duplicated at unity in independent FFmpeg pan; stereo unchanged",
                firstFrames = aFrames, secondFrames = bFrames, overlapFrames = overlap,
                totalFrames = produced, maximumError = error, underrunFrames = mixer.UnderrunFrames,
                terminalId = end.Id, terminalFrame = end.Frame }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Mono unity overlap qualification passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
