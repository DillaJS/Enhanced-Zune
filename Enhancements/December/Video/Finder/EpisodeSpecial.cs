using System;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Iris;
using Microsoft.Win32;

namespace EnhancedZune.VideoInfo {
 public static class EpisodeSpecial {
  public const string Label = "SP";
  const string DefaultKey = @"Software\EnhancedZune\VideoInfo\EpisodeSpecials";
  internal static string RegistryPathForOwnedTests;
  public static event EventHandler Changed;

  static string RegistryPath { get { return RegistryPathForOwnedTests ?? DefaultKey; } }

  internal static bool IsLabel(string value) {
   if (value == null) return false;
   value = value.Trim();
   return value.Length == 2 && (value[0] == 'S' || value[0] == 's') &&
       (value[1] == 'P' || value[1] == 'p');
  }

  static string VideoKey(DataProviderObject video) {
   if (video == null) return null;
   object id = video.GetProperty("LibraryId");
   return id is int && (int)id > 0 ? ((int)id).ToString(CultureInfo.InvariantCulture) : null;
  }

  static string PathKey(DataProviderObject video, string videoKey) {
   string path = VideoInfoEntry.ResolveLocalMoviePath(Int32.Parse(videoKey, CultureInfo.InvariantCulture),
       video.GetProperty("FilePath") as string);
   Uri source;
   if (!Uri.TryCreate(path, UriKind.Absolute, out source) || !source.IsFile) return null;
   using (SHA256 hash = SHA256.Create()) {
    byte[] bytes = Encoding.UTF8.GetBytes(source.LocalPath.Replace('/', '\\').ToUpperInvariant());
    return Convert.ToBase64String(hash.ComputeHash(bytes));
   }
  }

  internal static string GetIdentity(DataProviderObject video) {
   string videoKey = VideoKey(video);
   if (videoKey == null) return null;
   string pathKey = PathKey(video, videoKey);
   return pathKey == null ? null : videoKey + ":" + pathKey;
  }

  public static bool IsSpecial(DataProviderObject video) {
   if (video == null) return false;
   object number = video.GetProperty("EpisodeNumber");
   if (number is int && (int)number != 0) return false;
   string videoKey = VideoKey(video);
   if (videoKey == null) return false;
   try {
    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath)) {
     string stored = key == null ? null : key.GetValue(videoKey) as string;
     return stored != null && String.Equals(stored, PathKey(video, videoKey), StringComparison.Ordinal);
    }
   } catch (IOException) { return false; }
     catch (UnauthorizedAccessException) { return false; }
     catch (SecurityException) { return false; }
  }

  internal static void Mark(string identity, bool special) {
   if (String.IsNullOrEmpty(identity)) {
    if (special) throw new ArgumentException("A local video is required to save SP.");
    return;
   }
   int separator = identity.IndexOf(':');
   string videoKey = identity.Substring(0, separator);
   string pathKey = identity.Substring(separator + 1);
   using (RegistryKey key = special ? Registry.CurrentUser.CreateSubKey(RegistryPath) :
       Registry.CurrentUser.OpenSubKey(RegistryPath, true)) {
    if (key == null) return;
    bool marked = String.Equals(key.GetValue(videoKey) as string, pathKey, StringComparison.Ordinal);
    if (marked == special) return;
    if (special) key.SetValue(videoKey, pathKey, RegistryValueKind.String);
    else key.DeleteValue(videoKey, false);
   }
   EventHandler listeners = Changed;
   if (listeners == null) return;
   foreach (EventHandler listener in listeners.GetInvocationList()) {
    try { listener(null, EventArgs.Empty); }
    catch (Exception error) { FeatureLog.Error("refresh TV specials", error); }
   }
  }
 }
}
