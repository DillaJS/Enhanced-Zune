using System.Text.Json;

namespace ZuneMusic;

internal static class FailedQueueQualification
{
    static void Require(bool condition, string text) { if (!condition) throw new InvalidDataException(text); }
    static float[] Floats(string path) { byte[] bytes = File.ReadAllBytes(path); float[] samples = new float[bytes.Length / 4]; Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length); return samples; }
    public static int Run(string[] args)
    {
        if (args.Length != 4) return 2;
        try
        {
            const int rate = 44100, submitted = 4410, heard = 882;
            float[] a = Floats(Path.Combine(args[2], "Ayla-native-44100-stereo.f32"));
            float[] b = Floats(Path.Combine(args[2], "GiveMeNovacaine-native-44100-stereo.f32"));
            string invalid = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[3]))!, "missing-replacement-C.flac");
            if (File.Exists(invalid)) throw new InvalidOperationException("The invalid replacement fixture unexpectedly exists.");
            var cases = new List<object>();
            foreach (string scenario in new[] { "before fade", "during fade", "promoted B not heard", "B genuinely heard" })
            {
                using var mixer = new BufferedMixer(rate); mixer.Load(901, args[0]); mixer.QueueAfter(901, 902, args[1]);
                int start = scenario == "before fade" ? 0 : a.Length / 2 - (scenario == "during fade" ? rate : 2205);
                mixer.Seek(901, start / (double)rate);
                float[] block = new float[submitted * 2];
                long until = Environment.TickCount64 + 10000;
                while (mixer.BufferedFrames < submitted)
                {
                    if (Environment.TickCount64 >= until || mixer.Failure != null) throw new InvalidOperationException("Submitted-ahead fixture did not prefill.", mixer.Failure);
                    Thread.Sleep(1);
                }
                mixer.Read(block, 0, block.Length); mixer.Prefill();
                int heardFrames = scenario == "B genuinely heard" ? 3308 : heard;
                var expectedHeard = mixer.Snapshot(heardFrames);
                int decodeBefore = mixer.DecodeHeadId, stopped = 0;
                if (scenario.Contains("promoted") || scenario == "B genuinely heard") Require(decodeBefore == 902, "Failed-replacement fixture did not promote its decode head to B.");
                if (scenario == "promoted B not heard") Require(expectedHeard.Id == 901 && mixer.Snapshot(submitted).Id == 902, "Fixture did not separate heard A from submitted B.");
                bool reset = false, caught = false;
                try { mixer.QueueAfter(901, 903, invalid, () => { stopped++; return mixer.Snapshot(heardFrames); }); }
                catch (QueuePreparationException error) { caught = true; reset = error.Replanned; }
                Require(caught, "Invalid replacement was not reported as a nonfatal queue preparation error.");
                bool needsReset = scenario != "before fade";
                Require(reset == needsReset && stopped == (needsReset ? 1 : 0), "Failed replacement reset the wrong output path.");
                int expectedId = scenario == "B genuinely heard" ? 902 : 901;
                long expectedStart = needsReset ? expectedHeard.Frame : submitted;
                float[] expected = expectedId == 901 ? a : b;
                var restart = mixer.Snapshot(needsReset ? 0 : submitted);
                Require(restart.Id == expectedId && restart.Frame == expectedStart, "Failed replacement changed the actual heard identity/position.");
                long consumed = 0; float maximumError = 0; bool sawInvalidatedB = false;
                while (true)
                {
                    mixer.Prefill(); int samples = mixer.Read(block, 0, 1024 * 2);
                    if (samples == 0) break;
                    for (int i = 0; i < samples; i++)
                    {
                        long at = (expectedStart + consumed) * 2 + i;
                        if (at >= expected.Length) throw new InvalidDataException($"{scenario}: continued beyond authoritative EOF; start={expectedStart}, consumed={consumed}, samples={samples}, id={mixer.Snapshot((needsReset ? 0 : submitted) + consumed).Id}, terminal={mixer.Snapshot((needsReset ? 0 : submitted) + consumed).Ended}");
                        maximumError = Math.Max(maximumError, Math.Abs(block[i] - expected[at]));
                    }
                    consumed += samples / 2;
                    var observed = mixer.Snapshot((needsReset ? 0 : submitted) + consumed);
                    if (expectedId == 901 && observed.Id == 902) sawInvalidatedB = true;
                }
                var end = mixer.Snapshot((needsReset ? 0 : submitted) + consumed);
                Require(maximumError == 0 && !sawInvalidatedB, "Invalidated B still played or the continued PCM changed.");
                Require(consumed == expected.Length / 2 - expectedStart && end.Id == expectedId && end.Ended, "Failed replacement did not end the authoritative heard track correctly.");
                Require(mixer.Failure == null && mixer.UnderrunFrames == 0, "A nonfatal replacement damaged the current decoder or buffer.");
                cases.Add(new { scenario, decodeIdBefore = decodeBefore, heardIdBefore = expectedHeard.Id,
                    reportedRejectedId = 903, replanned = reset, stopped, continuedId = expectedId,
                    continuedFrame = expectedStart, maximumError, invalidatedBPlayed = sawInvalidatedB,
                    continuedFrames = consumed, endedId = end.Id, ended = end.Ended, underrunFrames = mixer.UnderrunFrames });
            }
            File.WriteAllText(args[3], JsonSerializer.Serialize(new { passed = true, noAudioOutputOpened = true,
                scope = "Actual user-file PCM: valid queued B superseded by invalid C, ordinary/fading/promoted/heard cases; no arbitrary error skipping.", cases }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Failed queue replacement qualification passed."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
