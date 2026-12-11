using System.Security.Cryptography;
using System.Reflection;
using System.Text.Json;
using SoundTouch;

namespace ZuneMusic;

internal static class TempoQualification
{
    static int checks;
    static void Require(bool good, string text) { if (!good) throw new InvalidDataException(text); checks++; }
    static void Wave(string path, float[] values, int rate)
    {
        using var w = new BinaryWriter(File.Create(path));
        int bytes = values.Length * 4;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)3); w.Write((short)2);
        w.Write(rate); w.Write(rate * 8); w.Write((short)8); w.Write((short)32); w.Write("data"u8); w.Write(bytes);
        foreach (float value in values) w.Write(value);
    }
    static float[] Signal(int frames, int rate, double frequency)
    {
        var s = new float[frames * 2];
        for (int i = 0; i < frames; i++) s[i * 2] = s[i * 2 + 1] = (float)(.25 * Math.Sin(i * frequency * 2 * Math.PI / rate));
        return s;
    }
    static List<float> Render(BufferedMixer mixer, out long rendered)
    {
        var pcm = new List<float>(); var block = new float[514]; rendered = 0;
        while (true)
        {
            mixer.Prefill(); int samples = mixer.Read(block, 0, block.Length);
            if (samples == 0) break;
            pcm.AddRange(block.Take(samples)); rendered += samples / 2;
            Require(rendered < 5_000_000, "bounded render");
        }
        return pcm;
    }
    public static int Run(string[] args)
    {
        if (args.Length != 1) return 2;
        try
        {
            const int rate = 48000;
            string root = Path.GetFullPath(args[0]); Directory.CreateDirectory(root);
            var source = Signal(rate * 4 + 41, rate, 440); var second = Signal(rate * 3 + 77, rate, 660);
            string a = Path.Combine(root, "owned-a.wav"), b = Path.Combine(root, "owned-b.wav");
            Wave(a, source, rate); Wave(b, second, rate);
            var rows = new List<object>();
            foreach (double tempo in new[] { 1d, 1.25d, 1.5d, 1.75d, 2d })
            {
                using var m = new BufferedMixer(rate); m.Load(1, a); m.Configure(false, 0); m.Prefill();
                m.SetTempo(tempo, m.Snapshot(0));
                int q = (int)(tempo * 4);
                // Deliberately read ahead of the heard clock, including partial block boundaries.
                var block = new float[1030]; m.Read(block, 0, block.Length);
                var heard = m.Snapshot(37);
                Require(heard.QuarterFrame == 37L * q, $"fractional heard source tempo={tempo}");
                Require(m.Snapshot(37).QuarterFrame == heard.QuarterFrame, "paused rendered clock stable");
                m.Seek(1, 0); var pcm = Render(m, out long frames);
                long expected = (long)Math.Round(source.Length / 2d / tempo, MidpointRounding.AwayFromZero);
                Require(frames == expected, $"exact duration tempo={tempo}: {frames}/{expected}");
                Require(m.Snapshot(frames - 1).Ended == false && m.Snapshot(frames).Ended, "EOF waits actual output drain");
                Require(m.Snapshot(frames).Id == 1, "stable terminal identity");
                Require(m.Snapshot(frames).Frame == source.Length / 2 && m.Snapshot(frames).Fraction == 0, "EOF source endpoint exact after output rounding");
                if (tempo == 1) Require(pcm.SequenceEqual(source), "ordinary1xPCM remains sample-exact");
                // Absolute source seek and held scan release retain chosen listening tempo.
                m.Seek(1, .75); Require(m.Snapshot(0).Frame == rate * 3 / 4, "absolute source seek");
                m.SetRate(5, 1, .75); m.Read(block, 0, block.Length); var scan = m.Snapshot(37);
                Require(scan.QuarterFrame == rate * 3L + 37 * 20, "held scan stays5x");
                m.SetTempo(tempo == 2 ? 1.25 : 2, scan); m.Read(block, 0, block.Length);
                Require(m.Snapshot(19).QuarterFrame == scan.QuarterFrame + 19 * 20, "tempo selection during held scan stays5x");
                m.SetTempo(tempo, m.Snapshot(19)); scan = m.Snapshot(0);
                m.SetRate(1, 1, scan.SourceSeconds(rate)); m.Read(block, 0, block.Length);
                Require(m.Snapshot(17).QuarterFrame == scan.QuarterFrame + 17L * q, "scan release resumes listening tempo");
                // A speed change starts from heard source, not queued/read-ahead PCM.
                var change = m.Snapshot(21); m.SetTempo(tempo == 2 ? 1.25 : 2, change);
                Require(m.Snapshot(0).QuarterFrame == change.QuarterFrame, "tempo restart preserves heard fraction");
                m.Read(block, 0, block.Length); int newQ = tempo == 2 ? 5 : 8;
                Require(m.Snapshot(31).QuarterFrame == change.QuarterFrame + 31L * newQ, "new tempo mapping");
                // New queue track keeps the same tempo but starts from its own source0.
                m.SetTempo(tempo, m.Snapshot(31)); m.QueueAfter(1, 2, b); m.Seek(1, 0);
                var queue = Render(m, out long queuedFrames);
                long firstFrames = (long)Math.Round(source.Length / 2d / tempo, MidpointRounding.AwayFromZero);
                long secondFrames = (long)Math.Round(second.Length / 2d / tempo, MidpointRounding.AwayFromZero);
                Require(queuedFrames == firstFrames + secondFrames, "queue duration has complete processor tail for each track");
                Require(m.Snapshot(firstFrames - 1).Id == 1 && m.Snapshot(firstFrames).Id == 2, "queue identity boundary");
                Require(m.Snapshot(firstFrames + 37).QuarterFrame == 37L * q, "queued source clock restarts at0");
                Require(m.Snapshot(queuedFrames).Id == 2 && m.Snapshot(queuedFrames).Ended, "queued EOF identity/drain");
                Require(m.Snapshot(queuedFrames).Frame == second.Length / 2 && m.Snapshot(queuedFrames).Fraction == 0, "queued EOF exact source endpoint");
                Require(m.UnderrunFrames == 0, "no offline underrun");
                rows.Add(new { tempo, firstFrames, secondFrames, queuedFrames, finalFrame = m.Snapshot(queuedFrames).Frame, finalFraction = m.Snapshot(queuedFrames).Fraction });
                m.Load(3, a); m.Prefill(); Require(m.Tempo == 1 && m.Snapshot(0).Frame == 0, "LOAD resets tempo1 before next role");
            }
            foreach (double bad in new[] { double.NaN, double.PositiveInfinity, -1, 0, 1.1, 2.25 })
            {
                bool rejected = false; try { BufferedMixer.ValidateTempo(bad); } catch (ArgumentOutOfRangeException) { rejected = true; }
                Require(rejected, "invalid tempo rejected");
            }
            // Reuse the real output's existing owned-factory suites while
            // deliberately excluding NativeApi/NativeMutedReopen device tests.
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var endpoints = typeof(EndpointQualification);
            string ea = Path.Combine(root, "owned-endpoint-a.wav"), eb = Path.Combine(root, "owned-endpoint-b.wav");
            endpoints.GetMethod("Wave", flags)!.Invoke(null, new object[] { ea, 2d, 330d, .75f });
            endpoints.GetMethod("Wave", flags)!.Invoke(null, new object[] { eb, 2d, 880d, .5f });
            var outputCases = new Dictionary<string, object?>();
            foreach (string method in new[] { "Routing", "PauseSeekAndInvalidation", "Failure", "Teardown" })
                outputCases[method] = endpoints.GetMethod(method, flags)!.Invoke(null, new object[] { ea, eb });
            var host = typeof(Program);
            void Send(string line) => host.GetMethod("Receive", flags)!.Invoke(null, new object[] { line });
            BufferedMixer Active() => (BufferedMixer)host.GetField("mixer", flags)!.GetValue(null)!;
            try
            {
                Send("LOAD|51|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(a)) + "|0");
                Send("TEMPO|1.75");
                Require(Active().Tempo == 1.75 && Active().Snapshot(0).Id == 51, "protocol TEMPO afterREADY beforeGO retains identity");
                host.GetMethod("Seek", flags)!.Invoke(null, new object[] { 51, .75 });
                Require(Active().Tempo == 1.75 && Active().Snapshot(0).Frame == Math.Round(.75 * Active().Rate), "GO seek seam retains tempo and bookmark");
                Send("RATE|5"); Send("TEMPO|1.25"); Send("RATE|1");
                Require(Active().Tempo == 1.25 && Active().Snapshot(0).StepQuarters == 5, "protocol held scan release restores newly selected tempo");
                Send("LOAD|52|" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(b)) + "|0");
                Require(Active().Tempo == 1 && Active().Snapshot(0).Id == 52, "protocol LOAD resets tempo for next role");
                Require(host.GetField("output", flags)!.GetValue(null) == null, "protocol never constructs audio output");
            }
            finally { host.GetMethod("Stop", flags)!.Invoke(null, null); }
            File.WriteAllText(Path.Combine(root, "Qualification.json"), JsonSerializer.Serialize(new { status = "PASS", checks, noAudioEndpoint = true, defaultMixRateQueriedOnly = true, ownedGeneratedWavesOnly = true, rows, outputCases }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"PASS {checks} tempo mixer checks"); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
