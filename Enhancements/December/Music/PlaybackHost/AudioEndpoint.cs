using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
namespace ZuneMusic;

// Private device boundary for deterministic tests without Windows changes.
internal interface IAudioEndpoint : IDisposable
{
    string Id { get; }
    int Capacity { get; }
    int Padding { get; }
    long ClockFrames { get; }
    void Start();
    void Stop();
    void Reset();
    void Write(float[] samples, int frames);
}
internal interface IAudioEndpointFactory : IDisposable
{
    string? DefaultId();
    IAudioEndpoint Open(string id, WaveFormat format, EventWaitHandle audioEvent);
}
internal interface IEndpointNotifications : IDisposable
{
    void Start(Action<string?, bool> changed);
}
internal sealed class WindowsAudioEndpointFactory : IAudioEndpointFactory
{
    readonly MMDeviceEnumerator enumerator = new();
    public string? DefaultId()
    {
        try { using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console); return device.ID; }
        catch (COMException error) when ((uint)error.HResult == 0x80070490) { return null; }
    }
    public IAudioEndpoint Open(string id, WaveFormat format, EventWaitHandle audioEvent) => new Endpoint(enumerator.GetDevice(id), format, audioEvent);
    public void Dispose() => enumerator.Dispose();
    sealed class Endpoint : IAudioEndpoint
    {
        readonly MMDevice device;
        readonly AudioClient client;
        readonly AudioRenderClient render;
        readonly int rate;
        public string Id { get; }
        public int Capacity { get; }
        public int Padding => client.CurrentPadding;
        public long ClockFrames
        {
            get { var clock = client.AudioClockClient; clock.GetPosition(out ulong position, out _); return (long)(position * (ulong)rate / clock.Frequency); }
        }
        public Endpoint(MMDevice device, WaveFormat format, EventWaitHandle audioEvent)
        {
            this.device = device; Id = device.ID; rate = format.SampleRate; client = device.AudioClient;
            try
            {
                client.Initialize(AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                    100 * 10000L, 0, format, Guid.Empty);
                Capacity = client.BufferSize; client.SetEventHandle(audioEvent.SafeWaitHandle.DangerousGetHandle()); render = client.AudioRenderClient;
            }
            catch { client.Dispose(); device.Dispose(); throw; }
        }
        public void Start() => client.Start();
        public void Stop() => client.Stop();
        public void Reset() => client.Reset();
        public void Write(float[] samples, int frames)
        {
            nint destination = render.GetBuffer(frames);
            Marshal.Copy(samples, 0, destination, frames * 2);
            render.ReleaseBuffer(frames, AudioClientBufferFlags.None);
        }
        public void Dispose() { render.Dispose(); client.Dispose(); device.Dispose(); }
    }
}

// Callbacks signal only: no client teardown, decoding, waits or clock lock.
internal sealed class WindowsEndpointNotifications : IEndpointNotifications, IMMNotificationClient
{
    readonly MMDeviceEnumerator enumerator = new();
    Action<string?, bool>? changed;
    bool registered;
    public void Start(Action<string?, bool> changed)
    { this.changed = changed; enumerator.RegisterEndpointNotificationCallback(this); registered = true; }
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    { if (flow == DataFlow.Render && role == Role.Console) changed?.Invoke(null, false); }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    { if (newState != DeviceState.Active) changed?.Invoke(deviceId, true); else changed?.Invoke(null, false); }
    public void OnDeviceRemoved(string deviceId) => changed?.Invoke(deviceId, true);
    public void OnDeviceAdded(string deviceId) => changed?.Invoke(null, false);
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    public void Dispose()
    {
        changed = null;
        try { if (registered) enumerator.UnregisterEndpointNotificationCallback(this); }
        finally { registered = false; enumerator.Dispose(); }
    }
}
