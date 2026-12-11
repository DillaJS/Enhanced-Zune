using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace EnhancedZune.NextSetup
{
    public static class FirstRunPreferenceJournal
    {
        public const string FileName = "First-Run-Preferences-Before.json";
        private const string Format = "EnhancedZune.FirstRunPreferences.1";
        internal const string ZuneRoot = @"Software\Microsoft\Zune";
        internal const string EnhancedRoot = @"Software\EnhancedZune";
        internal const string Features = ZuneRoot + @"\Features";

        public sealed class Entry
        {
            public string Path { get; set; }
            public string Name { get; set; }
            public string Text { get; set; }
            public int? Dword { get; set; }
            public string[] NewKeys { get; set; }
        }

        public sealed class Record
        {
            public string Format { get; set; }
            public string UserSid { get; set; }
            public List<Entry> Entries { get; set; }
        }

        internal interface IStore
        {
            bool KeyExists(string path);
            string[] KeyNames(string path);
            string[] ValueNames(string path);
            bool HasValue(string path, string name);
            bool Matches(Entry setting);
            void Put(Entry setting);
            void DeleteValue(Entry setting);
            void DeleteKeyIfEmpty(string path);
        }

        internal sealed class UserRegistry : IStore
        {
            private readonly RegistryKey user;

            internal UserRegistry(RegistryKey user) { this.user = user; }

            public bool KeyExists(string path)
            {
                using (var key = user.OpenSubKey(path)) return key != null;
            }

            public string[] KeyNames(string path)
            {
                using (var key = user.OpenSubKey(path)) return key == null ? new string[0] : key.GetSubKeyNames();
            }

            public string[] ValueNames(string path)
            {
                using (var key = user.OpenSubKey(path)) return key == null ? new string[0] : key.GetValueNames();
            }

            public bool HasValue(string path, string name)
            {
                using (var key = user.OpenSubKey(path))
                    return key != null && key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
            }

            public bool Matches(Entry setting)
            {
                using (var key = user.OpenSubKey(setting.Path))
                {
                    if (key == null || !key.GetValueNames().Contains(setting.Name, StringComparer.OrdinalIgnoreCase))
                        return false;
                    var expectedKind = setting.Dword.HasValue ? RegistryValueKind.DWord : RegistryValueKind.String;
                    object expected = setting.Dword.HasValue ? (object)setting.Dword.Value : setting.Text;
                    return key.GetValueKind(setting.Name) == expectedKind && Equals(key.GetValue(setting.Name), expected);
                }
            }

            public void Put(Entry setting)
            {
                using (var key = user.CreateSubKey(setting.Path))
                {
                    if (key.GetValueNames().Contains(setting.Name, StringComparer.OrdinalIgnoreCase)) return;
                    if (setting.Dword.HasValue) key.SetValue(setting.Name, setting.Dword.Value, RegistryValueKind.DWord);
                    else key.SetValue(setting.Name, setting.Text, RegistryValueKind.String);
                }
            }

            public void DeleteValue(Entry setting)
            {
                using (var key = user.OpenSubKey(setting.Path, true))
                    if (key != null) key.DeleteValue(setting.Name, false);
            }

            public void DeleteKeyIfEmpty(string path)
            {
                using (var key = user.OpenSubKey(path))
                    if (key == null || key.ValueCount != 0 || key.SubKeyCount != 0) return;
                user.DeleteSubKey(path, false);
            }
        }

        internal static IEnumerable<Entry> Desired(Context context, bool firstRun, bool constrained, bool quickplay)
        {
            yield return new Entry
            {
                Path = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers",
                Name = System.IO.Path.Combine(context.ProgramRoot, "Zune.exe"),
                Text = "~ HIGHDPIAWARE"
            };
            if (quickplay)
                yield return new Entry { Path = Features, Name = "QuickMixLocal", Text = "all" };
            if (!firstRun) yield break;

            const string shell = ZuneRoot + @"\Shell";
            int optional = constrained ? 0 : 1;
            yield return Dword(shell, "InterfaceScalingChoice", 0);
            yield return Dword(shell, "BackgroundInterfaceTheme", 1);
            yield return Dword(shell, "CollectionButtonTheme", 0);
            yield return Dword(shell, "TextTheme", 1);
            yield return Dword(shell, "AlbumArtworkQuality", constrained ? 0 : 2);
            yield return Dword(shell, "AlbumCoverSaveMode", 1);
            yield return Dword(shell, "PageVisibilityRadio", 1);
            yield return Dword(EnhancedRoot + @"\MusicVolume", "Enabled", 1);
            yield return Dword(EnhancedRoot + @"\ArtistPhotos", "AutomaticNewArtists", optional);
            yield return Dword(EnhancedRoot + @"\SmartDj", "AutomaticAnalysis", optional);
            yield return Dword(EnhancedRoot + @"\VideoPreferences", "LoadVideoThumbnailsInBackground", optional);
        }

        private static Entry Dword(string path, string name, int value)
        {
            return new Entry { Path = path, Name = name, Dword = value };
        }

        // Entries contain only absent values. Once staged, delete only a value
        // that still has the exact type and data originally applied by Setup.
        internal static int Apply(Context context, string folder, IStore store, IEnumerable<Entry> settings)
        {
            string path = Path.Combine(folder, FileName);
            if (File.Exists(path)) throw new IOException("A preference recovery record already exists for this setup.");
            var record = new Record { Format = Format, UserSid = context.UserSid, Entries = new List<Entry>() };
            try
            {
                foreach (var setting in settings)
                {
                    if (store.HasValue(setting.Path, setting.Name)) continue;
                    setting.NewKeys = ParentKeys(setting.Path).Where(key => !store.KeyExists(key)).ToArray();
                    record.Entries.Add(setting);
                    try { Save(path, record); }
                    catch { record.Entries.RemoveAt(record.Entries.Count - 1); throw; }
                    store.Put(setting);
                    if (!store.Matches(setting))
                        throw new IOException("Windows could not confirm the saved Zune preference " + setting.Name + ".");
                }
            }
            catch (Exception applyFailure)
            {
                try { Restore(store, record); }
                catch (Exception restoreFailure)
                {
                    throw new IOException("Setup could not restore its preferences. Recovery record: " + path,
                        new AggregateException(applyFailure, restoreFailure));
                }
                throw;
            }
            return record.Entries.Count;
        }

        private static void Save(string path, Record record)
        {
            CombinedEngine.NoLinks(path);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(record));
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private static IEnumerable<string> ParentKeys(string path)
        {
            var segments = path.Split('\\');
            string parent = segments[0];
            for (int i = 1; i < segments.Length; i++)
            {
                parent += "\\" + segments[i];
                yield return parent;
            }
        }

        public static void Restore(Context context, string folder)
        {
            if (context.Testing) return;
            var record = Read(context, folder);
            if (record == null) return;
            using (var user = Registry.Users.OpenSubKey(context.UserSid, true))
            {
                if (user == null) throw new IOException("Recovery could not open the original Windows account's preferences.");
                Restore(new UserRegistry(user), record);
            }
        }

        internal static Record Read(Context context, string folder)
        {
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return null;
            CombinedEngine.NoLinks(path);
            if (new FileInfo(path).Length > 16384) throw new IOException("Setup's preference recovery record is too large.");
            var record = new JavaScriptSerializer().Deserialize<Record>(File.ReadAllText(path));
            var allowed = Desired(context, true, false, true).Concat(Desired(context, true, true, true)).ToArray();
            if (record == null || record.Format != Format || record.UserSid != context.UserSid ||
                record.Entries == null || record.Entries.Count > 13 ||
                record.Entries.Any(setting => setting == null || setting.NewKeys == null ||
                    !allowed.Any(candidate => Same(candidate, setting)) ||
                    setting.NewKeys.Except(ParentKeys(setting.Path), StringComparer.OrdinalIgnoreCase).Any()))
                throw new IOException("This preference recovery record does not match this account or installation.");
            return record;
        }

        private static bool Same(Entry first, Entry second)
        {
            return String.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase)
                && String.Equals(first.Name, second.Name, StringComparison.OrdinalIgnoreCase)
                && first.Dword == second.Dword
                && String.Equals(first.Text, second.Text, StringComparison.Ordinal);
        }

        internal static void Restore(IStore store, Record record)
        {
            foreach (var setting in Enumerable.Reverse(record.Entries))
                if (store.Matches(setting)) store.DeleteValue(setting);
            foreach (string path in record.Entries.SelectMany(setting => setting.NewKeys)
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(path => path.Length))
                store.DeleteKeyIfEmpty(path);
        }
    }
}
