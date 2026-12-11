using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace EnhancedZune.VideoInfo
{
    internal static class MultiEpisodeMatcher
    {
        private const string Dash = @"[-\u2013\u2014]";
        private const string Number = @"[0-9]{1,4}(?![0-9])(?=$|[^\p{L}]|[ex][0-9])";
        private static readonly Regex SeasonMarker = Pattern(@"(?<![\p{L}0-9])S(?<season>[0-9]{1,2})[ ._]*E(?<first>[0-9]{1,4})(?![0-9])");
        private static readonly Regex CrossMarker = Pattern(@"(?<![\p{L}0-9])(?<season>[0-9]{1,2})x(?<first>[0-9]{1,4})(?![0-9])");
        private static readonly Regex SeasonTail = Pattern(@"\A(?<parts>(?:(?:[ ._]*E|[ ._]*" + Dash + @"[ ._]*(?:S[0-9]{1,2}[ ._]*E|E)?)" + Number + @")+)");
        private static readonly Regex CrossTail = Pattern(@"\A(?<parts>(?:(?:[ ._]*x|[ ._]*" + Dash + @"[ ._]*(?:[0-9]{1,2}x)?)" + Number + @")+)");
        private static readonly Regex Token = Pattern(@"(?<separator>" + Dash + @"|\A|(?<=\d))\s*(?:S(?<season>[0-9]{1,2})[ ._]*E|(?<season>[0-9]{1,2})x|E|x)?(?<number>" + Number + ")");
        private static readonly Regex BareRange = Pattern(@"\A(?:(?<name>.+?)\s+" + Dash + @"\s+)?(?<first>" + Number + @")(?<parts>(?:" + Dash + Number + @")+)(?:\s*(?:\[[^\]]*\]|\([^)]*\)))*\s*\z");
        private static readonly Regex SeasonFolder = Pattern(@"\A(?:season[ ._-]*|s)(?<season>[0-9]{1,2})\z");
        private static readonly Regex LeadingGroups = Pattern(@"\A(?:\[[^\]]+\]\s+)+");

        // First reserve every established single-file match, then consider the
        // remaining files as a batch. Competing ranges are left for Review.
        internal static EpisodeCandidate[][] MatchBatch(ShowCandidate show, EpisodeCandidate[] catalog,
            string[] paths, EpisodeCandidate[] singles, string[] aliases)
        {
            Dictionary<int, bool> reserved = new Dictionary<int, bool>();
            foreach (EpisodeCandidate single in singles)
                if (single != null) reserved[single.Id] = true;

            EpisodeCandidate[][] matches = new EpisodeCandidate[paths.Length][];
            Dictionary<int, int> claims = new Dictionary<int, int>();
            for (int i = 0; i < paths.Length; i++)
            {
                if (singles[i] != null) continue;
                EpisodeCandidate[] group = MatchFile(show, catalog, paths[i], aliases);
                if (group == null || Array.Exists(group, delegate(EpisodeCandidate e) { return reserved.ContainsKey(e.Id); })) continue;
                matches[i] = group;
                foreach (EpisodeCandidate episode in group)
                {
                    int count;
                    claims.TryGetValue(episode.Id, out count);
                    claims[episode.Id] = count + 1;
                }
            }

            for (int i = 0; i < matches.Length; i++)
                if (matches[i] != null && Array.Exists(matches[i], delegate(EpisodeCandidate e) { return claims[e.Id] != 1; }))
                    matches[i] = null;
            return matches;
        }

        private static EpisodeCandidate[] MatchFile(ShowCandidate show, EpisodeCandidate[] catalog, string path, string[] aliases)
        {
            if (String.IsNullOrEmpty(path)) return null;
            string name = LeadingGroups.Replace(Path.GetFileNameWithoutExtension(path), "");
            string directory = Path.GetDirectoryName(path);
            string parent = Path.GetFileName(directory);
            Match folderSeason = SeasonFolder.Match(parent ?? "");
            string showFolder = folderSeason.Success ? Path.GetFileName(Path.GetDirectoryName(directory)) : parent;
            Match marker = SeasonMarker.Match(name);
            bool seasonStyle = marker.Success;
            if (!seasonStyle) marker = CrossMarker.Match(name);

            int season, first, last = 0;
            bool requireSameDate = false;
            Match tail;
            if (marker.Success)
            {
                string showName = name.Substring(0, marker.Index);
                if (!IsShow(show, aliases, showName.Length == 0 ? showFolder : showName)) return null;
                season = ReadNumber(marker, "season");
                first = ReadNumber(marker, "first");
                string remaining = name.Substring(marker.Index + marker.Length);
                tail = (seasonStyle ? SeasonTail : CrossTail).Match(remaining);
                if (!tail.Success) return null;
                string after = remaining.Substring(tail.Length);
                if (SeasonMarker.IsMatch(after) || CrossMarker.IsMatch(after)) return null;
                // A spaced bare number may be a title, so this form needs
                // stronger corroboration than S01E01E02 or S01E01-E02.
                requireSameDate = Regex.IsMatch(remaining, @"\A\s+" + Dash + @"\s+[0-9]");
            }
            else
            {
                tail = BareRange.Match(name);
                if (!tail.Success || !IsShow(show, aliases, tail.Groups["name"].Success ? tail.Groups["name"].Value : showFolder)) return null;
                season = folderSeason.Success ? ReadNumber(folderSeason, "season") : OnlySeason(show, catalog);
                first = ReadNumber(tail, "first");
            }

            if (season <= 0 || first <= 0) return null;
            MatchCollection tokens = Token.Matches(tail.Groups["parts"].Value);
            if (tokens.Count == 0) return null;
            List<int> numbers = new List<int>();
            numbers.Add(first);
            foreach (Match token in tokens)
            {
                if (token.Groups["season"].Success && ReadNumber(token, "season") != season) return null;
                int number = ReadNumber(token, "number");
                if (number <= numbers[numbers.Count - 1]) return null;
                numbers.Add(number);
                last = number;
            }

            if (tokens.Count == 1 && tokens[0].Groups["separator"].Length != 0)
            {
                if (last - first > 12) return null;
                numbers.Clear();
                for (int number = first; number <= last; number++) numbers.Add(number);
            }

            List<EpisodeCandidate> episodes = new List<EpisodeCandidate>();
            foreach (int number in numbers)
            {
                EpisodeCandidate match = null;
                foreach (EpisodeCandidate item in catalog)
                {
                    if (item == null || item.Id <= 0 || item.ShowId != show.Id || item.IsSpecial ||
                        item.Season != season || item.Number != number) continue;
                    if (match != null) return null;
                    match = item;
                }
                if (match == null) return null;
                if (requireSameDate && (String.IsNullOrEmpty(match.AirDateIso) ||
                    (episodes.Count != 0 && match.AirDateIso != episodes[0].AirDateIso))) return null;
                episodes.Add(match);
            }
            return episodes.ToArray();
        }

        private static bool IsShow(ShowCandidate show, string[] aliases, string name)
        {
            string key = FilenameMatcher.EpisodeTitleKey(name);
            if (key.Length == 0) return false;
            if (key == FilenameMatcher.EpisodeTitleKey(show.Name)) return true;
            if (show.PremiereDateIso != null && show.PremiereDateIso.Length >= 4 &&
                key == FilenameMatcher.EpisodeTitleKey(show.Name + " " + show.PremiereDateIso.Substring(0, 4))) return true;
            return aliases != null && Array.Exists(aliases, delegate(string alias) { return key == FilenameMatcher.EpisodeTitleKey(alias); });
        }

        private static int OnlySeason(ShowCandidate show, EpisodeCandidate[] catalog)
        {
            int season = 0;
            foreach (EpisodeCandidate episode in catalog)
            {
                if (episode == null || episode.ShowId != show.Id || episode.IsSpecial || !episode.Number.HasValue) continue;
                if (season != 0 && episode.Season != season) return 0;
                season = episode.Season;
            }
            return season;
        }

        private static Regex Pattern(string pattern) { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
        private static int ReadNumber(Match match, string group) { return Int32.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture); }
    }
}
