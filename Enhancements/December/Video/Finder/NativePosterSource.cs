using System;
namespace EnhancedZune.VideoInfo {
 internal static class NativePosterSource {
  // Iris file resources split at :// and pass the remaining text to the Windows file loader.
  // Its native form is file:// plus a raw Windows path, matching the existing local artist-photo loader.
  internal static string ForNative(string source){
   if(String.IsNullOrEmpty(source))return null;
   Uri uri;if(!Uri.TryCreate(source,UriKind.Absolute,out uri)||!uri.IsFile)throw new ArgumentException("A local cached poster is required.");
   return "file://"+uri.LocalPath;
  }
 }
}
