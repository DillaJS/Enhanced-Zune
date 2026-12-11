using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.Wave;

namespace ZuneMusic;

internal static class GainQualification
{
    const int Rate = 48000;
    static void Require(bool value, string message) { if (!value) throw new InvalidDataException(message); }
    static string Hash(float[] data) => Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan())));
    static float[] Render(float[] input, float gain, int block, out MusicGain stage)
    {
        stage = new(Rate); float[] result = (float[])input.Clone();
        for (int start = 0; start < input.Length / 2; start += block)
        {
            int count = Math.Min(block, input.Length / 2 - start);
            int future = Math.Min(stage.LookAhead, input.Length / 2 - start - count);
            Array.Copy(input, (start + count) * 2, stage.Future, 0, future * 2);
            if (stage.Prepare(gain)) stage.Apply(result, start * 2, count, future);
            else if (gain != 1) for (int i = start * 2; i < (start + count) * 2; i++) result[i] *= gain;
        }
        return result;
    }
    static float[] Tone(int frames, double hz, float amplitude, float right = .5f)
    {
        float[] data = new float[frames * 2];
        for (int i = 0; i < frames; i++) { data[i * 2] = (float)(amplitude * Math.Cos(2 * Math.PI * hz * i / Rate)); data[i * 2 + 1] = data[i * 2] * right; }
        return data;
    }
    static double Distortion(float[] data, double hz)
    {
        int start = Rate / 2, end = data.Length / 2; double sine = 0, cosine = 0;
        for (int i = start; i < end; i++) { double phase = 2 * Math.PI * hz * i / Rate; sine += data[i * 2] * Math.Sin(phase); cosine += data[i * 2] * Math.Cos(phase); }
        sine *= 2.0 / (end - start); cosine *= 2.0 / (end - start); double error = 0, energy = 0;
        for (int i = start; i < end; i++) { double phase = 2 * Math.PI * hz * i / Rate; double expected = sine * Math.Sin(phase) + cosine * Math.Cos(phase); error += Math.Pow(data[i * 2] - expected, 2); energy += expected * expected; }
        return Math.Sqrt(error / energy);
    }
    static void Wave(string path, float[] data) { using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2)); writer.WriteSamples(data, 0, data.Length); }
    static (float[] Data, int LastId, long Frames) Mixed(string a, string b, float gain, bool spectrum)
    {
        using var mixer = new BufferedMixer(Rate); mixer.Load(71, a); mixer.Configure(true, .5); mixer.QueueAfter(71, 72, b); mixer.SetVolume(gain);
        if (spectrum) mixer.SetSpectrum(true, 1);
        var samples = new List<float>(); float[] block = new float[1022]; long frames = 0;
        while (true) { mixer.Prefill(); int read = mixer.Read(block, 0, block.Length); if (read == 0) break; samples.AddRange(block.AsSpan(0, read).ToArray()); frames += read / 2; }
        return (samples.ToArray(), mixer.Snapshot(frames).Id, frames);
    }
    public static int Run(string[] args)
    {
        if (args.Length != 1) return 2;
        try
        {
            string output = Path.GetFullPath(args[0]), folder = Path.GetDirectoryName(output)!; Directory.CreateDirectory(folder);
            float[] overs = Tone(Rate, 440, 1.3510321f), quiet = Tone(Rate, 440, .125f);
            float[] unity = Render(overs, 1, 511, out var bypass), half = Render(overs, .5f, 511, out _);
            Require(Hash(unity) == Hash(overs) && unity.Max() > 1, "Unity changed accepted float overshoots.");
            Require(half.Where((x, i) => x != overs[i] * .5f).Any() == false && bypass.ProtectedFrames == 0, "Normal gain did not bypass peak processing exactly.");
            float[] doubled = Render(quiet, 2, 511, out var quietGain);
            Require(doubled.Where((x, i) => x != quiet[i] * 2).Any() == false && quietGain.MinimumReduction == 1, "Quiet boost is not exact linear amplification.");
            var tones = new List<object>();
            foreach (double hz in new[] { 20.0, 440.0, 6000.0 })
            {
                float[] source = Tone(Rate * 2, hz, 1.3510321f), boosted = Render(source, 2, 511, out var gain);
                float peak = boosted.Max(x => Math.Abs(x)); double distortion = Distortion(boosted, hz);
                float stereoError = boosted.Where((x, i) => (i & 1) == 1).Select((x, i) => Math.Abs(x - boosted[i * 2] * .5f)).Max();
                Require(peak <= MusicGain.Ceiling + .000001f && stereoError < .0000002f, "Boost overran the sample ceiling or changed stereo balance.");
                Require(distortion < .001, "Steady amplified sine acquired material waveform distortion.");
                tones.Add(new { hz, peak, residualToFundamentalRms = distortion, stereoError, gain.MinimumReduction, gain.SafetyFrames });
            }
            float[] whole = Render(overs, 2, Rate, out _), split = Render(overs, 2, 127, out _);
            Require(Hash(whole) == Hash(split), "Gain depends on render buffer partitioning with complete future PCM.");
            float[] transient = Enumerable.Repeat(.125f, 4000).ToArray(); transient[2000] = 1.351f; transient[2001] = .6755f;
            float[] protectedTransient = Render(transient, 2, 127, out _);
            Require(protectedTransient.Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f && protectedTransient[1600] < .25f &&
                Array.IndexOf(protectedTransient, protectedTransient.Max()) == 2000, "Look-ahead did not anticipate the transient or shifted its time.");
            var shortage = new MusicGain(Rate); float[] shortQuiet = Enumerable.Repeat(.125f, 254).ToArray(); shortage.Prepare(2); shortage.Apply(shortQuiet, 0, 127, 0);
            float[] sudden = Enumerable.Repeat(.125f, 254).ToArray(); sudden[0] = 1.351f; sudden[1] = .6755f; shortage.Prepare(2); shortage.Apply(sudden, 0, 127, 0);
            Require(shortage.SafetyFrames > 0 && sudden.Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f, "A short future buffer failed graceful instantaneous peak safety.");
            foreach (int sampleRate in new[] { 22050, 44100, 96000, 192000 })
            {
                var scaled = new MusicGain(sampleRate); float[] input = Tone(4096, 440, 1.351f); scaled.Prepare(2); scaled.Apply(input, 0, 4096, 0);
                Require(input.Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f, "Gain ceiling failed at another output rate.");
            }
            var transition = new MusicGain(Rate); float[] normal = Enumerable.Repeat(.125f, 256 * 2).ToArray();
            Require(!transition.Prepare(1), "Ordinary gain unexpectedly entered DSP.");
            float[] ramp = Enumerable.Repeat(.125f, Rate / 10 * 2).ToArray(); Array.Fill(transition.Future, .125f);
            Require(transition.Prepare(2), "Boost ramp not entered."); transition.Apply(ramp, 0, ramp.Length / 2, transition.LookAhead);
            float step = 0; for (int i = 2; i < ramp.Length; i += 2) step = Math.Max(step, Math.Abs(ramp[i] - ramp[i - 2]));
            Require(step <= .125f / (Rate * .01f) + .000001f && ramp[^2] == .25f, "Boost gain change is not smooth and settled.");
            float[] down = Enumerable.Repeat(.125f, Rate / 10 * 2).ToArray(); transition.Prepare(1); transition.Apply(down, 0, down.Length / 2, transition.LookAhead);
            Require(down[^2] == .125f && !transition.Prepare(1), "Return to normal did not settle into exact bypass.");
            Require(!transition.Prepare(0), "Mute did not return immediately to scalar zero.");
            // Limited exit also settles; history disappears after seek/reset.
            var limited = new MusicGain(Rate); float[] loud = Tone(Rate / 10, 20, 1.351f); limited.Prepare(2); limited.Apply(loud, 0, loud.Length / 2, 0);
            float[] exit = Tone(Rate / 10, 20, .25f); limited.Prepare(1); limited.Apply(exit, 0, exit.Length / 2, 0);
            Require(!limited.Prepare(1), "Limited exit retained always-on DSP below normal gain."); limited.Reset(); Require(!limited.Prepare(1), "Seek/reset retained limiter state.");
            string a = Path.Combine(folder, "owned-gain-a.wav"), b = Path.Combine(folder, "owned-gain-b.wav"); Wave(a, Tone(Rate * 2, 20, .6f)); Wave(b, Tone(Rate * 2, 880, .6f));
            var mixed = Mixed(a, b, 2, false); var visual = Mixed(a, b, 2, true); var ordinary = Mixed(a, b, 1, false);
            Require(mixed.Frames == Rate * 3.5 && mixed.Frames == ordinary.Frames && mixed.LastId == 72, "Gain changed EOF length or crossfade identity.");
            Require(mixed.Data[0] != 0 && Hash(mixed.Data) == Hash(visual.Data), "Gain added output latency or spectrum changed protected audio.");
            Require(mixed.Data.Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f, "Mixed look-ahead allowed overload.");
            using (var seeking = new BufferedMixer(Rate))
            using (var fresh = new BufferedMixer(Rate))
            {
                foreach (var mixer in new[] { seeking, fresh }) { mixer.Load(81, a); mixer.SetVolume(2); }
                float[] first = new float[10000], second = new float[10000]; seeking.Prefill(); seeking.Read(first, 0, first.Length);
                seeking.Seek(81, .5); fresh.Seek(81, .5); seeking.Prefill(); fresh.Prefill(); int left = seeking.Read(first, 0, first.Length), right = fresh.Read(second, 0, second.Length);
                Require(left == right && Hash(first) == Hash(second), "Seek/reset leaked old samples or gain history.");
            }
            var benchmark = new MusicGain(Rate); float[] bench = Tone(1024, 440, .75f); Array.Fill(benchmark.Future, .75f); benchmark.Prepare(2); benchmark.Apply(bench, 0, 1024, benchmark.LookAhead);
            var process = Process.GetCurrentProcess(); var cpu = process.TotalProcessorTime; var timer = new Stopwatch(); long allocated = GC.GetAllocatedBytesForCurrentThread(); timer.Start();
            for (int i = 0; i < 2000; i++) { Array.Fill(bench, .75f); benchmark.Prepare(2); benchmark.Apply(bench, 0, 1024, benchmark.LookAhead); }
            timer.Stop(); allocated = GC.GetAllocatedBytesForCurrentThread() - allocated; cpu = process.TotalProcessorTime - cpu;
            Require(allocated == 0, "Gain processing allocated per output block.");
            File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, noAudioEndpoint = true, sampleRate = Rate, lookAheadFrames = benchmark.LookAhead,
                addedOutputDelayFrames = 0, emittedTailFrames = 0, normalUnitySHA256 = Hash(unity), originalUnitySHA256 = Hash(overs), normalHalfExact = true,
                quietDoubleExact = true, tones, blockPartitionExact = true, transientAnticipatedWithoutDelay = true, missingFuturePeakSafety = true,
                additionalOutputRates = new[] { 22050, 44100, 96000, 192000 }, transitionMaximumStep = step, exactBypassAfterBoost = true, immediateMute = true,
                mixedFrames = mixed.Frames, mixedPeak = mixed.Data.Max(x => Math.Abs(x)), mixedSHA256 = Hash(mixed.Data), spectrumEnabledSHA256 = Hash(visual.Data),
                overlapIdentityAndLengthPreserved = true, seekStateReset = true, benchmarkAudioSeconds = 2000 * 1024.0 / Rate, benchmarkCpuSeconds = cpu.TotalSeconds,
                benchmarkWallSeconds = timer.Elapsed.TotalSeconds, benchmarkAllocationBytes = allocated,
                scope = "Sample-peak protection only during boost; not a true-peak/inter-sample or laptop/full-app performance guarantee." }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Gain waveform, bypass, stereo, mixed look-ahead, EOF, seek and bounded-work checks passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
