using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using Microsoft.Iris;
using Microsoft.Win32;

namespace EnhancedZune.VideoInfo
{
    public static class MultiEpisodeAssignment
    {
        private const string Key = @"Software\EnhancedZune\VideoInfo\MultiEpisodeFiles";

        internal static EpisodeCandidate[] Ordered(IEnumerable<EpisodeCandidate> items)
        {
            List<EpisodeCandidate> episodes = new List<EpisodeCandidate>(items);
            if (episodes.Count < 2) return null;
            int season = episodes[0].Season;
            foreach (EpisodeCandidate episode in episodes)
                if (episode.Season != season || !episode.Number.HasValue || episode.IsSpecial || episode.Number.Value <= 0)
                    return null;
            episodes.Sort(delegate(EpisodeCandidate a, EpisodeCandidate b) { return a.Number.Value.CompareTo(b.Number.Value); });
            for (int i = 1; i < episodes.Count; i++)
                if (episodes[i].Number == episodes[i - 1].Number) return null;
            return episodes.ToArray();
        }

        internal static string Numbers(EpisodeCandidate[] episodes)
        {
            string[] numbers = new string[episodes.Length];
            bool consecutive = true;
            for (int i = 0; i < episodes.Length; i++)
            {
                int number = episodes[i].Number.Value;
                numbers[i] = number.ToString(CultureInfo.InvariantCulture);
                if (i != 0 && number != episodes[i - 1].Number.Value + 1) consecutive = false;
            }
            return consecutive ? numbers[0] + "–" + numbers[numbers.Length - 1] : String.Join(", ", numbers);
        }

        internal static string Titles(EpisodeCandidate[] episodes)
        {
            return String.Join(" – ", Array.ConvertAll<EpisodeCandidate, string>(episodes, delegate(EpisodeCandidate episode) { return episode.Title; }));
        }

        internal static string Description(EpisodeCandidate[] episodes)
        {
            return String.Join("\r\n\r\n", Array.ConvertAll<EpisodeCandidate, string>(episodes, delegate(EpisodeCandidate episode)
            {
                string heading = "Episode " + episode.Number.Value.ToString(CultureInfo.CurrentCulture) + ". " + episode.Title;
                return String.IsNullOrEmpty(episode.Description) ? heading : heading + "\r\n" + episode.Description;
            }));
        }

        internal static void Save(string identity, string series, string title, EpisodeCandidate[] episodes)
        {
            if (String.IsNullOrEmpty(identity)) return;
            int separator = identity.IndexOf(':');
            string id = identity.Substring(0, separator);
            using (RegistryKey container = episodes == null ? Registry.CurrentUser.OpenSubKey(Key, true) : Registry.CurrentUser.CreateSubKey(Key))
            {
                if (container == null) return;
                if (episodes == null) { container.DeleteValue(id, false); return; }
                EpisodeCandidate first = episodes[0];
                container.SetValue(id, new string[] { identity, series, title, first.Season.ToString(CultureInfo.InvariantCulture),
                    first.Number.Value.ToString(CultureInfo.InvariantCulture), Numbers(episodes) }, RegistryValueKind.MultiString);
            }
        }

        public static string SavedNumbers(DataProviderObject row)
        {
            if (row == null || !Object.Equals(row.GetProperty("CategoryId"), 5)) return null;
            object id = row.GetProperty("LibraryId");
            if (!(id is int) || (int)id <= 0) return null;
            try
            {
                using (RegistryKey container = Registry.CurrentUser.OpenSubKey(Key))
                {
                    string[] stored = container == null ? null : container.GetValue(((int)id).ToString(CultureInfo.InvariantCulture)) as string[];
                    if (stored == null || stored.Length != 6 || !Equals(row.GetProperty("SeriesTitle"), stored[1]) ||
                        !Equals(row.GetProperty("Title"), stored[2]) ||
                        Convert.ToString(row.GetProperty("SeasonNumber"), CultureInfo.InvariantCulture) != stored[3] ||
                        Convert.ToString(row.GetProperty("EpisodeNumber"), CultureInfo.InvariantCulture) != stored[4]) return null;
                    return EpisodeSpecial.GetIdentity(row) == stored[0] ? stored[5] : null;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (SecurityException) { return null; }
        }
    }
}
