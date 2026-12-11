using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace EnhancedZune.VideoInfo
{
    internal sealed class ContinuousEpisodeMatcher
    {
        private const string CalendarYear = @"(?:19|20)[0-9]{2}";
        private static readonly Regex CalendarEpisode = new Regex(
            @"\A(?<show>.*?)(?<![\p{L}\d])(?:s(?<year>" + CalendarYear + @")[ ._-]*e|(?<year>" + CalendarYear + @")x)" +
            @"(?<number>[0-9]{1,4})(?!\d)(?<tail>.*)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex CalendarFolder = new Regex(@"\A(?:(?:season[ ._-]*|s))?(?<year>" + CalendarYear + @")\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex NumberedSeasonFolder = new Regex(@"\A(?:season[ ._-]*|s)[0-9]{1,2}\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex AmbiguousTail = new Regex(
            @"\A[ ._+&,\u2013\u2014-]*(?:(?:e(?:p(?:isode)?)?|x)[ ._-]*)?[0-9]{1,4}(?=\z|[ ._+&,\u2013\u2014-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex PlainResolution = new Regex(@"\s*\.\s*(?:480p|576p|720p|1080[pi]|1440p|2160p|4320p|4k)\s*\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly int showId;
        private readonly SeasonlessEpisodeMatcher names;
        private readonly NumberOnlyEpisodeMatcher numbers;
        private readonly EpisodeCandidate[] regular;
        private readonly Dictionary<int, EpisodeCandidate> originals = new Dictionary<int, EpisodeCandidate>();
        private readonly Dictionary<int, EpisodeCandidate> projected = new Dictionary<int, EpisodeCandidate>();

        internal readonly EpisodeCandidate[] Episodes;

        private ContinuousEpisodeMatcher(ShowCandidate show, EpisodeCandidate[] episodes,
            List<EpisodeCandidate> chronological, List<EpisodeCandidate> specials, CancellationState cancel)
        {
            showId = show.Id;
            names = new SeasonlessEpisodeMatcher(show, episodes, cancel);
            numbers = new NumberOnlyEpisodeMatcher(show, episodes);
            regular = new EpisodeCandidate[chronological.Count];
            Episodes = new EpisodeCandidate[chronological.Count + specials.Count];
            for (int i = 0; i < chronological.Count; i++)
                regular[i] = Episodes[i] = Register(chronological[i], i + 1);
            for (int i = 0; i < specials.Count; i++)
                Episodes[regular.Length + i] = Register(specials[i], null);
        }

        internal static ContinuousEpisodeMatcher Create(ShowCandidate show, EpisodeCandidate[] episodes, CancellationState cancel)
        {
            if (show == null || show.Id <= 0 || episodes == null || !IsAnime(show.Genres)) return null;
            DateTime premiere;
            if (!TryReadDate(show.PremiereDateIso, out premiere)) return null;

            List<EpisodeCandidate> chronological = new List<EpisodeCandidate>();
            List<EpisodeCandidate> specials = new List<EpisodeCandidate>();
            Dictionary<int, bool> ids = new Dictionary<int, bool>();
            foreach (EpisodeCandidate episode in episodes)
            {
                if (cancel != null) cancel.ThrowIfCancellationRequested();
                if (episode == null || episode.ShowId != show.Id || episode.Id <= 0 || ids.ContainsKey(episode.Id) ||
                    String.IsNullOrEmpty(episode.Title)) return null;
                ids.Add(episode.Id, true);
                if (episode.IsSpecial)
                {
                    if (episode.Number.HasValue) return null;
                    specials.Add(episode);
                }
                else
                {
                    if (!episode.Number.HasValue || episode.Number.Value <= 0 || episode.Season < 1900 || episode.Season > 2099)
                        return null;
                    chronological.Add(episode);
                }
            }

            chronological.Sort(delegate(EpisodeCandidate left, EpisodeCandidate right)
            {
                int year = left.Season.CompareTo(right.Season);
                return year == 0 ? left.Number.Value.CompareTo(right.Number.Value) : year;
            });

            int yearGroups = 0, yearGroup = 0, nextNumber = 0;
            DateTime previous = premiere;
            foreach (EpisodeCandidate episode in chronological)
            {
                DateTime date;
                if (!TryReadDate(episode.AirDateIso, out date) || date.Year != episode.Season || date < previous ||
                    (yearGroups == 0 && date != premiere)) return null;
                if (episode.Season != yearGroup)
                {
                    yearGroups++;
                    yearGroup = episode.Season;
                    nextNumber = 1;
                }
                if (episode.Number.Value != nextNumber++) return null;
                previous = date;
            }

            return yearGroups < 2 ? null : new ContinuousEpisodeMatcher(show, episodes, chronological, specials, cancel);
        }

        private static bool IsAnime(string[] genres)
        {
            if (genres == null) return false;
            foreach (string genre in genres)
                if (String.Equals(genre, "Anime", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool TryReadDate(string value, out DateTime date)
        {
            return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        }

        private EpisodeCandidate Register(EpisodeCandidate original, int? number)
        {
            EpisodeCandidate candidate = new EpisodeCandidate();
            candidate.Id = original.Id;
            candidate.ShowId = original.ShowId;
            candidate.Season = 1;
            candidate.Number = number;
            candidate.Title = original.Title;
            candidate.AirDateIso = original.AirDateIso;
            candidate.Url = original.Url;
            candidate.Description = original.Description;
            candidate.IsSpecial = original.IsSpecial;
            originals.Add(original.Id, original);
            projected.Add(original.Id, candidate);
            return candidate;
        }

        internal EpisodeCandidate Project(EpisodeCandidate original)
        {
            return FindByIdentity(projected, original);
        }

        internal EpisodeCandidate Original(EpisodeCandidate candidate)
        {
            return FindByIdentity(originals, candidate);
        }

        private EpisodeCandidate FindByIdentity(Dictionary<int, EpisodeCandidate> candidates, EpisodeCandidate episode)
        {
            EpisodeCandidate found;
            return episode != null && episode.ShowId == showId && candidates.TryGetValue(episode.Id, out found) ? found : null;
        }

        // Returns the Season 1 projection of a number from an unambiguous seasonless file.
        internal EpisodeCandidate Match(ParsedVideoName savedHint, string path)
        {
            ParsedVideoName fileHint = FilenameMatcher.Parse(path);
            string folder = ParentName(path);
            if (fileHint.Ambiguous || fileHint.Season.HasValue || fileHint.EpisodeNumbers.Length != 0 ||
                CalendarEpisode.IsMatch(FilenameMatcher.EpisodeFileTitle(path)) || CalendarFolder.IsMatch(folder) ||
                NumberedSeasonFolder.IsMatch(folder) ||
                (savedHint != null && (savedHint.Ambiguous || (savedHint.Season.HasValue && savedHint.Season.Value != 1))))
                return null;

            int number;
            if (!TryReadFileNumber(path, savedHint, fileHint, out number) || number > regular.Length) return null;
            if (savedHint != null && savedHint.EpisodeNumbers != null && savedHint.EpisodeNumbers.Length != 0 &&
                (savedHint.EpisodeNumbers.Length != 1 || savedHint.EpisodeNumbers[0] != number)) return null;
            return regular[number - 1];
        }

        // A literal calendar season names the provider episode, then uses the same Season 1 projection.
        internal EpisodeCandidate MatchExplicitYear(string path, ParsedVideoName savedHint)
        {
            if (savedHint != null && savedHint.Ambiguous) return null;
            ParsedVideoName fileHint = FilenameMatcher.Parse(path);
            if (fileHint.Ambiguous) return null;
            Match marker = CalendarEpisode.Match(FilenameMatcher.EpisodeFileTitle(path));
            if (marker.Success)
            {
                string title = marker.Groups["show"].Value.Trim(' ', '.', '-', '_');
                string tail = marker.Groups["tail"].Value;
                if (fileHint.EpisodeNumbers.Length != 0 || AmbiguousTail.IsMatch(tail) || CalendarEpisode.IsMatch(tail) ||
                    !MatchesName(title, fileHint, savedHint, path)) return null;
                return Project(numbers.MatchWithinSeason(ReadNumber(marker, "year"), ReadNumber(marker, "number")));
            }

            string parent = ParentName(path);
            Match folder = CalendarFolder.Match(parent);
            if (fileHint.EpisodeNumbers.Length != 0 || (fileHint.Season.HasValue && !folder.Success) || NumberedSeasonFolder.IsMatch(parent))
                return null;
            int year = folder.Success ? ReadNumber(folder, "year") : savedHint == null ? 0 : savedHint.Season.GetValueOrDefault();
            if (year < 1900 || year > 2099) return null;
            int number;
            if (!TryReadFileNumber(path, savedHint, fileHint, out number)) return null;
            if (!folder.Success && savedHint.EpisodeNumbers != null && savedHint.EpisodeNumbers.Length != 0 &&
                (savedHint.EpisodeNumbers.Length != 1 || savedHint.EpisodeNumbers[0] != number)) return null;
            return Project(numbers.MatchWithinSeason(year, number));
        }

        private bool TryReadFileNumber(string path, ParsedVideoName savedHint, ParsedVideoName fileHint, out int number)
        {
            string title;
            if (NumberOnlyEpisodeMatcher.TryReadNumber(path, out number)) return MatchesName("", fileHint, savedHint, path);
            if (!SeasonlessEpisodeMatcher.TryReadName(path, out title, out number))
            {
                string stem = PlainResolution.Replace(FilenameMatcher.EpisodeFileTitle(path), "");
                if (!SeasonlessEpisodeMatcher.TryReadName(stem, out title, out number)) return false;
            }
            return MatchesName(title, fileHint, savedHint, path);
        }

        private bool MatchesName(string fileTitle, ParsedVideoName fileHint, ParsedVideoName savedHint, string path)
        {
            if (fileTitle.Length != 0) return names.IsMatchingShowName(fileTitle);
            if (CalendarFolder.IsMatch(ParentName(path)) && names.IsMatchingShowName(AncestorName(path, 2))) return true;
            return (savedHint != null && names.IsMatchingShowName(savedHint.Query)) || names.IsMatchingShowName(fileHint.Query);
        }

        private static int ReadNumber(Match match, string group)
        {
            return Int32.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        private static string ParentName(string path)
        {
            return AncestorName(path, 1);
        }

        private static string AncestorName(string path, int depth)
        {
            if (String.IsNullOrEmpty(path)) return "";
            string[] parts = path.Split(new char[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > depth ? parts[parts.Length - depth - 1].Trim() : "";
        }
    }
}
