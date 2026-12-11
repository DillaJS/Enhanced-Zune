using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using EnhancedZune.NextSetup;

namespace EnhancedZune.CombinedSetup {
 static class RadioDefaults {
  const string RadioKey = @"Software\Microsoft\Zune\Radio";
  const string DefaultArt = "res://ZuneShellResources!NoArt.MetaData.Big.png";
  const string Pending = "EnhancedZuneDefaultsPending";
  const string Draft = "EnhancedZuneDefaultBeingSaved";

  internal sealed class Station {
   public string name { get; set; }
   public string url { get; set; }
  }

  internal sealed class Presets {
   public Station[] legacyPresets { get; set; }
   public Station[] defaultPresets { get; set; }
  }

  internal static Presets Load() {
   using (var reader = new StreamReader(Program.Resource("RadioPresets.json"))) {
    var presets = new JavaScriptSerializer().Deserialize<Presets>(reader.ReadToEnd());
    if (presets.legacyPresets.Length != 3 || presets.defaultPresets.Length != 4)
     throw new InvalidDataException("Setup's Radio preset list is incomplete.");
    return presets;
   }
  }

  internal static void Apply(Context context, bool freshInstall, Action<string> log) {
   using (var user = Registry.Users.OpenSubKey(context.UserSid, true)) {
    if (user == null) throw new IOException("Setup could not open the original Windows account's Radio settings.");
    using (var radio = freshInstall ? user.CreateSubKey(RadioKey) : user.OpenSubKey(RadioKey, true)) {
     if (radio != null) Apply(radio, Load(), freshInstall, log);
    }
   }
  }

  internal static void Apply(RegistryKey radio, Presets presets, bool freshInstall, Action<string> log) {
   string[] names = radio.GetSubKeyNames();
   var retired = presets.legacyPresets.Where(station => IsRetired(radio, station)).ToArray();
   if (retired.Length == 0 && !(freshInstall && names.Length == 0) && !Equals(radio.GetValue(Pending), 1)) return;

   // The marker lets setup finish an interrupted write, even on a clean profile
   // where Microsoft setup created no original stations.
   radio.SetValue(Pending, 1, RegistryValueKind.DWord);
   var draft = radio.GetValue(Draft) as string;
   if (!String.IsNullOrEmpty(draft) && IsUnfinishedPreset(radio, draft))
    radio.DeleteSubKey(draft, false);
   radio.DeleteValue(Draft, false);

   foreach (var station in presets.defaultPresets) {
    if (radio.GetSubKeyNames().Any(name => SourceMatches(radio, name, station.url))) continue;
    string nameToSave = station.name;
    for (int suffix = 2; radio.GetSubKeyNames().Contains(nameToSave, StringComparer.OrdinalIgnoreCase); suffix++)
     nameToSave = station.name + " (" + suffix + ")";
    radio.SetValue(Draft, nameToSave, RegistryValueKind.String);
    using (var key = radio.CreateSubKey(nameToSave)) {
     key.SetValue("Image", DefaultArt, RegistryValueKind.String);
     key.SetValue("SourceURL", station.url, RegistryValueKind.String);
    }
    if (!SourceMatches(radio, nameToSave, station.url))
     throw new IOException("Windows could not confirm the saved Radio preset " + station.name + ".");
    radio.DeleteValue(Draft, false);
   }
   foreach (var station in retired)
    if (IsRetired(radio, station)) radio.DeleteSubKey(station.name, false);
   radio.DeleteValue(Pending, false);
   log("Setup verified the four default Radio streams.");
  }

  static bool IsUnfinishedPreset(RegistryKey radio, string name) {
   if (name.IndexOf('\\') >= 0) return false;
   using (var key = radio.OpenSubKey(name)) {
    if (key == null || key.SubKeyCount != 0) return false;
    var values = key.GetValueNames();
    return values.Length == 0 || (values.Length == 1 && Equals(key.GetValue("Image"), DefaultArt));
   }
  }

  static bool IsRetired(RegistryKey radio, Station station) {
   using (var key = radio.OpenSubKey(station.name)) {
    if (key == null || key.SubKeyCount != 0) return false;
    string[] names = key.GetValueNames();
    if (names.Contains(""))
     return InitialPreferences.IsExactStockStation(
      new FirstRunPreferenceJournal.UserRegistry(radio), station.name, station.name);
    return names.All(name => name.Equals("SourceURL", StringComparison.OrdinalIgnoreCase)
                          || name.Equals("Image", StringComparison.OrdinalIgnoreCase))
     && String.Equals(key.GetValue("SourceURL") as string, station.url, StringComparison.Ordinal);
   }
  }

  static bool SourceMatches(RegistryKey radio, string name, string url) {
   using (var key = radio.OpenSubKey(name))
    return key != null && String.Equals(key.GetValue("SourceURL") as string, url, StringComparison.Ordinal);
  }
 }
}
