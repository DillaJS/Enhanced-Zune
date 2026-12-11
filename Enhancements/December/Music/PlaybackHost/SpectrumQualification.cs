using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.Wave;

namespace ZuneMusic;

internal static class SpectrumQualification
{
    static void Require(bool condition, string reason) { if (!condition) throw new InvalidDataException(reason); }
    static int Peak(float[] data, int channel) { int first = channel * 256, best = 0; for (int i = 1; i < 256; i++) if (data[first + i] > data[first + best]) best = i; return best; }
    static float[] Tone(int frames, int rate, double l, double r)
    {
        float[] samples = new float[frames * 2];
        for (int i = 0; i < frames; i++) { samples[i * 2] = (float)(.5 * Math.Sin(2 * Math.PI * l * i / rate)); samples[i * 2 + 1] = (float)(.5 * Math.Sin(2 * Math.PI * r * i / rate)); }
        return samples;
    }
    public static int Run(string[] args)
    {
        if (args.Length != 1) return 2;
        try
        {
            const int rate = 48000, frames = 24000;
            var analysis = new SpectrumAnalysis(rate); float[] tone = Tone(frames, rate, 750, 6000);
            analysis.Reset(true, 11, 1, 0); analysis.Append(new float[tone.Length], 0, frames, 0, 1);
            Require(analysis.TryBuild(12000, false, out var silence) && silence.Values.All(x => x == 0), "Silence did not remain zero.");
            Require(analysis.TransformCount == 0, "Silence unexpectedly ran FFT.");
            analysis.Reset(true, 12, 2, 0); analysis.Append(tone, 0, frames, 0, 2);
            Require(analysis.TryBuild(12000, false, out var stereo), "Stereo tone produced no frame.");
            int left = Peak(stereo.Values, 0), right = Peak(stereo.Values, 1);
            Require(left == 8 && right == 64 && stereo.Values[left] > .5f && stereo.Values[right + 256] > .5f, "Stereo frequencies did not map to their actual bands/channels.");
            Require(stereo.Values.All(x => float.IsFinite(x) && x is >= 0 and <= 1), "Spectrum left its finite normalized range.");
            // Future queued audio must not affect the heard window.
            analysis.Reset(true, 13, 3, 0); float[] timed = new float[tone.Length]; Array.Copy(tone, 12000 * 2, timed, 12000 * 2, (frames - 12000) * 2);
            analysis.Append(timed, 0, frames, 0, 3);
            Require(analysis.TryBuild(10000, false, out var before) && before.Values.All(x => x == 0), "Read-ahead spectrum appeared before its audio was heard.");
            Require(analysis.TryBuild(15000, false, out var after) && after.Values.Any(x => x > .1f), "Heard mixed audio did not activate its spectrum.");
            Require(analysis.TryBuild(15000, true, out var stopped) && stopped.Values.All(x => x == 0), "Pause/EOF did not force an explicit final zero frame.");
            analysis.Reset(false, 14, 3, frames); long copied = analysis.CopiedFrames, transformed = analysis.TransformCount;
            analysis.Append(tone, 0, frames, frames, 3);
            Require(!analysis.TryBuild(frames, false, out _) && analysis.CopiedFrames == copied && analysis.TransformCount == transformed, "Disabled analysis copied samples or ran FFT.");
            analysis.Reset(true, 15, 4, 0); analysis.Append(tone, 0, frames, 0, 3);
            Require(analysis.TryBuild(12000, false, out var stale) && stale.Values.All(x => x == 0), "Old audio generation survived reset.");
            // Measure the bounded analysis work, not a laptop/full-app claim.
            analysis.Reset(true, 16, 5, 0); analysis.Append(tone, 0, frames, 0, 5);
            var process = Process.GetCurrentProcess(); TimeSpan cpu = process.TotalProcessorTime; var timer = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) analysis.TryBuild(3000 + i % 20000, false, out _);
            timer.Stop(); cpu = process.TotalProcessorTime - cpu;
            string directory = Path.GetDirectoryName(Path.GetFullPath(args[0]))!; Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "owned-spectrum-stereo.wav");
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
            {
                float[] ten = Tone(rate * 10, rate, 750, 6000); writer.WriteSamples(ten, 0, ten.Length);
            }
            string nextPath = Path.Combine(directory, "owned-spectrum-next.wav");
            using (var writer = new WaveFileWriter(nextPath, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2)))
            {
                float[] ten = Tone(rate * 10, rate, 3000, 375); writer.WriteSamples(ten, 0, ten.Length);
            }
            bool overlapFrequenciesObserved = false;
            string Hash(bool enabled, bool queued, out long transforms, out long copies)
            {
                using var mixer = new BufferedMixer(); mixer.Load(901, path); mixer.SetVolume(.4f); mixer.SetSpectrum(enabled, 99);
                if (queued) mixer.QueueAfter(901, 902, nextPath);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); float[] buffer = new float[2048]; byte[] bytes = new byte[buffer.Length * 4]; long heard = 0;
                while (true)
                {
                    mixer.Prefill(); int samples = mixer.Read(buffer, 0, buffer.Length); if (samples == 0) break;
                    Buffer.BlockCopy(buffer, 0, bytes, 0, samples * 4); hash.AppendData(bytes, 0, samples * 4); heard += samples / 2;
                    if (enabled && mixer.Spectrum!.TryBuild(Math.Max(0, heard - 4800), false, out var f) && queued && f.RenderedFrame > rate * 7.45 && f.RenderedFrame < rate * 7.55)
                        overlapFrequenciesObserved |= f.Values[8] > .3f && f.Values[32] > .3f && f.Values[256 + 64] > .3f && f.Values[256 + 4] > .3f;
                }
                transforms = mixer.Spectrum?.TransformCount ?? 0; copies = mixer.Spectrum?.CopiedFrames ?? 0;
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            string off = Hash(false, false, out long offTransforms, out long offCopies), on = Hash(true, false, out long onTransforms, out long onCopies);
            Require(off == on && offTransforms == 0 && offCopies == 0 && onTransforms > 0, "Optional analysis changed output audio bytes or processed disabled audio.");
            string overlapOff = Hash(false, true, out _, out _), overlapOn = Hash(true, true, out _, out _);
            Require(overlapOff == overlapOn && overlapFrequenciesObserved, "Analysis altered crossfade audio bytes or failed to reflect both actual mixed sources.");
            File.WriteAllText(args[0], JsonSerializer.Serialize(new { passed = true, noAudioOutputOpened = true,
                leftToneHz = 750, rightToneHz = 6000, leftPeakBand = left, rightPeakBand = right,
                silenceZero = true, heardClockNotReadAhead = true, pauseAndEofZero = true,
                disabledNoCopiesOrTransforms = true, staleGenerationRejected = true,
                ringCapacityFrames = analysis.CapacityFrames, fftWindowFrames = SpectrumAnalysis.WindowFrames,
                benchmarkFrames = 1000, benchmarkCpuSeconds = cpu.TotalSeconds, benchmarkWallSeconds = timer.Elapsed.TotalSeconds,
                audioDisabledSHA256 = off, audioEnabledSHA256 = on, offTransforms, offCopies, onTransforms, onCopies,
                overlapDisabledSHA256 = overlapOff, overlapEnabledSHA256 = overlapOn, overlapFrequenciesObserved,
                calibration = "2048-point Hann FFT, max magnitude of four adjacent bins per linear band, -72..0 dB mapped 0..1, 10ms attack/120ms release. Actual PCM; not claimed byte-identical to the private native spectrum manager." }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Spectrum silence/tone/timing/lifecycle/audio-byte qualification passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
