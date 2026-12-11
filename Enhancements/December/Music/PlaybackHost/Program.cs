using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ZuneMusic;

internal static class Program
{
    static readonly object gate = new(), stdout = new();
    static BufferedMixer? mixer;
    static WasapiOutput? output;
    static volatile bool quitting;
    static bool paused = true;
    static int rate = 1;
    static int parent;
    static bool spectrumWanted;
    static bool peakProtection = true;
    // Null is the initial off state: no product filter defaults are implied.
    // Like peakProtection, the last accepted optional state survives Stop/LOAD.
    static BassCommand? bass;
    static long spectrumEpoch, spectrumSerial;
    static AutoResetEvent? spectrumWake;
    static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    static int Int(string value) => int.Parse(value, CultureInfo.InvariantCulture);
    static double Num(string value) => double.Parse(value, CultureInfo.InvariantCulture);
    static string Number(double value) => value.ToString("F8", CultureInfo.InvariantCulture);
    static void Say(string value) { lock (stdout) { Console.WriteLine(value); Console.Out.Flush(); } }
    static string ErrorText(Exception error) => Convert.ToBase64String(Encoding.UTF8.GetBytes(error.GetBaseException().Message));
    static void Stop()
    {
        output?.Dispose(); output = null;
        mixer?.Dispose(); mixer = null; paused = true; rate = 1;
        spectrumWake?.Set();
    }
    static void SetPaused(bool value)
    {
        paused = value;
        if (value) output?.Pause(); else output?.Play();
    }
    static void Seek(int id, double position)
    {
        if (mixer == null) return;
        output?.Reset(); mixer.Seek(id, position);
        if (!paused) output?.Play();
    }
    // Called only by the control/decoder worker, never by the device read path.
    static TrackState StopAndGetHeard()
    {
        output?.Pause();
        var heard = mixer!.Snapshot(output?.RenderedFrames ?? 0);
        output?.Reset();
        return heard;
    }
    static TrackState GetHeard() => mixer!.Snapshot(output?.RenderedFrames ?? 0);
    static void ConfigureSpectrumSafely()
    {
        try { mixer?.SetSpectrum(spectrumWanted, spectrumEpoch); }
        catch
        {
            spectrumWanted = false;
            try { mixer?.SetSpectrum(false, spectrumEpoch); } catch { }
        }
        spectrumWake?.Set();
    }
    static void Receive(string line)
    {
        string[] a = line.Split('|');
        switch (a[0])
        {
            case "LOAD":
                Stop(); mixer = new BufferedMixer(WasapiOutput.DefaultMixRate());
                // A different endpoint rate can make a previously valid shelf
                // exceed Nyquist. Keep that request, but leave this mixer off.
                // Configure before Load: its worker may produce immediately.
                if (bass != null && bass.Parameters.Frequency < mixer.Rate / 2f)
                    mixer.SetBass(bass.Parameters);
                double duration = mixer.Load(Int(a[1]), Decode(a[2]));
                mixer.SetPeakProtection(peakProtection);
                ConfigureSpectrumSafely();
                mixer.Configure(true, Num(a[3])); mixer.Prefill();
                Say("READY|" + a[1] + "|" + Number(duration)); break;
            case "GO":
                if (mixer == null) break;
                Seek(Int(a[1]), Num(a[2])); mixer.SetVolume((float)Num(a[4]));
                output ??= new WasapiOutput(mixer);
                SetPaused(a[3] == "1"); Say("ACTIVE|" + a[1]); break;
            case "QUEUE":
                if (mixer == null) break;
                try
                {
                    bool replanned = mixer.QueueAfter(Int(a[1]), Int(a[2]), a[2] == "-1" ? null : Decode(a[3]), StopAndGetHeard);
                    if (replanned && !paused) output?.Play();
                }
                catch (QueuePreparationException e)
                {
                    // Failed replacement can have reset the actual device while
                    // canceling old speculative audio. Resume the heard track
                    // after prefill, but retain a real user pause.
                    if (e.Replanned && !paused) output?.Play();
                    Say("QUEUEERROR|" + a[2] + "|" + ErrorText(e));
                }
                break;
            case "STATE":
                if (mixer == null) break;
                mixer.SetVolume((float)Num(a[2])); mixer.Configure(a[3] == "1", Num(a[4]), StopAndGetHeard, GetHeard);
                SetPaused(a[1] == "1"); break;
            case "PAUSE": SetPaused(a[1] == "1"); break;
            case "PEAK_PROTECTION":
                // A malformed optional setting retains the current policy and
                // cannot stop an otherwise healthy audio session.
                if (a.Length != 2 || a[1] is not ("0" or "1")) break;
                peakProtection = a[1] == "1"; mixer?.SetPeakProtection(peakProtection); break;
            case "BASS":
                // Parse every field before touching the healthy session or its
                // saved-in-process policy. Optional malformed input is ignored.
                if (!BassCommand.TryParse(a, mixer?.Rate, out var requestedBass)) break;
                try
                {
                    mixer?.SetBass(requestedBass!.Parameters);
                    bass = requestedBass;
                }
                catch (ArgumentException) { /* Retain the previous optional state. */ }
                break;
            case "SPECTRUM":
                try
                {
                    long epoch = long.Parse(a[1], CultureInfo.InvariantCulture);
                    if (epoch < spectrumEpoch) break;
                    spectrumEpoch = epoch; spectrumWanted = a[2] == "1";
                }
                catch { spectrumWanted = false; }
                ConfigureSpectrumSafely();
                break;
            case "TEMPO":
                if (mixer == null) break;
                double tempo = Num(a[1]);
                BufferedMixer.ValidateTempo(tempo);
                if (mixer.Tempo == tempo) break;
                var tempoHeard = StopAndGetHeard();
                mixer.SetTempo(tempo, tempoHeard);
                if (!paused) output?.Play();
                break;
            case "RATE":
                if (mixer == null) break;
                int requested = Int(a[1]);
                if (requested == rate) break;
                if (requested is not (1 or 5 or -5)) throw new NotSupportedException("Unsupported Music scan rate.");
                var heard = mixer.Snapshot(output?.RenderedFrames ?? 0);
                output?.Reset(); mixer.SetRate(requested, heard.Id, heard.SourceSeconds(mixer.Rate));
                rate = requested;
                if (!paused) output?.Play();
                break;
            case "SEEK": Seek(Int(a[1]), Num(a[2])); break;
            case "QUIT": quitting = true; break;
            default: throw new InvalidDataException("Unknown Music bridge message.");
        }
    }
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--bass-mixer-test") return BassMixerQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--tempo-test") return TempoQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--endpoint-test") return EndpointQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--peak-test") return PeakQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--gain-test") return GainQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--spectrum-test") return SpectrumQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--decoder-diagnostic") return DecoderDiagnostic.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--reader-regression") return ReaderRegression.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--real-file-audit") return RealFileAudit.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--mono-overlap-test") return MonoOverlapQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--failed-queue-test") return FailedQueueQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--music-metadata") return MetadataProbe.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--format-test") return FormatQualification.Run(args.Skip(1).ToArray());
        if (args.Length > 0 && args[0] == "--self-test") return Qualification.Run(args.Skip(1).ToArray());
        if (args.Length != 2 || args[0] != "--parent" || !int.TryParse(args[1], out parent)) return 2;
        var reporter = new Thread(() =>
        {
            while (!quitting)
            {
                try
                {
                    using var process = Process.GetProcessById(parent);
                    if (process.HasExited) { Environment.Exit(0); return; }
                    lock (gate)
                    {
                        if (output?.Error != null) throw output.Error;
                        if (mixer?.Failure != null) throw mixer.Failure;
                        if (mixer != null)
                        {
                            var state = mixer.Snapshot(output?.RenderedFrames ?? 0);
                            Say("POS|" + state.Id + "|" + Number(state.SourceSeconds(mixer.Rate)) + "|" +
                                (state.Fading ? "1" : "0") + "|" + (state.Ended ? "1" : "0") + "|" + Number(state.Length / (double)mixer.Rate) + "|" + mixer.UnderrunFrames);
                        }
                        else Say("IDLE");
                    }
                }
                catch (Exception e) { Say("ERROR|" + ErrorText(e)); quitting = true; break; }
                Thread.Sleep(100);
            }
        }) { IsBackground = true, Name = "Zune Music bridge status" };
        reporter.Start();
        spectrumWake = new AutoResetEvent(false);
        var spectrumReporter = new Thread(() =>
        {
            byte[] bytes = new byte[512 * sizeof(float)];
            while (!quitting)
            {
                bool subscribed = false;
                try
                {
                    BufferedMixer? source; SpectrumAnalysis? analysis; long heard = 0; bool zero = false;
                    lock (gate)
                    {
                        source = mixer; analysis = source?.Spectrum;
                        subscribed = analysis != null;
                        if (analysis != null)
                        {
                            heard = Math.Min(output?.RenderedFrames ?? 0, source!.SubmittedFrames);
                            zero = paused || source.Snapshot(heard).Ended;
                        }
                    }
                    if (source != null && analysis != null && analysis.TryBuild(heard, zero, out var frame))
                    {
                        Buffer.BlockCopy(frame.Values, 0, bytes, 0, bytes.Length);
                        string payload = Convert.ToBase64String(bytes);
                        lock (gate)
                        {
                            if (ReferenceEquals(source, mixer) && ReferenceEquals(analysis, source.Spectrum) && analysis.IsCurrent(frame))
                                Say("SPECTRUM|" + frame.Epoch + "|" + frame.RenderedFrame + "|" + frame.Rate + "|" + Interlocked.Increment(ref spectrumSerial) + "|" + payload);
                        }
                    }
                }
                catch { /* Optional visual analysis must not stop Music. */ }
                spectrumWake.WaitOne(subscribed ? 40 : Timeout.Infinite);
            }
        }) { IsBackground = true, Name = "Zune Music optional spectrum" };
        spectrumReporter.Start();
        try
        {
            string? line;
            while (!quitting && (line = Console.ReadLine()) != null)
            {
                try { lock (gate) Receive(line); }
                catch (Exception e) { lock (gate) Stop(); Say("ERROR|" + ErrorText(e)); }
            }
        }
        finally { quitting = true; lock (gate) Stop(); }
        return 0;
    }
}
