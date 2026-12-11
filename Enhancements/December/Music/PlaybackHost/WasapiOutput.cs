using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
namespace ZuneMusic;

// Default-device changes retain unheard post-gain PCM and the same mixer.
// Decoders, crossfade, queue, gain and spectrum are never restarted/replanned.
internal sealed class WasapiOutput : IDisposable
{
    public static int DefaultMixRate()
    {
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
        using var audio = endpoint.AudioClient; return audio.MixFormat.SampleRate;
    }
    readonly BufferedMixer source;
    readonly IAudioEndpointFactory factory;
    readonly IEndpointNotifications notifications;
    readonly EventWaitHandle audioEvent = new(false, EventResetMode.AutoReset);
    readonly AutoResetEvent commandEvent = new(false);
    readonly BlockingCollection<Action> commands = new();
    readonly Thread thread;
    readonly object clockGate = new();
    readonly PlaybackHistory history;
    IAudioEndpoint? endpoint;
    float[] scratch;
    volatile bool quitting, running;
    bool wantedPlaying, drain;
    long clockBase, lastHeard, finalRendered, replayFrame, replayUntil;
    int deviceChange, forceChange, handoffs;
    string? activeId;
    Exception? error;
    public Exception? Error => error;
    internal string? EndpointId => Volatile.Read(ref activeId);
    internal int Handoffs => Volatile.Read(ref handoffs);
    public WasapiOutput(BufferedMixer source) : this(source, new WindowsAudioEndpointFactory(), new WindowsEndpointNotifications()) { }
    internal WasapiOutput(BufferedMixer source, IAudioEndpointFactory factory, IEndpointNotifications notifications)
    {
        this.source = source; this.factory = factory; this.notifications = notifications;
        try
        {
            notifications.Start(DeviceChanged);
            string id = factory.DefaultId() ?? throw new InvalidOperationException("No default Music output device is available.");
            endpoint = factory.Open(id, source.WaveFormat, audioEvent); activeId = endpoint.Id;
            history = new PlaybackHistory(checked(endpoint.Capacity * 2)); scratch = new float[checked(endpoint.Capacity * 2)];
            thread = new Thread(Run) { IsBackground = true, Name = "Zune Music WASAPI events", Priority = ThreadPriority.AboveNormal };
            // One startup recheck closes registration/open races. All later
            // device queries are triggered by an event or explicit command.
            deviceChange = 1; thread.Start();
        }
        catch
        {
            try { notifications.Dispose(); } catch { }
            try { endpoint?.Dispose(); } catch { }
            try { factory.Dispose(); } catch { }
            audioEvent.Dispose(); commandEvent.Dispose(); commands.Dispose(); throw;
        }
    }
    static bool Invalidated(Exception e) => e is COMException && (uint)e.HResult is 0x88890004 or 0x88890026;
    void DeviceChanged(string? id, bool force)
    {
        if (quitting || (id != null && !String.Equals(id, Volatile.Read(ref activeId), StringComparison.Ordinal))) return;
        if (force) Interlocked.Exchange(ref forceChange, 1);
        Interlocked.Exchange(ref deviceChange, 1);
        try { commandEvent.Set(); } catch (ObjectDisposedException) { }
    }
    void Invoke(Action action)
    {
        if (quitting) throw new ObjectDisposedException(nameof(WasapiOutput));
        if (error != null) throw new InvalidOperationException("The Music audio output has stopped.", error);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(() =>
        {
            try
            {
                if (error != null || quitting) throw new InvalidOperationException("The Music audio output is unavailable.", error);
                action(); complete.TrySetResult();
            }
            catch (Exception e) { complete.TrySetException(e); }
        });
        commandEvent.Set(); complete.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    public void Pause() => Invoke(() =>
    {
        wantedPlaying = false;
        lock (clockGate)
        {
            try { if (running) endpoint?.Stop(); } catch (Exception e) when (Invalidated(e)) { DeviceChanged(null, true); }
            running = false; CaptureClock();
        }
    });
    public void Play() => Invoke(() =>
    {
        wantedPlaying = true;
        if (endpoint == null) DeviceChanged(null, false);
        else if (!running)
        {
            try
            {
                if (!drain) Fill();
                lock (clockGate) { endpoint.Start(); running = true; }
            }
            catch (Exception e) when (Invalidated(e)) { running = false; DeviceChanged(null, true); }
        }
    });
    public void Reset() => Invoke(() =>
    {
        lock (clockGate)
        {
            try { if (running) endpoint?.Stop(); endpoint?.Reset(); }
            catch (Exception e) when (Invalidated(e)) { DeviceChanged(null, true); }
            running = false;
            clockBase = lastHeard = finalRendered = replayFrame = replayUntil = 0; history.Reset();
        }
        drain = false;
    });
    long CaptureClock(bool notify = true)
    {
        if (finalRendered > 0) return finalRendered;
        if (endpoint != null)
        {
            try { lastHeard = Math.Clamp(clockBase + endpoint.ClockFrames, lastHeard, history.End); }
            catch (Exception e) when (Invalidated(e)) { if (notify) DeviceChanged(null, true); }
        }
        return lastHeard;
    }
    public long RenderedFrames { get { lock (clockGate) return CaptureClock(); } }

    void ChangeEndpoint(bool force)
    {
        string? desired = factory.DefaultId();
        if (!force && String.Equals(desired, activeId, StringComparison.Ordinal)) return;
        // Initialize the new stream while a healthy old stream keeps playing.
        IAudioEndpoint? replacement = null;
        try { if (desired != null) replacement = factory.Open(desired, source.WaveFormat, audioEvent); }
        catch (Exception e) when (Invalidated(e)) { /* Wait for the next actual device notification. */ }
        IAudioEndpoint? old;
        try
        {
            lock (clockGate)
            {
                old = endpoint;
                if (old != null)
                {
                    try { old.Stop(); } catch (Exception e) when (Invalidated(e)) { }
                    CaptureClock(false);
                }
                long heard = Math.Clamp(lastHeard, history.Start, history.End);
                replayFrame = heard; replayUntil = history.End;
                clockBase = lastHeard = heard; finalRendered = 0; running = false; drain = false;
                if (replacement != null)
                {
                    history.EnsureCapacity(checked(replacement.Capacity * 2));
                    if (scratch.Length < replacement.Capacity * 2) scratch = new float[checked(replacement.Capacity * 2)];
                }
                endpoint = replacement; Volatile.Write(ref activeId, replacement?.Id); replacement = null;
            }
        }
        catch { replacement?.Dispose(); throw; }
        old?.Dispose(); Interlocked.Increment(ref handoffs);
        if (wantedPlaying && endpoint != null)
        {
            try
            {
                Fill();
                lock (clockGate)
                {
                    if (!drain || endpoint.Padding > 0) { endpoint.Start(); running = true; }
                    else finalRendered = history.End;
                }
            }
            catch (Exception e) when (Invalidated(e)) { running = false; DeviceChanged(null, true); }
        }
    }
    void Run()
    {
        WaitHandle[] handles = [commandEvent, audioEvent];
        try
        {
            while (!quitting)
            {
                while (commands.TryTake(out var command)) command();
                if (quitting) break;
                if (Interlocked.Exchange(ref deviceChange, 0) != 0) ChangeEndpoint(Interlocked.Exchange(ref forceChange, 0) != 0);
                if (running && endpoint != null)
                {
                    try
                    {
                        if (drain && endpoint.Padding == 0)
                        {
                            lock (clockGate) { finalRendered = history.End; endpoint.Stop(); running = false; }
                        }
                        else if (!drain) Fill();
                    }
                    catch (Exception e) when (Invalidated(e)) { DeviceChanged(null, true); }
                }
                WaitHandle.WaitAny(handles, 250);
            }
        }
        catch (Exception e) { error = e; }
        finally
        {
            lock (clockGate) { try { endpoint?.Stop(); } catch { } running = false; }
            while (commands.TryTake(out var pending)) pending();
        }
    }
    void Fill()
    {
        if (endpoint == null) return;
        lock (clockGate) CaptureClock();
        int available = endpoint.Capacity - endpoint.Padding;
        if (available <= 0) return;
        int replayed = (int)Math.Min(available, replayUntil - replayFrame);
        if (replayed > 0) { history.Copy(replayFrame, scratch, 0, replayed); replayFrame += replayed; }
        int samples = available > replayed ? source.Read(scratch, replayed * 2, (available - replayed) * 2) : 0;
        int fresh = samples / 2, frames = replayed + fresh;
        if (frames == 0) { drain = true; return; }
        history.Append(scratch, replayed * 2, fresh);
        endpoint.Write(scratch, frames);
    }
    public void Dispose()
    {
        if (quitting) return;
        quitting = true;
        Exception? first = null;
        void Release(Action action) { try { action(); } catch (Exception e) { first ??= e; } }
        Release(notifications.Dispose);
        commandEvent.Set(); thread.Join();
        if (endpoint != null) Release(endpoint.Dispose);
        Release(factory.Dispose); Release(audioEvent.Dispose); Release(commandEvent.Dispose); Release(commands.Dispose);
        if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}
