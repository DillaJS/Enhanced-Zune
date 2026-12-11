using System.Diagnostics;using System.Reflection;using System.Security.Cryptography;using System.Text;using System.Text.Json;using NAudio.Wave;
namespace ZuneMusic;
internal static class PeakQualification
{
 const int Rate=48000,Ramp=480;
 static void Check(bool value,string message){if(!value)throw new InvalidDataException(message);}
 static string Hash(float[] input)=>Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(input.AsSpan())));
 static float[] Tone(int frames,double hz,float amplitude){float[] data=new float[frames*2];for(int i=0;i<frames;i++){data[i*2]=(float)(amplitude*Math.Cos(2*Math.PI*hz*i/Rate));data[i*2+1]=data[i*2]*.5f;}return data;}
 static void Piece(MusicGain stage,float[] original,float[] output,int start,int frames,float gain,bool protect)
 {
  for(int at=start;at<start+frames;at+=127){int count=Math.Min(127,start+frames-at),future=Math.Min(stage.LookAhead,original.Length/2-at-count);Array.Copy(original,(at+count)*2,stage.Future,0,future*2);if(stage.Prepare(gain,protect))stage.Apply(output,at*2,count,future);else if(gain!=1)for(int n=at*2;n<(at+count)*2;n++)output[n]*=gain;}
 }
 static float[] Render(float[] source,float gain,bool protect,out MusicGain stage){stage=new(Rate);float[] data=(float[])source.Clone();Piece(stage,source,data,0,data.Length/2,gain,protect);return data;}
 static float CoefficientStep(float[] source,float[] output,int start,int count)
 {
  float max=0,previous=output[(start-1)*2]/source[(start-1)*2];int previousFrame=start-1;
  for(int i=start;i<start+count;i++){if(Math.Abs(source[i*2])<.01f)continue;float value=output[i*2]/source[i*2];max=Math.Max(max,Math.Abs(value-previous)/(i-previousFrame));previous=value;previousFrame=i;}return max;
 }
 static void Wave(string path,float[] source){using var wave=new WaveFileWriter(path,WaveFormat.CreateIeeeFloatWaveFormat(Rate,2));wave.WriteSamples(source,0,source.Length);}
 static (float[] Samples,List<TrackState> States) Mixed(string a,string b,bool protection,bool toggle)
 {
  using var mixer=new BufferedMixer(Rate);mixer.Load(71,a);mixer.Configure(true,.5);mixer.QueueAfter(71,72,b);mixer.SetVolume(2);mixer.SetPeakProtection(protection);var result=new List<float>();var states=new List<TrackState>();float[] buffer=new float[1022];int submitted=0;
  while(true){if(toggle){if(submitted>=Rate*2)mixer.SetPeakProtection(true);else if(submitted>=Rate)mixer.SetPeakProtection(false);}mixer.Prefill();int got=mixer.Read(buffer,0,buffer.Length);if(got==0)break;result.AddRange(buffer.AsSpan(0,got).ToArray());submitted+=got/2;states.Add(mixer.Snapshot(submitted));}return(result.ToArray(),states);
 }
 static void Protocol(string source)
 {
  const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;Type type=typeof(Program);
  void Receive(string line){try{type.GetMethod("Receive",flags)!.Invoke(null,new object[]{line});}catch(TargetInvocationException error){throw error.InnerException!;}}
  BufferedMixer Mixer()=>(BufferedMixer)type.GetField("mixer",flags)!.GetValue(null)!;
  Check((bool)type.GetField("peakProtection",flags)!.GetValue(null)!,"Legacy protocol default is not protection-on.");
  try
  {
   Receive("PEAK_PROTECTION|0");Receive("LOAD|81|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(source))+"|5");
   var mixer=Mixer();mixer.SetVolume(2);mixer.Prefill();float[] data=new float[2048],reference=new float[2048];int got=mixer.Read(data,0,data.Length);
   using(var decoder=new FfmpegDecoder(source,mixer.Rate)){Check(decoder.Read(reference,0,reference.Length/2)*2==got,"Protocol reference frame mismatch.");for(int i=0;i<got;i++)Check(data[i]==reference[i]*2,"Before-LOAD flag was not applied to actual mixer.");}
   long frames=mixer.SubmittedFrames;var before=mixer.Snapshot(0);Receive("PEAK_PROTECTION|1");Check(frames==mixer.SubmittedFrames&&before==mixer.Snapshot(0),"Policy command changed transport state.");
   Receive("PEAK_PROTECTION|0");Receive("PEAK_PROTECTION|malformed");Check(!(bool)type.GetField("peakProtection",flags)!.GetValue(null)!,"Malformed policy changed current value.");
   Receive("LOAD|82|"+Convert.ToBase64String(Encoding.UTF8.GetBytes(source))+"|5");Check(!(bool)typeof(BufferedMixer).GetField("peakProtection",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(Mixer())!,"New LOAD forgot desired peak policy.");
   Check(type.GetField("output",flags)!.GetValue(null)==null,"Protocol proof unexpectedly initialized audio output.");
  }
  finally{type.GetMethod("Stop",flags)!.Invoke(null,null);Receive("PEAK_PROTECTION|1");}
 }
 public static int Run(string[] args)
 {
  if(args.Length!=1)return 2;
  try{
   string output=Path.GetFullPath(args[0]),root=Path.GetDirectoryName(output)!;Directory.CreateDirectory(root);
   float[] loud=Tone(Rate,20,1.3510321f),quiet=Tone(Rate,440,.125f);
   float[] plain=Render(loud,2,false,out var plainStage),safe=Render(loud,2,true,out _),quietOn=Render(quiet,2,true,out _),quietOff=Render(quiet,2,false,out _);
   Check(plain.Where((x,i)=>x!=loud[i]*2).Any()==false&&plain.Max()>2.7f,"Protection-off did not preserve full requested2x float gain.");
   Check(quietOn.SequenceEqual(quietOff)&&quietOn.Where((x,i)=>x!=quiet[i]*2).Any()==false,"Quiet gain changed with the policy.");
   Check(plainStage.ProtectedFrames==0&&!plainStage.NeedsLookAhead&&!plainStage.Prepare(2,false),"Protection-off retained always-on limiter/peek work.");
   Check(Render(loud,1,false,out _).SequenceEqual(loud)&&Render(loud,.5f,false,out _).SequenceEqual(Render(loud,.5f,true,out _)),"Ordinary gain bytes changed with peak policy.");
   var cases=new List<object>();
   foreach(int shift in new[]{0,300,600})
   {
    int on=Rate/4+shift,off=Rate*3/4+shift;float[] source=Tone(Rate,20,1.3510321f),data=(float[])source.Clone();var stage=new MusicGain(Rate);
    Piece(stage,source,data,0,on,2,false);Piece(stage,source,data,on,off-on,2,true);Piece(stage,source,data,off,source.Length/2-off,2,false);
    float onStep=CoefficientStep(source,data,on,Ramp),offStep=CoefficientStep(source,data,off,Ramp);
    float settled=data.AsSpan((on+Ramp)*2,(off-on-Ramp)*2).ToArray().Max(x=>Math.Abs(x));
    Check(onStep<.008f&&offStep<.008f,"Low-frequency policy toggle introduced an abrupt gain cut: "+shift+" / "+onStep+" / "+offStep);
    Check(settled<=MusicGain.Ceiling+.000001f,"Protection failed its ceiling after the10ms transition.");
    Check(data.AsSpan((off+Ramp)*2).ToArray().Where((x,i)=>x!=source[(off+Ramp)*2+i]*2).Any()==false,"Protection-off toggle did not settle to exact full gain.");
    Check(data.Where((x,i)=>(i&1)==1).Select((x,i)=>Math.Abs(x-data[i*2]*.5f)).Max()<.000001f,"Policy transition changed stereo balance.");
    cases.Add(new{shift,onCoefficientMaximumStep=onStep,offCoefficientMaximumStep=offStep,postTransitionPeak=settled});
   }
   // A source transient at the exact enable point must not cause a hard gain
   // cut. The pre-existing overloaded output fades into the protected scalar.
   float[] pulse=Enumerable.Repeat(.125f,Rate*2).ToArray();pulse[12000*2]=1.351f;pulse[12000*2+1]=.6755f;float[] pulsed=(float[])pulse.Clone();var transient=new MusicGain(Rate);
   Piece(transient,pulse,pulsed,0,12000,2,false);Piece(transient,pulse,pulsed,12000,Rate-12000,2,true);float firstScalar=pulsed[24000]/pulse[24000];
   Check(Math.Abs(firstScalar-2)<.0042f&&pulsed.AsSpan((12000+Ramp)*2).ToArray().Max(x=>Math.Abs(x))<=MusicGain.Ceiling+.000001f,"Transient enable was abrupt or failed to settle.");
   var ramp=new MusicGain(Rate);float[] rampSource=Tone(4800,20,.125f),ramped=(float[])rampSource.Clone();ramp.Prepare(1,false);Piece(ramp,rampSource,ramped,0,4800,2,false);Check(ramped[0]/rampSource[0]>1&&ramped[0]/rampSource[0]<1.01f&&ramped[^2]==rampSource[^2]*2,"Unprotected boost lost its requested gain ramp.");Check(!ramp.Prepare(0,false),"Policy-off mute is not immediate.");
   string a=Path.Combine(root,"owned-optional-a.wav"),b=Path.Combine(root,"owned-optional-b.wav");Wave(a,Tone(Rate*2,20,.6f));Wave(b,Tone(Rate*2,880,.6f));
   var baseline=Mixed(a,b,true,false);var toggled=Mixed(a,b,true,true);var offMix=Mixed(a,b,false,false);
   Check(baseline.States.SequenceEqual(toggled.States)&&baseline.States.SequenceEqual(offMix.States)&&baseline.Samples.Length==Rate*7,"Peak policy changed queue identity, clocks or EOF frames.");
   Check(Hash(baseline.Samples)=="7DC89EB9CB87985C939B0787B4EA98BEE0403BF775635B86C0CEEDC0A6F18ACD","DefaultON differs from accepted7AD2 protected overlap bytes.");
   Protocol(a);
   float[] bench=new float[2048];var cheap=new MusicGain(Rate);cheap.Prepare(2,false);var process=Process.GetCurrentProcess();TimeSpan cpu=process.TotalProcessorTime;var timer=new Stopwatch();long allocated=GC.GetAllocatedBytesForCurrentThread();timer.Start();
   for(int pass=0;pass<10000;pass++){Array.Fill(bench,.125f);bool dsp=cheap.Prepare(2,false);if(dsp)throw new InvalidDataException("Off steady unexpectedly enteredDSP.");for(int n=0;n<bench.Length;n++)bench[n]*=2;}
   timer.Stop();allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;cpu=process.TotalProcessorTime-cpu;
   Check(allocated==0,"Unprotected steady gain allocated per block.");
   File.WriteAllText(output,JsonSerializer.Serialize(new{passed=true,noAudioOutputOpened=true,defaultDeviceMixRateQueriedOnly=true,defaultOnBackwardCompatible=true,normalExact=true,offFullLinearGainExact=true,offPeak=plain.Max(x=>Math.Abs(x)),protectedPeak=safe.Max(x=>Math.Abs(x)),quietPolicyEqual=true,offNoLookAheadOrLimiter=true,lowFrequencyTransitions=cases,transientEnableFirstScalar=firstScalar,transitionFrames=Ramp,transitionMilliseconds=10,instantMute=true,offGainRampPreserved=true,queueClockEofStatesExact=true,frames=baseline.Samples.Length/2,protocolBeforeLoadAndReload=true,protocolDoesNotResetState=true,malformedOptionalCommandIsolated=true,defaultOnOverlapSHA256=Hash(baseline.Samples),accepted7AD2OverlapSHA256="7DC89EB9CB87985C939B0787B4EA98BEE0403BF775635B86C0CEEDC0A6F18ACD",benchmarkAudioSeconds=10000*1024.0/Rate,benchmarkCpuSeconds=cpu.TotalSeconds,benchmarkWallSeconds=timer.Elapsed.TotalSeconds,benchmarkAllocatedBytes=allocated,limitation="On-toggle crossfade preserves continuity; peak ceiling is guaranteed after10ms rather than by an abrupt immediate cut. Sample-peak, not true-peak."},new JsonSerializerOptions{WriteIndented=true}));Console.WriteLine("Optional peak policy gain, waveform, toggle and queue checks passed.");return 0;
  }catch(Exception error){Console.Error.WriteLine(error);return 1;}
 }
}
