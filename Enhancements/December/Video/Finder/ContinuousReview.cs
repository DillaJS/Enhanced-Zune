using System;
using Microsoft.Iris;

namespace EnhancedZune.VideoInfo
{
    public sealed partial class FinderDialog
    {
        private BooleanChoice continuousNumberingChoice;
        private ContinuousEpisodeMatcher continuousOrder;
        private EpisodeCandidate[] providerReviewEpisodes;
        private int continuousShowId;

        public bool CanChooseContinuousNumbering { get { return continuousOrder != null; } }
        public bool CanChangeContinuousNumbering { get { return !closed && !busy && review && !PickerVisible; } }
        public BooleanChoice ContinuousNumberingChoice { get { return continuousNumberingChoice; } }

        private void InitializeContinuousNumbering()
        {
            continuousNumberingChoice = new BooleanChoice(this, "Use one season and number episodes from start to finish");
            continuousNumberingChoice.ChosenChanged += ContinuousNumberingChanged;
        }

        private void ResetContinuousNumbering()
        {
            continuousOrder = null;
            providerReviewEpisodes = null;
            continuousNumberingChoice.Value = false;
            FirePropertyChanged("CanChooseContinuousNumbering");
        }

        private void OfferContinuousNumbering(ContinuousEpisodeMatcher order, EpisodeCandidate[] originals, int showId)
        {
            if (order == null)
                return;
            continuousOrder = order;
            providerReviewEpisodes = originals;
            continuousShowId = showId;
            FirePropertyChanged("CanChooseContinuousNumbering");
        }

        private void ContinuousNumberingChanged(object sender, EventArgs args)
        {
            if (continuousOrder == null || !CanChangeContinuousNumbering || movieMode)
                return;

            bool continuous = continuousNumberingChoice.Value;
            ReadReviewSeasons(continuous ? continuousOrder.Episodes : providerReviewEpisodes, continuousShowId);
            foreach (VideoReviewRow row in rows)
            {
                if (row.ReviewEpisodes != null)
                {
                    EpisodeCandidate[] group = Array.ConvertAll<EpisodeCandidate, EpisodeCandidate>(row.ReviewEpisodes,
                        delegate(EpisodeCandidate item) { return continuous ? continuousOrder.Project(item) : continuousOrder.Original(item); });
                    if (!Array.Exists(group, delegate(EpisodeCandidate item) { return item == null; })) row.SetEpisodes(group);
                    continue;
                }
                EpisodeCandidate current = row.ReviewEpisode;
                if (current == null)
                    continue;
                EpisodeCandidate updated = continuous ? continuousOrder.Project(current) : continuousOrder.Original(current);
                if (updated != null)
                    row.SetEpisode(updated);
            }
            rows = OrderSeriesReview(rows);
            FirePropertyChanged("Rows");
            RefreshCommands();
        }
    }
}
