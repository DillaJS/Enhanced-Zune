using System.Collections.Concurrent;
using NAudio.Wave;
using SoundTouch;

namespace ZuneMusic;

internal readonly record struct TrackState(int Id, long Frame, long Length, bool Fading, bool Ended, int Step = 1, int Fraction = 0, int StepQuarters = 0)
{
    public long QuarterFrame => checked(Frame * 4 + Fraction);
    public double SourceSeconds(int rate) => (Frame + Fraction / 4d) / rate;
    public TrackState WithEnded(bool ended) => ended && Step > 0
        ? this with { Ended = true, Frame = Length, Fraction = 0 }
        : this with { Ended = ended };
    public TrackState Advance(long outputFrames)
    {
        long q = Math.Clamp(checked(QuarterFrame + outputFrames * (StepQuarters == 0 ? Step * 4L : StepQuarters)), 0, checked(Length * 4));
        return this with { Frame = q / 4, Fraction = (int)(q % 4) };
    }
}
internal sealed class QueuePreparationException(Exception inner, bool replanned) : Exception("The next audio file could not be opened.", inner)
{
    public bool Replanned { get; } = replanned;
}

// Exactly one worker owns the decoders. The device thread only copies completed
// float blocks and updates a small timeline. Read never seeks, disposes, decodes,
// waits for disk or takes the command/decoder lock.
internal sealed class BufferedMixer : ISampleProvider, IDisposable
{
    const int BlockFrames = 1024, Capacity = 24;
    sealed class Track(int id, FfmpegDecoder decoder)
    {
        public readonly int Id = id;
        public FfmpegDecoder Decoder = decoder;
        public readonly string Path = decoder.Path;
        public readonly long Length = decoder.Length;
    }
    sealed class Block(float[] samples, int frames, TrackState state, bool bassProcessed = false)
    {
        public readonly float[] Samples = samples;
        public readonly int Frames = frames;
        public readonly TrackState State = state;
        public readonly bool BassProcessed = bassProcessed;
        public int Offset;
    }
    readonly record struct Segment(long Start, long End, TrackState State, bool Silence);
    readonly object bufferGate = new();
    readonly Queue<Block> ready = new();
    readonly Stack<float[]> pool = new();
    readonly BlockingCollection<Action> commands = new();
    readonly AutoResetEvent wake = new(false);
    readonly Thread worker;
    readonly Segment[] timeline = new Segment[8192];
    readonly Dictionary<int, string> knownPaths = new();
    readonly float[] a = new float[BlockFrames * 2], b = new float[BlockFrames * 2];
    Track? current, next;
    TrackState submittedState = new(-1, 0, 0, false, false);
    int segmentStart, segmentCount, bufferedFrames;
    long submittedFrames;
    volatile bool quitting, terminal;
    volatile Exception? failure;
    bool enabled = true, fading;
    double overlapSeconds = 5;
    long fadeFrames, fadePosition;
    float volume = 1;
    int scanRate = 1;
    long scanCursorQuarters;
    int tempoQuarters = 4;
    bool UsesProcessor => scanRate != 1 || tempoQuarters != 4;
    int EffectiveStepQuarters => scanRate == 1 ? tempoQuarters : scanRate * 4;
    internal double Tempo => Invoke(() => tempoQuarters / 4d);
    float[]? reverseWindow, scanInput;
    SoundTouchProcessor? scanProcessor;
    long scanInputCursor;
    bool scanInputEnded;
    int reverseFrames, reverseOffset;
    long underrunFrames;
    SpectrumAnalysis? spectrum;
    SpectrumAnalysis? spectrumTap;
    long spectrumEpoch, audioGeneration;
    readonly MusicGain musicGain;
    readonly StereoBass bass;
    bool peakProtection = true;
    public int Rate { get; }
    public WaveFormat WaveFormat { get; }
    public int MaximumBufferedFrames => Capacity * BlockFrames;
    public int BufferedFrames { get { lock (bufferGate) return bufferedFrames; } }
    int BufferedBlocks { get { lock (bufferGate) return ready.Count; } }
    public long UnderrunFrames => Interlocked.Read(ref underrunFrames);
    public long SubmittedFrames { get { lock (bufferGate) return submittedFrames; } }
    public Exception? Failure => failure;
    internal int DecodeHeadId => Invoke(() => current?.Id ?? -1);
    internal SpectrumAnalysis? Spectrum => Volatile.Read(ref spectrumTap);
    internal void SetSpectrum(bool enabled, long epoch) => Invoke(() =>
    {
        spectrumEpoch = epoch;
        if (enabled) spectrum ??= new SpectrumAnalysis(Rate);
        lock (bufferGate) spectrum?.Reset(enabled, epoch, audioGeneration, submittedFrames);
        Volatile.Write(ref spectrumTap, enabled ? spectrum : null);
    });

    public BufferedMixer(int rate = 48000)
    {
        Rate = rate; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2); musicGain = new MusicGain(rate); bass = new StereoBass(rate);
        for (int i = 0; i < Capacity + 2; i++) pool.Push(new float[BlockFrames * 2]);
        worker = new Thread(Work) { IsBackground = true, Name = "Zune Music decode and mix" };
        worker.Start();
    }

    T Invoke<T>(Func<T> operation)
    {
        if (quitting) throw new ObjectDisposedException(nameof(BufferedMixer));
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(() => { try { completion.SetResult(operation()); } catch (Exception e) { completion.SetException(e); } });
        wake.Set();
        return completion.Task.GetAwaiter().GetResult();
    }
    void Invoke(Action operation) => Invoke(() => { operation(); return true; });
    public double Load(int id, string path) => Invoke(() =>
    {
        var track = new Track(id, new FfmpegDecoder(path, Rate));
        current?.Decoder.Dispose(); next?.Decoder.Dispose(); current = track; next = null;
        knownPaths.Clear(); knownPaths[id] = path; fading = false; fadePosition = fadeFrames = 0;
        tempoQuarters = 4; scanRate = 1; reverseFrames = reverseOffset = 0; scanProcessor = null; reverseWindow = scanInput = null;
        ResetBuffers(new(id, 0, track.Decoder.Length, false, false)); failure = null;
        return track.Decoder.Length / (double)Rate;
    });

    public bool QueueAfter(int afterId, int nextId, string? path, Func<TrackState>? stopAndGetHeard = null)
    {
        QueuePreparationException? preparationError = null;
        bool replanned = Invoke(() =>
        {
            if (current == null) return false;
            if (current.Id == afterId && (next?.Id ?? -1) == nextId) return false;
            // Repeated A→B messages arrive while the worker is already on B.
            if (current.Id != afterId && current.Id == nextId) return false;
            if (current.Id != afterId && !knownPaths.ContainsKey(afterId)) return false;
            Track? replacement = null;
            Exception? rejected = null;
            try { replacement = nextId < 0 ? null : new Track(nextId, new FfmpegDecoder(path!, Rate)); }
            catch (Exception e) { rejected = e; }
            if (replacement != null) knownPaths[nextId] = path!;
            // A drained device needs Reset before a late successor can resume:
            // its WASAPI drain latch cannot be revived by new decoder data alone.
            bool reset = terminal || current.Id != afterId || fading || HasBufferedFade();
            try
            {
                if (reset)
                {
                    // The worker cannot advance again while this transaction is
                    // running. Stop the real queue before capturing heard time:
                    // submitted time may already belong to the incoming track.
                    TrackState heard = stopAndGetHeard?.Invoke() ?? Snapshot(SubmittedFrames);
                    RestoreAtHeard(heard, false);
                }
                next?.Decoder.Dispose(); next = replacement;
                fading = false; fadePosition = fadeFrames = 0; terminal = false;
                // A failed C still supersedes previous queued B. Deliver the
                // nonfatal error only after invalidated speculative audio has
                // been canceled and any heard-clock replan has completed.
                if (rejected != null) preparationError = new QueuePreparationException(rejected, reset);
                return reset;
            }
            catch { replacement?.Decoder.Dispose(); throw; }
        });
        if (replanned) Prefill();
        if (preparationError != null) throw preparationError;
        return replanned;
    }

    bool HasBufferedFade() { lock (bufferGate) return ready.Any(x => x.State.Fading); }

    public bool Configure(bool value, double seconds, Func<TrackState>? stopAndGetHeard = null, Func<TrackState>? getHeard = null)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > 10) throw new ArgumentOutOfRangeException(nameof(seconds));
        bool replanned = Invoke(() =>
        {
            if (enabled == value && overlapSeconds == seconds) return false;
            var heard = getHeard?.Invoke() ?? Snapshot(SubmittedFrames);
            bool reset = fading || HasBufferedFade() || (current != null && current.Id != heard.Id);
            if (reset) RestoreAtHeard(stopAndGetHeard?.Invoke() ?? Snapshot(SubmittedFrames), true);
            enabled = value; overlapSeconds = seconds;
            return reset;
        });
        if (replanned) Prefill();
        return replanned;
    }
    public void SetVolume(float value)
    {
        if (!float.IsFinite(value) || value < 0 || value > 2) throw new ArgumentOutOfRangeException(nameof(value));
        Volatile.Write(ref volume, value);
    }
    public void SetPeakProtection(bool enabled) => Volatile.Write(ref peakProtection, enabled);
    public void SetBass(StereoBass.Parameters parameters) => Invoke(() =>
    {
        // Configure validates before either setting changes. Previously queued
        // blocks keep their processed marker after later toggles.
        bass.Configure(parameters);
    });

    public void Seek(int id, double seconds)
    {
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        Invoke(() =>
        {
            if (UsesProcessor) { SetRateCore(scanRate, id, seconds); return; }
            if (current?.Id != id)
            {
                if (next?.Id == id) { current?.Decoder.Dispose(); current = next; next = null; }
                else if (knownPaths.TryGetValue(id, out string? path))
                {
                    var replacement = new Track(id, new FfmpegDecoder(path, Rate));
                    current?.Decoder.Dispose(); current = replacement;
                }
                else throw new InvalidOperationException("Requested track is not queued.");
            }
            long target = (long)Math.Round(Math.Max(0, seconds) * Rate);
            current.Decoder.Seek(target); next?.Decoder.Seek(0);
            fading = false; fadePosition = fadeFrames = 0;
            ResetBuffers(new(id, current.Decoder.Position, current.Decoder.Length, false, false));
        });
        Prefill();
    }

    public static int ValidateTempo(double value)
    {
        if (value is not (1d or 1.25d or 1.5d or 1.75d or 2d)) throw new ArgumentOutOfRangeException(nameof(value));
        return (int)(value * 4);
    }
    // Caller stops/resets actual output and supplies the heard source state.
    public void SetTempo(double value, TrackState heard)
    {
        int q = ValidateTempo(value);
        Invoke(() =>
        {
            tempoQuarters = q;
            SetRateCore(scanRate, heard.Id, heard.SourceSeconds(Rate));
        });
        Prefill();
    }

    public void SetRate(int value, int id, double seconds)
    {
        if (value is not (1 or 5 or -5)) throw new NotSupportedException("The Music scan rate must be 1, 5 or -5.");
        Invoke(() => SetRateCore(value, id, seconds));
        Prefill();
    }
    void SetRateCore(int value, int id, double seconds)
    {
        if (!double.IsFinite(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        if (current?.Id != id)
        {
            if (next?.Id == id) { current?.Decoder.Dispose(); current = next; next = null; }
            else if (knownPaths.TryGetValue(id, out string? path))
            {
                var replacement = new Track(id, new FfmpegDecoder(path, Rate));
                next?.Decoder.Dispose(); next = current; current = replacement;
            }
            else throw new InvalidOperationException("Requested scan track is not queued.");
        }
        long targetQuarters = Math.Clamp((long)Math.Round(Math.Max(0, seconds) * Rate * 4), 0, current.Length * 4);
        long target = targetQuarters / 4;
        current.Decoder.Seek(target);
        scanRate = value; scanCursorQuarters = targetQuarters; reverseFrames = reverseOffset = 0;
        if (!UsesProcessor) { scanProcessor = null; reverseWindow = scanInput = null; }
        else StartScanProcessor(target);
        next?.Decoder.Seek(0); fading = false; fadeFrames = fadePosition = 0;
        ResetBuffers(ProcessorState(id, targetQuarters, current.Length));
    }

    void StartScanProcessor(long position)
    {
        scanProcessor = new SoundTouchProcessor { SampleRate = Rate, Channels = 2, Tempo = scanRate == 1 ? tempoQuarters / 4d : 5 };
        // Full seek search/anti-alias defaults. No low-quality/quick mode and no
        // processor at all on the ordinary playback path.
        scanInput = new float[8192 * 2];
        reverseWindow = scanRate < 0 ? new float[Rate * 4 * 2] : null;
        reverseFrames = reverseOffset = 0; scanInputCursor = position; scanInputEnded = false;
    }

    TrackState ProcessorState(int id, long quarterFrame, long length)
        => new(id, quarterFrame / 4, length, false, false, scanRate, (int)(quarterFrame % 4), UsesProcessor ? EffectiveStepQuarters : 0);

    // Called only while the actual device output is stopped/reset.
    public void ResetClock()
    {
        lock (bufferGate)
        {
            submittedFrames = 0; segmentStart = segmentCount = 0;
            if (ready.TryPeek(out var head)) submittedState = head.State.Advance(head.Offset);
        }
    }

    void RestoreAtHeard(TrackState state, bool keepSuccessor)
    {
        if (state.Id < 0) throw new InvalidOperationException("Cannot locate the heard Music track.");
        if (current?.Id != state.Id)
        {
            if (!knownPaths.TryGetValue(state.Id, out string? path)) throw new InvalidOperationException("The heard Music track is unavailable.");
            var restored = new Track(state.Id, new FfmpegDecoder(path, Rate));
            next?.Decoder.Dispose(); next = null;
            if (keepSuccessor) next = current; else current?.Decoder.Dispose();
            current = restored;
        }
        else if (!keepSuccessor) { next?.Decoder.Dispose(); next = null; }
        current.Decoder.Seek(state.Frame); next?.Decoder.Seek(0);
        fading = false; fadePosition = fadeFrames = 0; scanCursorQuarters = state.QuarterFrame;
        if (UsesProcessor) StartScanProcessor(state.Frame);
        ResetBuffers(ProcessorState(state.Id, state.QuarterFrame, current.Length));
    }

    void ResetBuffers(TrackState state)
    {
        lock (bufferGate)
        {
            while (ready.TryDequeue(out var old)) pool.Push(old.Samples);
            bufferedFrames = 0; terminal = false; submittedFrames = 0;
            segmentStart = segmentCount = 0; submittedState = state;
            audioGeneration++;
            spectrum?.Reset(spectrumTap != null, spectrumEpoch, audioGeneration, 0);
            musicGain.Reset();
            bass.Reset();
        }
    }

    public void Prefill()
    {
        var until = Environment.TickCount64 + 10000;
        wake.Set();
        while (BufferedFrames < BlockFrames * 4 && !terminal && failure == null)
        {
            if (Environment.TickCount64 >= until) throw new TimeoutException("The Music decoder did not produce audio in time.");
            Thread.Sleep(1);
        }
        if (failure != null) throw new InvalidOperationException("Audio decoding failed.", failure);
    }

    void Work()
    {
        try
        {
            while (!quitting)
            {
                while (commands.TryTake(out var command)) command();
                if (quitting) break;
                if (current != null && !terminal && failure == null && BufferedBlocks < Capacity)
                {
                    try { Produce(); } catch (Exception e) { failure = e; terminal = true; }
                }
                else wake.WaitOne();
            }
        }
        finally { current?.Decoder.Dispose(); next?.Decoder.Dispose(); }
    }

    void Produce()
    {
        if (current == null) return;
        if (UsesProcessor) { ProduceScan(); return; }
        var decoder = current.Decoder;
        long remaining = Math.Max(0, decoder.Length - decoder.Position);
        if (remaining == 0) { Advance(); return; }
        long overlap = enabled && overlapSeconds > 0 && next != null
            ? Math.Min((long)Math.Round(overlapSeconds * Rate), Math.Min(decoder.Length / 2, next.Decoder.Length / 2)) : 0;
        if (!fading && overlap > 0 && remaining <= overlap)
        {
            // The queued decoder is already positioned at its beginning.
            fading = true; fadeFrames = remaining; fadePosition = 0;
        }
        int frames = (int)Math.Min(BlockFrames, remaining);
        if (!fading && overlap > 0) frames = (int)Math.Min(frames, remaining - overlap);
        if (fading) frames = (int)Math.Min(frames, fadeFrames - fadePosition);
        long start = decoder.Position;
        int got = decoder.Read(a, 0, frames);
        if (got == 0) { Advance(); return; }
        int incoming = fading ? next!.Decoder.Read(b, 0, got) : 0;
        float[] result;
        lock (bufferGate) result = pool.Pop();
        for (int f = 0; f < got; f++)
        {
            float gain = fading ? (float)((double)(fadePosition + f) / Math.Max(1, fadeFrames - 1)) : 0;
            int i = f * 2;
            result[i] = a[i] * (1 - gain) + (f < incoming ? b[i] * gain : 0);
            result[i + 1] = a[i + 1] * (1 - gain) + (f < incoming ? b[i + 1] * gain : 0);
        }
        bool processedBass = bass.Process(result, 0, got);
        var block = new Block(result, got, new(current.Id, start, decoder.Length, fading, false), processedBass);
        if (fading) fadePosition += got;
        lock (bufferGate) { ready.Enqueue(block); bufferedFrames += got; }
    }

    void ProduceScan()
    {
        if (current == null || scanProcessor == null || scanInput == null) return;
        long start = scanCursorQuarters;
        int got;
        while ((got = scanProcessor.ReceiveSamples(a, BlockFrames)) == 0)
        {
            if (scanInputEnded)
            {
                if (scanRate > 0 && next != null)
                {
                    current.Decoder.Dispose(); current = next; next = null; current.Decoder.Seek(0);
                    scanCursorQuarters = 0; StartScanProcessor(0); return;
                }
                terminal = true; return;
            }
            int input;
            if (scanRate > 0) input = current.Decoder.Read(scanInput, 0, scanInput.Length / 2);
            else
            {
                if (reverseOffset == reverseFrames)
                {
                    reverseFrames = (int)Math.Min(reverseWindow!.Length / 2, scanInputCursor);
                    reverseOffset = 0;
                    if (reverseFrames > 0)
                    {
                        long begin = scanInputCursor - reverseFrames; current.Decoder.Seek(begin);
                        reverseFrames = current.Decoder.Read(reverseWindow, 0, reverseFrames); reverseOffset = 0;
                    }
                }
                input = Math.Min(scanInput.Length / 2, reverseFrames - reverseOffset);
                for (int f = 0; f < input; f++)
                {
                    int from = (reverseFrames - reverseOffset - f - 1) * 2;
                    scanInput[f * 2] = reverseWindow![from]; scanInput[f * 2 + 1] = reverseWindow[from + 1];
                }
                reverseOffset += input; scanInputCursor = Math.Max(0, scanInputCursor - input);
            }
            if (input > 0) scanProcessor.PutSamples(scanInput, input);
            else { scanInputEnded = true; scanProcessor.Flush(); }
        }
        scanCursorQuarters = Math.Clamp(scanCursorQuarters + got * (long)EffectiveStepQuarters, 0, current.Length * 4);
        float[] result;
        lock (bufferGate) result = pool.Pop();
        Array.Copy(a, result, got * 2);
        bool processedBass = bass.Process(result, 0, got);
        lock (bufferGate)
        {
            ready.Enqueue(new Block(result, got, ProcessorState(current.Id, start, current.Length), processedBass));
            bufferedFrames += got;
        }
    }

    void Advance()
    {
        if (next == null) { terminal = true; return; }
        current!.Decoder.Dispose(); current = next; next = null;
        fading = false; fadePosition = fadeFrames = 0;
        // Incoming Position is already the amount heard during overlap.
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if ((count & 1) != 0 || offset < 0 || count < 0 || offset + count > buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
        int wanted = count / 2, written = 0;
        float gain = Volatile.Read(ref volume);
        bool boost, wet = false;
        int futureFrames = 0;
        long tapStart, tapGeneration;
        lock (bufferGate)
        {
            tapStart = submittedFrames; tapGeneration = audioGeneration;
            while (written < wanted && ready.TryPeek(out var block))
            {
                int take = Math.Min(wanted - written, block.Frames - block.Offset);
                wet |= block.BassProcessed && take > 0;
                var state = block.State.Advance(block.Offset);
                AddSegment(take, state, false);
                Array.Copy(block.Samples, block.Offset * 2, buffer, offset + written * 2, take * 2);
                block.Offset += take; written += take; bufferedFrames -= take;
                submittedState = state.Advance(take);
                if (block.Offset == block.Frames) { ready.Dequeue(); pool.Push(block.Samples); }
            }
            if (written < wanted && !terminal)
            {
                int silence = wanted - written;
                Array.Clear(buffer, offset + written * 2, silence * 2);
                AddSegment(silence, submittedState, true);
                Interlocked.Add(ref underrunFrames, silence); written = wanted;
            }
            // Markers and preview samples describe the SAME already-filtered
            // queue. Peeking never advances the shelf's state.
            int preview = 0;
            foreach (var block in ready)
            {
                int take = Math.Min(musicGain.LookAhead - preview, block.Frames - block.Offset);
                if (take <= 0) break;
                wet |= block.BassProcessed;
                preview += take;
            }
            boost = musicGain.Prepare(gain, Volatile.Read(ref peakProtection), wet);
            if (boost && musicGain.NeedsLookAhead)
            {
                foreach (var block in ready)
                {
                    int take = Math.Min(musicGain.LookAhead - futureFrames, block.Frames - block.Offset);
                    if (take <= 0) break;
                    Array.Copy(block.Samples, block.Offset * 2, musicGain.Future, futureFrames * 2, take * 2);
                    futureFrames += take;
                }
            }
        }
        Volatile.Read(ref spectrumTap)?.Append(buffer, offset, written, tapStart, tapGeneration);
        // Spectrum remains pre-master. Ordinary <= 100% retains its exact
        // accepted multiply/bypass; optional boost never changes queue frames.
        if (boost) musicGain.Apply(buffer, offset, written, futureFrames);
        else if (gain != 1) for (int i = 0; i < written * 2; i++) buffer[offset + i] *= gain;
        wake.Set();
        return written * 2;
    }

    void AddSegment(int frames, TrackState state, bool silence)
    {
        int slot = (segmentStart + segmentCount) % timeline.Length;
        if (segmentCount == timeline.Length) { segmentStart = (segmentStart + 1) % timeline.Length; segmentCount--; }
        timeline[slot] = new Segment(submittedFrames, submittedFrames + frames, state, silence);
        segmentCount++; submittedFrames += frames;
    }

    // Device clock is measured in output frames, not the decoder's read-ahead.
    public TrackState Snapshot(long renderedFrames)
    {
        lock (bufferGate)
        {
            long at = Math.Clamp(renderedFrames, 0, submittedFrames);
            for (int i = 0; i < segmentCount; i++)
            {
                var segment = timeline[(segmentStart + i) % timeline.Length];
                if (at < segment.End || i == segmentCount - 1)
                {
                    long delta = segment.Silence ? 0 : Math.Clamp(at - segment.Start, 0, segment.End - segment.Start);
                    var s = segment.State.Advance(delta);
                    return s.WithEnded(terminal && ready.Count == 0 && at >= submittedFrames);
                }
            }
            return submittedState.WithEnded(terminal && ready.Count == 0 && at >= submittedFrames);
        }
    }

    public void Dispose()
    {
        if (quitting) return;
        Volatile.Write(ref spectrumTap, null);
        spectrum?.Reset(false, spectrumEpoch, Interlocked.Increment(ref audioGeneration), 0);
        quitting = true; wake.Set(); worker.Join(); commands.Dispose(); wake.Dispose();
    }
}
