using System.Reflection;
using System.Text.Json;

namespace ZuneMusic;

// Explicit offline diagnostic. Uses owned fixture PCM only; no output endpoint.
internal static class BassMixerQualification
{
    const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
    static void Check(bool value, string message) { if (!value) throw new InvalidDataException(message); }
    static bool Exact(float[] a, float[] b) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.AsSpan()));
    static int Marked(BufferedMixer mixer)
    {
        object gate = typeof(BufferedMixer).GetField("bufferGate", fields)!.GetValue(mixer)!;
        lock (gate)
        {
            var queue = (System.Collections.IEnumerable)typeof(BufferedMixer).GetField("ready", fields)!.GetValue(mixer)!;
            int count = 0;
            foreach (object block in queue) if ((bool)block.GetType().GetField("BassProcessed")!.GetValue(block)!) count++;
            return count;
        }
    }
    static (float[] samples, string[] states) Accepted(string source, float gain)
    {
        using var mixer = new AcceptedZuneMusic.BufferedMixer(); mixer.Load(1, source); mixer.Configure(true, 1); mixer.QueueAfter(1, 2, source); mixer.SetVolume(gain);
        var samples = new List<float>(); var states = new List<string>(); var buffer = new float[254];
        while (true) { mixer.Prefill(); int got = mixer.Read(buffer, 0, buffer.Length); if (got == 0) break; samples.AddRange(buffer.AsSpan(0, got).ToArray()); states.Add(mixer.Snapshot(mixer.SubmittedFrames).ToString()); }
        return (samples.ToArray(), states.ToArray());
    }
    static (float[] samples, string[] states) Candidate(string source, float gain, bool enabled, bool checkbox, int chunk = 127)
    {
        using var mixer = new BufferedMixer();
        mixer.SetBass(new(enabled, 6000, 1, 36)); mixer.Load(1, source); mixer.Configure(true, 1); mixer.QueueAfter(1, 2, source); mixer.SetVolume(gain); mixer.SetPeakProtection(checkbox);
        var samples = new List<float>(); var states = new List<string>(); var buffer = new float[chunk * 2];
        while (true) { mixer.Prefill(); int got = mixer.Read(buffer, 0, buffer.Length); if (got == 0) break; samples.AddRange(buffer.AsSpan(0, got).ToArray()); states.Add(mixer.Snapshot(mixer.SubmittedFrames).ToString()); }
        return (samples.ToArray(), states.ToArray());
    }
    public static int Run(string[] args)
    {
        if (args.Length != 2) return 2;
        try
        {
            string source = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
            var evidence = new List<object>();
            foreach (float gain in new[] { .5f, 1, 2 })
            {
                var accepted = Accepted(source, gain); var dry = Candidate(source, gain, false, true);
                Check(Exact(accepted.samples, dry.samples) && accepted.states.SequenceEqual(dry.states), "Off changed accepted PCM/timelines at " + gain);
                var wet = Candidate(source, gain, true, true);
                Check(wet.states.SequenceEqual(accepted.states) && wet.samples.Length == accepted.samples.Length, "EQ changed queue/crossfade/EOF timelines.");
                Check(wet.samples.All(float.IsFinite) && wet.samples.Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f, "Bass protection failed with checkbox ON.");
                Check(!Exact(wet.samples, dry.samples), "Bass fixture produced no audible-path PCM change.");
                evidence.Add(new { gain, frames = wet.samples.Length / 2, peak = wet.samples.Max(x => Math.Abs(x)), acceptedOffPcmAndTimelinesExact = true, wetTimelinesExact = true });
            }
            using (var mixer = new BufferedMixer())
            {
                // Wide shelf intentionally overloads this existing high-tone
                // fixture. These diagnostic values are not product defaults.
                var on = new StereoBass.Parameters(true, 6000, 1, 36);
                mixer.SetBass(on); mixer.Load(1, source); mixer.SetVolume(2); mixer.SetPeakProtection(true); mixer.Prefill();
                Check(Marked(mixer) > 0, "Processed queued blocks lost protection ownership.");
                mixer.SetBass(on with { Enabled = false });
                Check(Marked(mixer) > 0, "OFF stripped old wet queue markers.");
                float[] outputPcm = new float[254]; int got = mixer.Read(outputPcm, 0, outputPcm.Length);
                Check(got > 0 && outputPcm.AsSpan(0, got).ToArray().Max(x => Math.Abs(x)) <= MusicGain.Ceiling + .000001f, "Queued wet audio escaped protection after OFF.");
                mixer.Seek(1, 0); mixer.Prefill(); Check(Marked(mixer) == 0, "Seek retained stale wet blocks with desired OFF.");
                mixer.SetBass(on); mixer.Seek(1, 0); mixer.Prefill(); Check(Marked(mixer) > 0, "Seek lost desired ON configuration.");
                mixer.SetPeakProtection(false); mixer.Seek(1, 0); mixer.Prefill(); Check(Marked(mixer) > 0, "Checkbox incorrectly removed processed PCM markers.");
            }
            var unprotected = Candidate(source, 2, true, false);
            Check(unprotected.samples.Max(x => Math.Abs(x)) > 1, "Explicit nonforced policy was not honored.");
            var raw = Accepted(source, 1).samples; var reference = (float[])raw.Clone();
            var shelf = new StereoBass(48000); shelf.Configure(new(true, 6000, 1, 36)); shelf.Process(reference, 0, reference.Length / 2);
            var filtered = (float[])reference.Clone(); var limiter = new MusicGain(48000);
            for (int at = 0; at < reference.Length / 2; at += 127)
            {
                int count = Math.Min(127, reference.Length / 2 - at), future = Math.Min(limiter.LookAhead, reference.Length / 2 - at - count);
                Array.Copy(filtered, (at + count) * 2, limiter.Future, 0, future * 2);
                limiter.Prepare(1, true, true); limiter.Apply(reference, at * 2, count, future);
            }
            var wetReference = Candidate(source, 1, true, true);
            Check(Exact(reference, wetReference.samples), "Mixer PCM/lookahead differ from independently once-filtered full logical stream.");
            Check(Exact(wetReference.samples, Candidate(source, 1, true, true, 511).samples), "Different device read chunks changed filtered/protected PCM.");
            File.WriteAllText(output, JsonSerializer.Serialize(new { status = "PASS", source, endpointCreated = false, comparisons = evidence, queuedOffMarkers = true, seekResetAndSettingsRetained = true, explicitProtectionPolicyHonored = true, onceFilteredStreamAndLookaheadExact = true, differentReadChunksExact = true }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Bass mixer offline qualification PASS"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
