using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace EnhancedZune.VideoInfo
{
    public sealed partial class FinderDialog
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int StrCmpLogicalW(string first, string second);

        IList OrderSeriesReview(IList incoming)
        {
            List<VideoReviewRow> ordered = new List<VideoReviewRow>();
            Dictionary<int, List<EpisodeCandidate>> seasons = new Dictionary<int, List<EpisodeCandidate>>();
            Dictionary<EpisodeCandidate, int> positions = new Dictionary<EpisodeCandidate, int>();
            foreach (VideoReviewRow row in incoming)
            {
                ordered.Add(row);
                EpisodeCandidate episode = row.ReviewEpisode;
                if (episode == null || positions.ContainsKey(episode)) continue;
                List<EpisodeCandidate> season;
                if (!seasons.TryGetValue(episode.Season, out season))
                {
                    season = new List<EpisodeCandidate>();
                    seasons.Add(episode.Season, season);
                }
                season.Add(episode);
                positions.Add(episode, 0);
            }

            foreach (List<EpisodeCandidate> season in seasons.Values)
            {
                OrderSeason(season);
                for (int index = 0; index < season.Count; index++) positions[season[index]] = index;
            }

            ordered.Sort(delegate(VideoReviewRow left, VideoReviewRow right)
            {
                EpisodeCandidate first = left.ReviewEpisode;
                EpisodeCandidate second = right.ReviewEpisode;
                int result = (first == null).CompareTo(second == null);
                if (result != 0) return result;
                if (first != null && second != null)
                {
                    result = first.Season.CompareTo(second.Season);
                    if (result == 0) result = positions[first].CompareTo(positions[second]);
                    if (result != 0) return result;
                }
                result = StrCmpLogicalW(left.FileName ?? "", right.FileName ?? "");
                if (result == 0) result = StringComparer.Ordinal.Compare(left.FileName, right.FileName);
                return result != 0 ? result : left.OriginalIndex.CompareTo(right.OriginalIndex);
            });
            return new ArrayList(ordered);
        }
    }
}
