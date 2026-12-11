using System;using System.IO;using System.Text;using System.Diagnostics;using System.Reflection;using System.Text.RegularExpressions;
namespace EnhancedZune.VideoInfo {
 internal static class FeatureLog {
  static readonly object gate=new object();
  internal static void Error(string phase,Exception error){try{for(int n=0;error!=null&&n<4;n++,error=error.InnerException){string message=(error.Message??"").Replace(Environment.NewLine," ");message=Regex.Replace(message,@"(?i)[a-z]:[\\/][^\r\n]*","[path]");if(message.Length>300)message=message.Substring(0,300);string frames="";StackFrame[] trace=new StackTrace(error,false).GetFrames();if(trace!=null)for(int i=0;i<trace.Length&&i<8;i++){MethodBase method=trace[i].GetMethod();if(method!=null)frames+=(frames.Length==0?"":" > ")+(method.DeclaringType==null?"":method.DeclaringType.FullName+".")+method.Name;}Write(phase+" error="+error.GetType().FullName+" message="+message+" frames="+frames);}}catch{}}
  internal static void Write(string phase){try{lock(gate){string directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"Zune\VideoInfo");Directory.CreateDirectory(directory);string path=Path.Combine(directory,"Diagnostic.log");if(File.Exists(path)&&new FileInfo(path).Length>262144)File.WriteAllText(path,"Log continued."+Environment.NewLine,Encoding.UTF8);File.AppendAllText(path,DateTime.UtcNow.ToString("o")+" "+phase+Environment.NewLine,Encoding.UTF8);}}catch{}}
 }
}
