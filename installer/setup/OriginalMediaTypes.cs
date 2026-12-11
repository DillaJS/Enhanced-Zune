using System;using System.IO;
namespace EnhancedZune {
 public sealed class MediaFile {public string name,sha256;public long size;}
 public sealed class Manifest {public MediaFile[] original_media;}
 public static class Engine {
  public static string Full(string path){return EnhancedZune.NextSetup.CombinedEngine.Full(path);}
  public static void NoLinks(string path){EnhancedZune.NextSetup.CombinedEngine.NoLinks(path);}
 }
}
