using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace EnhancedZune.VideoInfo
{
    internal static class MoneyHeistOrder
    {
        internal const int ShowId = 27436;
        const string Episode = @"(?<![\p{L}\d])(?<episode>S\d{1,2}[ ._-]*E\d{1,3}|\d{1,2}x\d{1,3})(?![\p{L}\d])";
        static readonly Regex Marker = new Regex(Episode, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NetflixRelease = new Regex(
            @"(?:^|[ ._(\[-])(?:NF|NETFLIX)[ ._-]+WEB(?:[ ._-]*DL|[ ._-]*RIP)(?=$|[ ._)\]-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex BroadcastRelease = new Regex(
            @"(?:^|[ ._(\[-])ANTENA[ ._-]*3(?=$|[ ._)\]-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool IsNetflix(string path, ParsedVideoName parsed)
        {
            return ReleaseMatches(path, parsed, NetflixRelease);
        }

        internal static bool IsBroadcast(string path, ParsedVideoName parsed)
        {
            if (ReleaseMatches(path, parsed, BroadcastRelease)) return true;
            return IsKnownName(parsed) && parsed.Season == 1 && HasNumber(parsed) &&
                parsed.EpisodeNumbers[0] >= 14 && parsed.EpisodeNumbers[0] <= 15 &&
                !IsNetflix(path, parsed);
        }

        static bool ReleaseMatches(string path, ParsedVideoName parsed, Regex release)
        {
            if (!IsKnownName(parsed) || !HasNumber(parsed)) return false;
            string file = FilenameMatcher.EpisodeFileTitle(path);
            Match marker = Marker.Match(file);
            return marker.Success && release.IsMatch(file, marker.Index + marker.Length);
        }

        internal static bool HasNumber(ParsedVideoName hint)
        {
            return hint != null && !hint.Ambiguous && hint.Season.HasValue && hint.EpisodeNumbers.Length == 1;
        }

        static bool IsKnownName(ParsedVideoName parsed)
        {
            if (parsed == null) return false;
            string title = FilenameMatcher.EpisodeTitleKey(parsed.Query);
            return title == "LACASADEPAPEL" || title == "MONEYHEIST";
        }

        internal static bool IsEarly(ParsedVideoName file, ParsedVideoName saved)
        {
            // A filename describes the cut on disk, even after a previous edit gave it another season.
            int? season = file != null && file.Season.HasValue ? file.Season : saved.Season;
            return season == 1 || season == 2;
        }

        internal static bool UseNetflix(string path, ParsedVideoName file, ParsedVideoName saved, bool netflixBatch)
        {
            if (IsNetflix(path, file)) return true;
            int? season = file != null && file.Season.HasValue ? file.Season : saved.Season;
            return netflixBatch && season >= 3 && season <= 5 && !IsBroadcast(path, file);
        }
    }

    public static partial class TVmazeProvider
    {
        const int NetflixEnglishList = 17;
        const int AlternateEpisodeIdBase = 0x40000000;
        static readonly int[] NetflixPartLengths = { 13, 9, 8, 8, 10 };

        internal static EpisodeCandidate[] GetMoneyHeistNetflix(EpisodeCandidate[] airing, CancellationState cancel)
        {
            string lists = Get("/shows/27436/alternatelists", true, cancel);
            VerifyMoneyHeistList(lists);
            string episodes = Get("/alternatelists/17/alternateepisodes?embed=episodes", true, cancel);
            EpisodeCandidate[] result = ParseMoneyHeistNetflix(episodes, airing);
            Check(cancel);
            return result;
        }

        static void VerifyMoneyHeistList(string json)
        {
            List<object> lists = VideoInfoJson.Parse(json) as List<object>;
            if (lists != null) foreach (object value in lists)
            {
                Dictionary<string, object> list = Obj(value);
                Dictionary<string, object> channel = Obj(GetValue(list, "webChannel"));
                if (Number(list, "id") == NetflixEnglishList && Number(channel, "id") == 1 &&
                    Text(channel, "name") == "Netflix" && Text(list, "language") == "English" &&
                    Object.Equals(GetValue(list, "language_premiere"), true)) return;
            }
            throw new FormatException("The TVmaze Netflix order is unavailable.");
        }

        internal static EpisodeCandidate[] ParseMoneyHeistNetflix(string json, EpisodeCandidate[] airing)
        {
            List<object> list = VideoInfoJson.Parse(json) as List<object>;
            if (list == null || list.Count != 48) throw new FormatException("Unexpected TVmaze Netflix order.");
            Dictionary<int, EpisodeCandidate> nativeById = new Dictionary<int, EpisodeCandidate>();
            foreach (EpisodeCandidate episode in airing)
                if (episode != null && episode.ShowId == MoneyHeistOrder.ShowId)
                    nativeById.Add(episode.Id, episode);

            List<EpisodeCandidate> result = new List<EpisodeCandidate>();
            Dictionary<int, bool> numbers = new Dictionary<int, bool>();
            Dictionary<int, bool> ids = new Dictionary<int, bool>();
            foreach (object value in list)
            {
                Dictionary<string, object> item = Obj(value);
                int id = Number(item, "id").GetValueOrDefault();
                int part = Number(item, "season").GetValueOrDefault();
                int number = Number(item, "number").GetValueOrDefault();
                string title = Text(item, "name");
                string airDate = Date(Text(item, "airdate"));
                if (id < 1 || id >= AlternateEpisodeIdBase || part < 1 || part > NetflixPartLengths.Length ||
                    number < 1 || number > NetflixPartLengths[part - 1] || Text(item, "type") != "regular" ||
                    String.IsNullOrEmpty(title) || airDate == null ||
                    numbers.ContainsKey(part * 100 + number) || ids.ContainsKey(id) ||
                    nativeById.ContainsKey(AlternateEpisodeIdBase + id))
                    throw new FormatException("Invalid TVmaze Netflix episode.");
                numbers.Add(part * 100 + number, true);
                ids.Add(id, true);

                Dictionary<string, object> embedded = Obj(GetValue(item, "_embedded"));
                List<object> linkedItems = GetValue(embedded, "episodes") as List<object>;
                if (linkedItems == null || linkedItems.Count == 0) throw new FormatException("Missing TVmaze episode links.");
                EpisodeCandidate linked = null;
                foreach (object source in linkedItems)
                {
                    int episodeId = Number(Obj(source), "id").GetValueOrDefault();
                    if (!nativeById.TryGetValue(episodeId, out linked) || linked.IsSpecial)
                        throw new FormatException("TVmaze Netflix entry is linked to the wrong show.");
                }

                bool sameEpisode = part >= 3 && linkedItems.Count == 1 && linked.Season == part && linked.Number == number;
                if (part >= 3 && !sameEpisode) throw new FormatException("Unexpected Netflix episode link.");
                // The later parts already use the same episode order. Keep the
                // established Spanish titles and metadata there. Only the separate
                // edits in Parts 1 and 2 need the alternate episode identity.
                if (sameEpisode)
                {
                    result.Add(linked);
                    continue;
                }
                EpisodeCandidate alternate = new EpisodeCandidate();
                alternate.Id = AlternateEpisodeIdBase + id;
                alternate.ShowId = MoneyHeistOrder.ShowId;
                alternate.Season = part;
                alternate.Number = number;
                alternate.Title = title;
                alternate.AirDateIso = airDate;
                result.Add(alternate);
            }
            foreach (EpisodeCandidate episode in airing)
                if (episode != null && episode.ShowId == MoneyHeistOrder.ShowId && episode.IsNumberlessSpecial)
                    result.Add(episode);
            return result.ToArray();
        }
    }
}
