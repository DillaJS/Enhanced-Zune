using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using NAudio.CoreAudioApi;
using NAudio.Wave;
namespace ZuneMusic;

internal static class EndpointQualification
{
    static void Check(bool value, string message) { if (!value) throw new InvalidDataException(message); }
    static void Wait(Func<bool> ready, string message)
    {
        var watch = Stopwatch.StartNew(); while (!ready()) { if (watch.ElapsedMilliseconds > 3000) throw new TimeoutException(message); Thread.Sleep(1); }
    }
    sealed class Notice : IEndpointNotifications
    {
        Action<string?, bool>? callback;
        public bool Disposed, ThrowOnDispose;
        public void Start(Action<string?, bool> changed) => callback = changed;
        public void Raise(string? id = null, bool force = false) => callback?.Invoke(id, force);
        public void Dispose() { Disposed = true; callback = null; if (ThrowOnDispose) throw new InvalidOperationException("Owned notification cleanup failure."); }
    }
    sealed class Factory : IAudioEndpointFactory
    {
        public string? Current = "A";
        public int Queries;
        public bool ThrowOpen, Disposed;
        public readonly List<Endpoint> Opened = new();
        public readonly List<float> Heard = new();
        public string? DefaultId() { Interlocked.Increment(ref Queries); return Volatile.Read(ref Current); }
        public IAudioEndpoint Open(string id, WaveFormat format, EventWaitHandle audioEvent)
        {
            if (ThrowOpen) throw new InvalidOperationException("Owned failed device initialization.");
            var endpoint = new Endpoint(id, id == "A" ? 512 : id == "B" ? 769 : 333, audioEvent, Heard);
            lock (Opened) Opened.Add(endpoint); return endpoint;
        }
        public Endpoint Last { get { lock (Opened) return Opened[^1]; } }
        public void Dispose() => Disposed = true;
    }
    sealed class Endpoint(string id, int capacity, EventWaitHandle audioEvent, List<float> heard) : IAudioEndpoint
    {
        readonly object gate = new();
        readonly Queue<float> pending = new();
        long clock;
        public bool Running, Disposed, Invalid;
        public string Id => id;
        public int Capacity => capacity;
        static COMException Gone() => new("Owned endpoint invalidated.", unchecked((int)0x88890004));
        public int Padding { get { lock (gate) { if (Invalid) throw Gone(); return pending.Count / 2; } } }
        public long ClockFrames { get { lock (gate) { if (Invalid) throw Gone(); return clock; } } }
        public void Start() { lock (gate) { if (Invalid) throw Gone(); Running = true; } }
        public void Stop() { lock (gate) { if (Invalid) throw Gone(); Running = false; } }
        public void Reset() { lock (gate) { if (Invalid) throw Gone(); pending.Clear(); clock = 0; } }
        public void Write(float[] samples, int frames)
        {
            lock (gate)
            {
                if (Invalid) throw Gone(); Check(pending.Count / 2 + frames <= capacity, "Output wrote beyond endpoint capacity.");
                for (int i = 0; i < frames * 2; i++) pending.Enqueue(samples[i]);
            }
        }
        public int Advance(int wanted)
        {
            int count = 0;
            lock (gate)
            {
                if (Running && !Invalid)
                {
                    count = Math.Min(wanted, pending.Count / 2);
                    for (int i = 0; i < count * 2; i++) heard.Add(pending.Dequeue()); clock += count;
                }
            }
            audioEvent.Set(); return count;
        }
        public float[] Pending() { lock (gate) return pending.ToArray(); }
        public void Dispose() { lock (gate) { Disposed = true; Running = false; } }
    }
    static void Wave(string path, double seconds, double hz, float amplitude)
    {
        float[] data = new float[(int)(48000 * seconds) * 2];
        for (int i = 0; i < data.Length / 2; i++) { data[i * 2] = (float)(amplitude * Math.Sin(i * 2 * Math.PI * hz / 48000)); data[i * 2 + 1] = data[i * 2] * .7f; }
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)); writer.WriteSamples(data, 0, data.Length);
    }
    static BufferedMixer Mixer(string a, string b, float gain = 1, bool protect = true)
    {
        var mixer = new BufferedMixer(48000); mixer.Load(101, a); mixer.Configure(true, .5); mixer.QueueAfter(101, 102, b);
        mixer.SetVolume(gain); mixer.SetPeakProtection(protect); mixer.Prefill(); return mixer;
    }
    static float[] Reference(string a, string b, float gain = 1, bool protect = true)
    {
        using var mixer = Mixer(a, b, gain, protect); float[] buffer = new float[2048]; var result = new List<float>(); int got;
        while (true) { mixer.Prefill(); got = mixer.Read(buffer, 0, buffer.Length); if (got == 0) break; result.AddRange(buffer.AsSpan(0, got).ToArray()); } return result.ToArray();
    }
    static object Routing(string a, string b)
    {
        float[] expected = Reference(a, b); using var mixer = Mixer(a, b); var factory = new Factory(); var notice = new Notice();
        using var output = new WasapiOutput(mixer, factory, notice); output.Play();
        int phase = 0; var checkpoints = new List<object>(); long previous = 0;
        while (factory.Heard.Count < expected.Length)
        {
            if (output.Error != null) throw output.Error;
            long heard = factory.Heard.Count / 2; long clock = output.RenderedFrames;
            Check(clock >= previous && clock == heard, "Heard clock moved, skipped or regressed across device change."); previous = clock;
            if (phase == 0 && heard >= 12000)
            {
                factory.Current = "B"; notice.Raise(); Wait(() => output.EndpointId == "B", "Playing device change ignored.");
                int opens = factory.Opened.Count; notice.Raise(); Thread.Sleep(20); Check(factory.Opened.Count == opens, "Duplicate notification reopened device.");
                checkpoints.Add(new { kind = "playing", heard, state = mixer.Snapshot(clock) }); phase++;
            }
            if (phase == 1 && heard >= 80000)
            {
                output.Pause(); long paused = output.RenderedFrames; var state = mixer.Snapshot(paused); Check(state.Fading, "Owned pause checkpoint missed crossfade.");
                factory.Current = "C"; notice.Raise(); Wait(() => output.EndpointId == "C", "Paused device change ignored.");
                Check(!factory.Last.Running && output.RenderedFrames == paused && mixer.Snapshot(paused) == state, "Paused switch changed clock/crossfade or resumed audio.");
                output.Play(); checkpoints.Add(new { kind = "paused-in-crossfade", heard = paused, state }); phase++;
            }
            if (phase == 2 && heard >= 103000)
            {
                var state = mixer.Snapshot(clock); Check(state.Id == 102, "Queue promotion was lost.");
                factory.Current = null; notice.Raise(); Wait(() => output.EndpointId == null, "No-device notification ignored.");
                long suspended = output.RenderedFrames; int queries = factory.Queries; Thread.Sleep(300);
                Check(output.RenderedFrames == suspended && factory.Queries == queries, "Suspended output polled or advanced.");
                factory.Current = "A"; notice.Raise(); Wait(() => output.EndpointId == "A", "Returning default did not resume.");
                checkpoints.Add(new { kind = "no-default-and-return", heard = suspended, state }); phase++;
            }
            factory.Last.Advance(127); Thread.Sleep(1);
        }
        Wait(() => mixer.Snapshot(output.RenderedFrames).Ended, "EOF did not drain.");
        Check(phase == 3 && factory.Heard.SequenceEqual(expected), "Routing changed a PCM sample, queue order, overlap or EOF length.");
        Check(mixer.UnderrunFrames == 0, "Owned routed output underrun.");
        return new { frames = expected.Length / 2, sampleExact = true, output.Handoffs, pausedClockExact = true, crossfadePreserved = true, queuedPromotionPreserved = true, noDefaultRecovery = true, noDevicePolling = true, underrunFrames = mixer.UnderrunFrames, checkpoints };
    }
    static object PauseSeekAndInvalidation(string a, string b)
    {
        using var mixer = Mixer(a, b, 2, false); var factory = new Factory(); var notice = new Notice(); using var output = new WasapiOutput(mixer, factory, notice);
        output.Play(); factory.Last.Advance(211); Thread.Sleep(5); output.Pause();
        long paused = output.RenderedFrames; float[] tail = factory.Last.Pending();
        factory.Current = "B"; notice.Raise(); Wait(() => output.EndpointId == "B", "Boost paused routing ignored."); output.Play();
        float[] incoming = factory.Last.Pending(); Check(incoming.Take(tail.Length).SequenceEqual(tail), "Unheard post-gain PCM was altered or boosted twice.");
        output.Pause(); output.Reset(); mixer.Seek(101, .75); factory.Current = "C"; notice.Raise(); Wait(() => output.EndpointId == "C", "Seek/device command race failed.");
        Check(output.RenderedFrames == 0 && !factory.Last.Running, "Paused seek/routing did not reset output clock."); output.Play();
        using var decoder = new FfmpegDecoder(a, 48000); decoder.Seek(36000); float[] reference = new float[1000]; decoder.Read(reference, 0, 500);
        float[] queued = factory.Last.Pending(); for (int i = 0; i < Math.Min(queued.Length, reference.Length); i++) Check(queued[i] == reference[i] * 2, "Seek replayed stale pre-seek device audio.");
        factory.Last.Advance(111); long heard = output.RenderedFrames; factory.Last.Invalid = true; factory.Current = "A"; notice.Raise();
        Wait(() => output.EndpointId == "A", "Invalidated old device blocked replacement."); Check(output.RenderedFrames == heard && output.Error == null, "Invalidation lost heard clock.");
        return new { pausedPostGainTailExact = true, seekDiscardedOldTail = true, invalidationRecovered = true, pausedBeforeSwitch = paused };
    }
    static object NativeApi()
    {
        using var factory = new WindowsAudioEndpointFactory(); string? before = factory.DefaultId(); int callbackCount = 0;
        using var notices = new WindowsEndpointNotifications(); notices.Start((id, force) => callbackCount++);
        notices.OnDefaultDeviceChanged(DataFlow.Capture, Role.Console, "owned"); notices.OnDefaultDeviceChanged(DataFlow.Render, Role.Communications, "owned"); Check(callbackCount == 0, "Wrong role/flow notification forwarded.");
        notices.OnDefaultDeviceChanged(DataFlow.Render, Role.Console, "owned"); Check(callbackCount == 1, "Actual default notification callback not forwarded.");
        using var audioEvent = new EventWaitHandle(false, EventResetMode.AutoReset); int capacity = 0;
        if (before != null) { using var endpoint = factory.Open(before, WaveFormat.CreateIeeeFloatWaveFormat(WasapiOutput.DefaultMixRate(), 2), audioEvent); capacity = endpoint.Capacity; Check(endpoint.Padding == 0 && capacity > 0, "Actual shared float endpoint initialization failed."); }
        Check(factory.DefaultId() == before, "Default endpoint unexpectedly changed during read-only API proof.");
        return new { actualNotificationRegistration = true, actualNotificationRoleFilter = true, defaultEndpointUnchanged = true, actualSharedFloatClientInitialized = before != null, capacity, noAudioStarted = true, noDefaultDeviceChanges = true };
    }
    static object Failure(string a, string b)
    {
        using var mixer = Mixer(a, b); var factory = new Factory(); var notice = new Notice();
        using var output = new WasapiOutput(mixer, factory, notice); output.Play();
        factory.ThrowOpen = true; factory.Current = "B"; notice.Raise();
        Wait(() => output.Error != null, "Device initialization failure was hidden."); var watch = Stopwatch.StartNew();
        bool failed = false; try { output.Pause(); } catch (InvalidOperationException) { failed = true; }
        Check(failed && watch.ElapsedMilliseconds < 1000, "Failed output left command completion waiting.");
        return new { initializationFailureVisible = true, commandsFailPromptly = true };
    }
    static object Teardown(string a, string b)
    {
        using var mixer = Mixer(a, b); var factory = new Factory(); var notice = new Notice();
        var output = new WasapiOutput(mixer, factory, notice); output.Play(); notice.ThrowOnDispose = true;
        bool threw = false; try { output.Dispose(); } catch (InvalidOperationException) { threw = true; }
        Check(threw && notice.Disposed && factory.Disposed && factory.Last.Disposed && !factory.Last.Running, "Notification cleanup failure prevented output teardown."); output.Dispose();
        var failedFactory = new Factory { ThrowOpen = true }; var failedNotice = new Notice { ThrowOnDispose = true };
        bool original = false; try { _ = new WasapiOutput(mixer, failedFactory, failedNotice); } catch (InvalidOperationException e) { original = e.Message == "Owned failed device initialization."; }
        Check(original && failedFactory.Disposed && failedNotice.Disposed, "Constructor cleanup hid the original failure or leaked factory.");
        return new { notificationCleanupFailureStillReleasesOutput = true, constructorPreservesOriginalFailureAndCleans = true };
    }
    static object NativeMutedReopen(string a, string b)
    {
        // Same real endpoint, zero PCM gain. Exercise real stop/open/start and
        // clock rebasing without altering Windows's default or making sound.
        using var mixer = Mixer(a, b, 0); var notice = new Notice();
        using var output = new WasapiOutput(mixer, new WindowsAudioEndpointFactory(), notice);
        string? id = output.EndpointId; output.Play(); Wait(() => output.RenderedFrames >= 4800, "Actual muted output clock did not run.");
        output.Pause(); long paused = output.RenderedFrames; int handoffs = output.Handoffs;
        notice.Raise(null, true); Wait(() => output.Handoffs > handoffs, "Actual paused endpoint reopen failed.");
        Check(output.EndpointId == id && output.RenderedFrames == paused, "Actual paused reopen moved device or clock.");
        Thread.Sleep(30); Check(output.RenderedFrames == paused, "Actual paused reopen resumed output.");
        output.Play(); Wait(() => output.RenderedFrames > paused + 2400, "Actual reopened output did not resume.");
        long playing = output.RenderedFrames; handoffs = output.Handoffs; notice.Raise(null, true);
        Wait(() => output.Handoffs > handoffs, "Actual playing endpoint reopen failed.");
        Check(output.RenderedFrames >= playing && output.EndpointId == id, "Actual playing reopen regressed clock or changed Windows device.");
        Wait(() => output.RenderedFrames > playing + 2400, "Actual handoff output clock stopped."); output.Pause();
        Check(output.Error == null && mixer.UnderrunFrames == 0, "Actual muted output failed or underrun.");
        return new { actualSameEndpointReopens = 2, pausedHeardClockExact = true, continuedPlayingClock = true, underrunFrames = mixer.UnderrunFrames, zeroPcmGain = true, noWindowsDefaultChange = true };
    }
    public static int Run(string[] args)
    {
        if (args.Length != 1) return 2;
        try
        {
            string output = Path.GetFullPath(args[0]), root = Path.GetDirectoryName(output)!; Directory.CreateDirectory(root);
            string a = Path.Combine(root, "owned-endpoint-a.wav"), b = Path.Combine(root, "owned-endpoint-b.wav"); Wave(a, 2, 330, .75f); Wave(b, 2, 880, .5f);
            var routing = Routing(a, b); var edge = PauseSeekAndInvalidation(a, b); var failure = Failure(a, b); var teardown = Teardown(a, b); var native = NativeApi(); var nativeMuted = NativeMutedReopen(a, b);
            var small = new PlaybackHistory(8); float[] known = Enumerable.Range(0, 32).Select(i => (float)i).ToArray(), checkedCopy = new float[16]; small.Append(known, 0, 16); small.EnsureCapacity(16); small.Copy(8, checkedCopy, 0, 8); Check(small.Start == 8 && checkedCopy.SequenceEqual(known.Skip(16)), "Growing history changed the retained range or samples.");
            var history = new PlaybackHistory(512); float[] source = new float[1024], copy = new float[1024]; history.Append(source, 0, 512); var process = Process.GetCurrentProcess(); var cpu = process.TotalProcessorTime; var timer = new Stopwatch(); long allocated = GC.GetAllocatedBytesForCurrentThread(); timer.Start();
            for (int i = 0; i < 10000; i++) { history.Append(source, 0, 512); history.Copy(history.End - 512, copy, 0, 512); }
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated; cpu = process.TotalProcessorTime - cpu; Check(allocated == 0, "Steady PCM history allocated per packet.");
            File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, routing, edge, failure, teardown, native, nativeMuted, historyGrowthRetainsExactRange = true, historyBenchmark = new { packets = 10000, framesPerPacket = 512, cpuSeconds = cpu.TotalSeconds, elapsedSeconds = timer.Elapsed.TotalSeconds, allocationBytes = allocated }, limitation = "Deterministic endpoint and real native registration/Initialize/same-endpoint zero-gain handoff proofs; no OS default-device changes or audible playback. New endpoint shared-mode SRC uses the retained session processing rate, preserving prepared PCM." }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Endpoint handoff PCM/clock/queue/pause/seek/invalidation and real native registration/initialization passed."); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}

