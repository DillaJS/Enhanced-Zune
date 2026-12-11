using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.Wave;

namespace ZuneMusic;

// An explicit offline mode: no audio endpoint, installed app, preferences,
// Collection, network, or media writes. It exercises the shipping decoder/mixer.
internal static class Qualification
{
    static void Require(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    static string Hash(string path) { using var s = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(s)); }
    static float[] Floats(string path)
    {
        byte[] bytes = File.ReadAllBytes(path); float[] samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length); return samples;
    }
    static object Decode(string path, float[] reference)
    {
        using var decoder = new FfmpegDecoder(path, 44100);
        string sourceHash = Hash(path); long advertised = decoder.Length;
        float[] data = new float[8192 * 2];
        int samples = 0, mismatches = 0; float peak = 0, maximumError = 0;
        var process = Process.GetCurrentProcess(); TimeSpan before = process.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        int got;
        while ((got = decoder.Read(data, 0, 8192)) > 0)
        {
            for (int i = 0; i < got * 2; i++)
            {
                peak = Math.Max(peak, Math.Abs(data[i]));
                float error = samples + i < reference.Length ? Math.Abs(data[i] - reference[samples + i]) : float.PositiveInfinity;
                maximumError = Math.Max(error, maximumError); if (error != 0) mismatches++;
            }
            samples += got * 2;
        }
        elapsed.Stop(); TimeSpan cpu = process.TotalProcessorTime - before;
        Require(samples == reference.Length, "Native decoded frame count differs from the independent saved reference.");
        // Different FFmpeg SIMD builds may differ at the least significant float
        // bits for lossy decoding; FLAC integer-to-float should be bit-exact.
        Require(maximumError < 0.000002, "Native decoded samples differ materially from the independent reference.");
        var seeks = new List<object>();
        foreach (double seconds in new[] { 0.0, 1.0, 60.0, 190.125 })
        {
            long frame = (long)Math.Round(seconds * 44100);
            decoder.Seek(frame); int frames = decoder.Read(data, 0, 512); float error = 0;
            for (int i = 0; i < frames * 2; i++) error = Math.Max(error, Math.Abs(data[i] - reference[frame * 2 + i]));
            Require(error < .000002, "Seek output does not match continuous decode.");
            seeks.Add(new { seconds, frames, maximumError = error });
        }
        Require(Hash(path) == sourceHash, "A user audio file changed.");
        return new { path, sourceSha256 = sourceHash, decoder.CodecName, decoder.SourceRate, decoder.SourceChannels,
            advertisedFrames = advertised, decodedFrames = samples / 2, referenceFrames = reference.Length / 2,
            exactSamples = mismatches == 0, mismatches, maximumError, peak,
            cpuSeconds = cpu.TotalSeconds, elapsedSeconds = elapsed.Elapsed.TotalSeconds, seeks };
    }

    static object Mix(string aPath, string bPath, float[] first, float[] second)
    {
        const int rate = 44100, overlap = rate * 5, duration = rate * 55;
        int firstStart = first.Length / 2 - rate * 30;
        using var mixer = new BufferedMixer(rate);
        mixer.Load(1001, aPath); mixer.QueueAfter(1001, 1002, bPath);
        mixer.Configure(true, 5); mixer.Seek(1001, firstStart / (double)rate);
        float[] result = new float[duration * 2], data = new float[512 * 2];
        int produced = 0; float maxError = 0, peak = 0;
        var timer = Stopwatch.StartNew();
        int maxBuffered = 0;
        while (produced < duration)
        {
            mixer.Prefill(); maxBuffered = Math.Max(maxBuffered, mixer.BufferedFrames);
            int count = Math.Min(512, duration - produced);
            int samples = mixer.Read(data, 0, count * 2);
            Require(samples > 0, "Mixer ended before the requested overlap fixture.");
            Array.Copy(data, 0, result, produced * 2, samples);
            produced += samples / 2;
            if (produced > rate * 30 + 1000)
            {
                var heard = mixer.Snapshot(produced - 1000);
                Require(heard.Id == 1002, "Heard clock did not switch to incoming ID at its actual transition.");
                Require(heard.Frame == produced - 1000 - rate * 25, "Incoming introduction restarted or heard clock used decoder read-ahead.");
            }
        }
        for (int f = 0; f < duration; f++)
        {
            float gain = f < rate * 25 ? 0 : f < rate * 30 ? (float)((double)(f - rate * 25) / (overlap - 1)) : 1;
            for (int channel = 0; channel < 2; channel++)
            {
                float expected = f < rate * 25 ? first[(firstStart + f) * 2 + channel]
                    : f < rate * 30 ? first[(firstStart + f) * 2 + channel] * (1 - gain) + second[(f - rate * 25) * 2 + channel] * gain
                    : second[(f - rate * 25) * 2 + channel];
                float actual = result[f * 2 + channel];
                maxError = Math.Max(maxError, Math.Abs(actual - expected)); peak = Math.Max(peak, Math.Abs(actual));
            }
        }
        Require(maxError < .000002, "Crossfade does not match the accepted linear curve and continued incoming track.");
        Require(peak > 1, "Float headroom was clipped before final output.");
        Require(mixer.UnderrunFrames == 0, "Offline paced mixer experienced an underrun.");
        Require(maxBuffered <= mixer.MaximumBufferedFrames, "Decoded buffer exceeded its configured bound.");
        var queuedAhead = mixer.Snapshot(produced - rate / 10);
        Require(queuedAhead.Frame == rate * 30 - rate / 10, "Device latency was not removed from reported track position.");
        // A paused seek is executed without constructing any output object.
        mixer.Seek(1002, 60.0); var afterSeek = mixer.Snapshot(0);
        Require(afterSeek.Id == 1002 && afterSeek.Frame == rate * 60, "Seek did not flush the old timeline.");
        mixer.Read(data, 0, data.Length); float seekError = 0;
        for (int i = 0; i < data.Length; i++) seekError = Math.Max(seekError, Math.Abs(data[i] - second[rate * 60 * 2 + i]));
        Require(seekError < .000002, "Queued track seek did not return the requested audio.");
        // Render to actual EOF. The identity remains stable instead of -1.
        mixer.Seek(1002, 200.0); long rendered = 0;
        while (true)
        {
            mixer.Prefill(); int read = mixer.Read(data, 0, data.Length);
            if (read == 0) break; rendered += read / 2;
        }
        var end = mixer.Snapshot(rendered);
        Require(end.Id == 1002 && end.Ended, "EOF lost its stable track identity or ended status.");
        return new { outputRate = rate, crossfadeSeconds = 5, renderedFixtureSeconds = 55,
            maximumError = maxError, peak, seekError, maxBufferedFrames = maxBuffered,
            bufferLimitFrames = mixer.MaximumBufferedFrames, underrunFrames = mixer.UnderrunFrames,
            incomingContinuesAtFiveSeconds = true, heardClockAccountsForDeviceLatency = true,
            eofStableId = end.Id, eofPositionSeconds = end.Frame / (double)rate,
            elapsedSeconds = timer.Elapsed.TotalSeconds };
    }

    static object ResampledSeek(string path)
    {
        using var decoder = new FfmpegDecoder(path, 48000);
        long length = decoder.Length;
        float[] full = new float[checked((int)length * 2)], data = new float[2048];
        int offset = 0, got;
        while ((got = decoder.Read(data, 0, data.Length / 2)) > 0)
        {
            Require(offset + got * 2 <= full.Length, "Tail-derived resampled length underreported the real EOF.");
            Array.Copy(data, 0, full, offset, got * 2); offset += got * 2;
        }
        Require(offset == full.Length, "Tail-derived resampled length differs from full decode.");
        var seeks = new List<object>();
        foreach (double seconds in new[] { 1.0, 60.0, 190.125, 200.123 })
        {
            long frame = (long)Math.Round(seconds * 48000);
            var timer = Stopwatch.StartNew(); decoder.Seek(frame); got = decoder.Read(data, 0, data.Length / 2); timer.Stop();
            float maximumError = 0;
            for (int i = 0; i < got * 2; i++) maximumError = Math.Max(maximumError, Math.Abs(data[i] - full[frame * 2 + i]));
            Require(maximumError < .000002, "Fast seek changed continuous resampler phase/output.");
            seeks.Add(new { seconds, frames = got, maximumError, elapsedSeconds = timer.Elapsed.TotalSeconds });
        }
        return new { path, outputRate = 48000, length, decodedFrames = offset / 2, seeks };
    }

    static object Scan(string directory)
    {
        const int rate = 48000, count = rate * 2;
        string path = Path.Combine(directory, "owned-scan-tone.wav");
        float[] tone = new float[rate * 20 * 2];
        for (int f = 0; f < tone.Length / 2; f++) tone[f * 2] = tone[f * 2 + 1] = (float)(.25 * Math.Sin(2 * Math.PI * 440 * f / rate));
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 2))) writer.WriteSamples(tone, 0, tone.Length);
        using var mixer = new BufferedMixer(rate); mixer.Load(801, path);
        var results = new List<object>();
        foreach (int speed in new[] { 5, -5 })
        {
            double start = speed > 0 ? 3 : 17;
            mixer.SetRate(speed, 801, start);
            float[] rendered = new float[count * 2], data = new float[1024 * 2]; int written = 0;
            var process = Process.GetCurrentProcess(); TimeSpan cpu = process.TotalProcessorTime; var timer = Stopwatch.StartNew();
            while (written < count)
            {
                mixer.Prefill(); int frames = Math.Min(1024, count - written);
                int samples = mixer.Read(data, 0, frames * 2); Require(samples > 0, "Scan ended unexpectedly.");
                Array.Copy(data, 0, rendered, written * 2, samples); written += samples / 2;
            }
            timer.Stop(); cpu = process.TotalProcessorTime - cpu;
            var state = mixer.Snapshot(written);
            Require(state.Id == 801 && state.Frame == (long)(start * rate) + written * speed, "Scan clock did not advance exactly at requested speed/direction.");
            int crossings = 0, from = rate / 4, to = count - rate / 4;
            for (int f = from + 1; f < to; f++) if (rendered[(f - 1) * 2] <= 0 && rendered[f * 2] > 0) crossings++;
            double frequency = crossings * rate / (double)(to - from);
            Require(Math.Abs(frequency - 440) < 8, "Held scan changed the tone's pitch instead of preserving it.");
            mixer.SetRate(1, state.Id, state.Frame / (double)rate); mixer.Read(data, 0, data.Length);
            float error = 0; for (int i = 0; i < data.Length; i++) error = Math.Max(error, Math.Abs(data[i] - tone[state.Frame * 2 + i]));
            Require(error == 0, "Releasing scan did not resume the exact ordinary PCM at the heard position.");
            results.Add(new { requestedRate = speed, sourcePositionStart = start, sourcePositionEnd = state.Frame / (double)rate,
                outputSeconds = 2, toneFrequencyHz = frequency, normalResumeMaximumError = error,
                cpuSeconds = cpu.TotalSeconds, elapsedSeconds = timer.Elapsed.TotalSeconds });
        }
        Require(mixer.UnderrunFrames == 0, "Offline scan unexpectedly underruns.");
        return new { processor = "SoundTouch.Net 2.3.2, full search defaults; bypassed entirely for normal playback",
            noAudioOutputOpened = true, sourceToneHz = 440, results, underrunFrames = mixer.UnderrunFrames };
    }

    static object QueuePromotionRace(string aPath, string bPath, float[] first, float[] second)
    {
        const int rate = 44100, tail = 2205, submitted = 4410, heard = 882;
        int start = first.Length / 2 - tail;
        var cases = new List<object>();
        foreach (bool configureOnly in new[] { false, true })
        {
            using var mixer = new BufferedMixer(rate); mixer.Load(901, aPath);
            mixer.Configure(configureOnly, 5); mixer.QueueAfter(901, 902, bPath);
            mixer.Seek(901, start / (double)rate);
            float[] block = new float[submitted * 2]; mixer.Read(block, 0, block.Length); mixer.Prefill();
            Require(mixer.DecodeHeadId == 902, "Promotion race fixture did not advance the actual decode head.");
            Require(mixer.Snapshot(submitted).Id == 902 && mixer.Snapshot(heard).Id == 901,
                "Promotion fixture did not separate the submitted and heard track identities.");
            int stopped = 0;
            TrackState Stop() { stopped++; return mixer.Snapshot(heard); }
            bool reset = configureOnly ? mixer.Configure(false, 5, Stop, () => mixer.Snapshot(heard))
                : mixer.QueueAfter(901, -1, null, Stop);
            Require(reset && stopped == 1, "A promoted speculative decoder was not replanned from the heard clock exactly once.");
            var restored = mixer.Snapshot(0);
            Require(restored.Id == 901 && restored.Frame == start + heard, "Replanning did not restore the actual heard outgoing track.");
            int remaining = tail - heard, wanted = configureOnly ? remaining + 512 : remaining;
            float[] rendered = new float[wanted * 2]; int written = 0;
            while (written < wanted)
            {
                mixer.Prefill(); int got = mixer.Read(block, 0, Math.Min(block.Length, (wanted - written) * 2));
                Require(got > 0, "Replanned source ended too early.");
                Array.Copy(block, 0, rendered, written * 2, got); written += got / 2;
            }
            float maximumError = 0;
            for (int i = 0; i < rendered.Length; i++)
            {
                float expected = i < remaining * 2 ? first[(start + heard) * 2 + i] : second[i - remaining * 2];
                maximumError = Math.Max(maximumError, Math.Abs(rendered[i] - expected));
            }
            Require(maximumError == 0, "Queue cancellation/configuration did not reconstruct the exact heard PCM or restart the unplayed successor correctly.");
            if (!configureOnly)
            {
                mixer.Prefill(); Require(mixer.Read(block, 0, block.Length) == 0, "Canceled speculative successor still played.");
                var end = mixer.Snapshot(written); Require(end.Id == 901 && end.Ended, "Cancellation did not finish the heard outgoing track with a stable ID.");
            }
            cases.Add(new { operation = configureOnly ? "disable crossfade after worker promotion" : "cancel queued successor after worker promotion",
                decodeHeadBefore = 902, submittedIdBefore = 902, heardIdBefore = 901, stopped, maximumError, canceledSuccessorAbsent = !configureOnly });
        }
        // Once B is genuinely heard, a late A cancellation must not rewind B's
        // already heard introduction. This is a different side of the race.
        using (var mixer = new BufferedMixer(rate))
        {
            mixer.Load(901, aPath); mixer.QueueAfter(901, 902, bPath); mixer.Seek(901, start / (double)rate);
            float[] data = new float[submitted * 2]; mixer.Read(data, 0, data.Length); mixer.Prefill();
            const int afterTransition = 3308;
            var actual = mixer.Snapshot(afterTransition); Require(actual.Id == 902, "Heard incoming fixture did not transition.");
            mixer.QueueAfter(901, -1, null, () => mixer.Snapshot(afterTransition));
            Require(mixer.Snapshot(0).Id == 902 && mixer.Snapshot(0).Frame == actual.Frame, "A late queue cancellation restarted the already heard incoming track.");
            mixer.Read(data, 0, 1024); float error = 0;
            for (int i = 0; i < 1024; i++) error = Math.Max(error, Math.Abs(data[i] - second[actual.Frame * 2 + i]));
            Require(error == 0, "Already heard incoming PCM was not preserved.");
            cases.Add(new { operation = "cancel old queue after incoming is heard", heardIdBefore = 902, alreadyHeardIncomingFrame = actual.Frame, maximumError = error });
        }
        using (var mixer = new BufferedMixer(rate))
        {
            mixer.Load(901, aPath); int stopped = 0;
            TrackState Stop() { stopped++; return mixer.Snapshot(0); }
            Require(!mixer.QueueAfter(901, 902, bPath, Stop), "Ordinary early queue unexpectedly flushed output.");
            Require(!mixer.QueueAfter(901, 902, bPath, Stop), "Duplicate queue unexpectedly flushed output.");
            Require(!mixer.QueueAfter(901, -1, null, Stop) && stopped == 0, "Ordinary early cancellation unexpectedly flushed output.");
            cases.Add(new { operation = "ordinary early/duplicate/cancel queue", stopped });
        }
        return new { passed = true, rate, driverSubmittedFrames = submitted, driverRenderedFrames = heard, cases };
    }

    public static int Run(string[] args)
    {
        if (args.Length != 4) { Console.Error.WriteLine("--self-test <Ayla.flac> <Novacaine.mp3> <reference-float-directory> <result.json>"); return 2; }
        try
        {
            float[] first = Floats(Path.Combine(args[2], "Ayla-native-44100-stereo.f32"));
            float[] second = Floats(Path.Combine(args[2], "GiveMeNovacaine-native-44100-stereo.f32"));
            var result = new { passed = true, noAudioOutputOpened = true,
                environment = new { framework = RuntimeInformation.FrameworkDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString() },
                decode = new[] { Decode(args[0], first), Decode(args[1], second) },
                resampledSeek = new[] { ResampledSeek(args[0]), ResampledSeek(args[1]) },
                mix = Mix(args[0], args[1], first, second), scan = Scan(Path.GetDirectoryName(Path.GetFullPath(args[3]))!),
                queuePromotionRace = QueuePromotionRace(args[0], args[1], first, second) };
            File.WriteAllText(args[3], JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Offline Music host qualification passed: " + Path.GetFullPath(args[3])); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
