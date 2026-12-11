using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;

namespace EnhancedZune.VideoInfo
{
    internal sealed class NumberOnlyEpisodeMatcher
    {
        static readonly Regex NumberOnly = new Regex(@"\A[0-9]{1,4}\z", RegexOptions.CultureInvariant);
        static readonly Regex SeasonFolder = new Regex(@"\A(?:season[ ._-]*|s)([0-9]{1,2})\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly string showName;
        readonly List<EpisodeCandidate> episodes = new List<EpisodeCandidate>();
        readonly Dictionary<string, bool> fullRuns = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        readonly bool hasCompleteSeasonSequence;
        readonly bool hasSeveralSeasons;

        internal NumberOnlyEpisodeMatcher(ShowCandidate show, EpisodeCandidate[] candidates)
        {
            showName = FilenameMatcher.EpisodeTitleKey(show.Name);
            foreach (EpisodeCandidate episode in candidates)
                if (episode != null && episode.ShowId == show.Id && episode.Id > 0 && !episode.IsSpecial &&
                    episode.Season > 0 && episode.Number.HasValue && episode.Number.Value > 0)
                    episodes.Add(episode);

            episodes.Sort(delegate(EpisodeCandidate left, EpisodeCandidate right)
            {
                int season = left.Season.CompareTo(right.Season);
                return season == 0 ? left.Number.Value.CompareTo(right.Number.Value) : season;
            });

            // The ordinal is reliable only if every provider season starts at 1
            // and its regular episodes are numbered without gaps or duplicates.
            int expectedSeason = 0;
            int expectedNumber = 0;
            Dictionary<int, bool> ids = new Dictionary<int, bool>();
            foreach (EpisodeCandidate episode in episodes)
            {
                if (episode.Season != expectedSeason)
                {
                    if (episode.Season != expectedSeason + 1) return;
                    expectedSeason = episode.Season;
                    expectedNumber = 0;
                }
                if (episode.Number.Value != ++expectedNumber || ids.ContainsKey(episode.Id)) return;
                ids.Add(episode.Id, true);
            }
            hasCompleteSeasonSequence = expectedSeason > 0;
            hasSeveralSeasons = expectedSeason > 1;
        }

        internal static bool TryReadNumber(string path, out int number)
        {
            number = 0;
            if (String.IsNullOrEmpty(path)) return false;
            string name = path.Substring(Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/')) + 1);
            string stem = FilenameMatcher.EpisodeFileTitle(name);
            return stem.Length < name.Length && NumberOnly.IsMatch(stem) &&
                Int32.TryParse(stem, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
        }

        internal EpisodeCandidate Match(ParsedVideoName hint, string path, CancellationState cancel)
        {
            int number;
            if (!hasCompleteSeasonSequence || hint == null || hint.Ambiguous ||
                hint.EpisodeNumbers == null || hint.EpisodeNumbers.Length != 0 ||
                !TryReadNumber(path, out number))
                return null;

            try
            {
                Uri uri;
                if (!Uri.TryCreate(path, UriKind.Absolute, out uri) || !uri.IsFile || uri.IsUnc)
                    return null;
                string directory = Path.GetDirectoryName(uri.LocalPath);
                if (String.IsNullOrEmpty(directory)) return null;
                string folder = Path.GetFileName(directory);
                Match explicitSeason = SeasonFolder.Match(folder);
                if (explicitSeason.Success)
                {
                    string showFolder = Path.GetDirectoryName(directory);
                    int season = Int32.Parse(explicitSeason.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (showFolder == null || !IsShowFolder(Path.GetFileName(showFolder)) ||
                        (hint.Season.HasValue && hint.Season.Value != season)) return null;
                    return MatchWithinSeason(season, number);
                }
                if (!IsShowFolder(folder) || number > episodes.Count) return null;
                if (hasSeveralSeasons && !HasCompleteFileRun(directory, cancel)) return null;
                EpisodeCandidate match = episodes[number - 1];
                return hint.Season.HasValue && hint.Season.Value != match.Season ? null : match;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            catch (SecurityException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        bool IsShowFolder(string folder)
        {
            if (showName.Length == 0 || String.IsNullOrEmpty(folder)) return false;
            folder = Regex.Replace(folder, @"\s*\((?:19|20)[0-9]{2}\)\s*\z", "");
            return FilenameMatcher.EpisodeTitleKey(folder) == showName;
        }

        // A season assigned in Edit Info makes the filename number season-relative.
        // Only the chosen season and an unambiguous regular provider episode are needed.
        internal EpisodeCandidate MatchWithinSeason(int season, int number)
        {
            EpisodeCandidate match = null;
            foreach (EpisodeCandidate episode in episodes)
            {
                if (episode.Season != season || episode.Number.Value != number) continue;
                if (match != null) return null;
                match = episode;
            }
            return match;
        }

        bool HasCompleteFileRun(string directory, CancellationState cancel)
        {
            bool complete;
            if (fullRuns.TryGetValue(directory, out complete)) return complete;

            int count = 0;
            bool[] seen = new bool[episodes.Count + 1];
            foreach (string file in Directory.GetFiles(directory))
            {
                if (cancel != null) cancel.ThrowIfCancellationRequested();
                int number;
                if (!TryReadNumber(file, out number)) continue;
                if (number > episodes.Count || seen[number])
                {
                    fullRuns.Add(directory, false);
                    return false;
                }
                seen[number] = true;
                count++;
            }
            complete = count == episodes.Count;
            fullRuns.Add(directory, complete);
            return complete;
        }
    }
}
