using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using EnhancedZune.NextSetup;

namespace EnhancedZune.CombinedSetup
{
    internal static class InitialPreferences
    {
        // The bundled stock MSI creates an empty Shell key and these three
        // exact stations before a user opens Zune. Other values count as history.
        private static readonly Dictionary<string, string[]> StockStations =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "107.7 The End", new[] { "http://38.116.147.101:80/KNDD?MSWMExt=.asf", "res://ZuneShellResources!Radio.TheEnd.png" } },
                { "KEXP", new[] { "http://kexp.org/audio/kexp-uncomp.asx", "res://ZuneShellResources!Radio.KEXP.jpg" } },
                { "National Public Radio", new[] { "http://128.208.34.65/multi", "res://ZuneShellResources!Radio.NPR.jpg" } }
            };

        private static readonly string[] EnhancedFiles =
            { "ZuneScalingSettings.dll", "ZuneSmartDj.dll", "ZuneLightMode.dll" };

        // Check before the bundled Microsoft setup touches the user account.
        internal static bool IsFreshProfile(Context context)
        {
            using (var user = Registry.Users.OpenSubKey(context.UserSid))
                return user != null && IsFreshProfile(context, new FirstRunPreferenceJournal.UserRegistry(user));
        }

        internal static bool IsFreshProfile(Context context, FirstRunPreferenceJournal.IStore store)
        {
            return !EnhancedFiles.Any(name => File.Exists(Path.Combine(context.ProgramRoot, name))) &&
                IsUntouchedUserProfile(context, store);
        }

        internal static bool IsUntouchedUserProfile(Context context, FirstRunPreferenceJournal.IStore store,
            ReleaseManifest installedPayload = null)
        {
            string zuneData = Path.Combine(context.UserRoot, @"Microsoft\Zune");
            if ((!String.IsNullOrEmpty(context.CollectionPath) && File.Exists(context.CollectionPath)) ||
                ContainsProfileData(context, zuneData, installedPayload) ||
                !IsEmpty(store, FirstRunPreferenceJournal.EnhancedRoot))
                return false;

            const string root = FirstRunPreferenceJournal.ZuneRoot;
            if (store.ValueNames(root).Length != 0) return false;
            foreach (string child in store.KeyNames(root))
            {
                string path = root + "\\" + child;
                if (String.Equals(child, "Shell", StringComparison.OrdinalIgnoreCase) && IsEmpty(store, path))
                    continue;
                if (String.Equals(child, "Radio", StringComparison.OrdinalIgnoreCase) && HasOnlyStockStations(store, path))
                    continue;
                return false;
            }
            return true;
        }

        private static bool ContainsProfileData(Context context, string zuneData, ReleaseManifest installedPayload)
        {
            if (!Directory.Exists(zuneData)) return false;
            if (installedPayload == null) return Directory.EnumerateFileSystemEntries(zuneData).Any();

            // At the end of Setup the user-scoped payload is already present.
            // Recognize only its verified files and the directories containing them.
            string root = CombinedEngine.Full(zuneData);
            string prefix = root + Path.DirectorySeparatorChar;
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ReleaseFile file in installedPayload.Files.Where(file => file.Scope == "User"))
            {
                string path = CombinedEngine.Full(Path.Combine(context.UserRoot, file.Relative));
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(path, file.SHA256);
                for (string parent = Path.GetDirectoryName(path); parent != null && parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    parent = Path.GetDirectoryName(parent))
                    directories.Add(parent);
            }

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count != 0)
            {
                string directory = pending.Pop();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
                foreach (string child in Directory.EnumerateFileSystemEntries(directory))
                {
                    FileAttributes attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!directories.Contains(child)) return true;
                        pending.Push(child);
                    }
                    else
                    {
                        string expected;
                        if (!files.TryGetValue(child, out expected) ||
                            !String.Equals(CombinedEngine.FileHash(child), expected, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool IsEmpty(FirstRunPreferenceJournal.IStore store, string path)
        {
            return store.KeyNames(path).Length == 0 && store.ValueNames(path).Length == 0;
        }

        private static bool HasOnlyStockStations(FirstRunPreferenceJournal.IStore store, string path)
        {
            return store.ValueNames(path).Length == 0 && store.KeyNames(path).All(
                station => IsExactStockStation(store, path + "\\" + station, station));
        }

        internal static bool IsExactStockStation(FirstRunPreferenceJournal.IStore store, string key, string station)
        {
            string[] original;
            if (!StockStations.TryGetValue(station, out original) || store.KeyNames(key).Length != 0 ||
                !store.Matches(new FirstRunPreferenceJournal.Entry { Path = key, Name = "SourceURL", Text = original[0] }) ||
                !store.Matches(new FirstRunPreferenceJournal.Entry { Path = key, Name = "Image", Text = original[1] }))
                return false;

            // Stock setup can also write a real unnamed REG_SZ with empty data.
            int valueCount = store.ValueNames(key).Length;
            return valueCount == 2 || (valueCount == 3 &&
                store.Matches(new FirstRunPreferenceJournal.Entry { Path = key, Name = "", Text = "" }));
        }

        internal static bool Apply(Context context, string recovery, bool firstRun, bool constrained,
            ReleaseManifest installedPayload, Action<string> log)
        {
            if (context.Testing) return false;
            using (var user = Registry.Users.OpenSubKey(context.UserSid, true))
            {
                if (user == null) throw new IOException("Setup could not open the original Windows account's Zune preferences.");
                bool quickplay;
                using (var overrides = user.OpenSubKey(FirstRunPreferenceJournal.Features + "Override"))
                {
                    object setting = overrides == null ? null : overrides.GetValue("QuickMixLocal");
                    quickplay = !Equals(setting, 0) && !Equals(setting, 1);
                }
                var store = new FirstRunPreferenceJournal.UserRegistry(user);
                bool applyFirstRun = firstRun && IsUntouchedUserProfile(context, store, installedPayload);
                if (firstRun && !applyFirstRun && log != null)
                    log("Kept Zune preferences because new profile data appeared during setup.");
                int written = FirstRunPreferenceJournal.Apply(context, recovery, store,
                    FirstRunPreferenceJournal.Desired(context, applyFirstRun, constrained, quickplay));
                if (log != null && written != 0)
                    log("Setup verified " + written + " new preferences in the original Windows account.");
                return applyFirstRun;
            }
        }
    }
}
