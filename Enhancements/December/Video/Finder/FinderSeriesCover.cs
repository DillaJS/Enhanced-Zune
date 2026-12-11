using System;
using System.Collections;
using System.Collections.Generic;
using EnhancedZune.SeriesArt;
using Microsoft.Iris;

namespace EnhancedZune.VideoInfo
{
    public sealed partial class FinderDialog
    {
        private IList pendingSeriesPlans;

        private void RememberCommittedSeriesCover()
        {
            IList plans = pendingSeriesPlans;
            pendingSeriesPlans = null;
            if (plans == null)
                return;

            Dictionary<string, ShowCandidate> savedShows = new Dictionary<string, ShowCandidate>(StringComparer.OrdinalIgnoreCase);
            foreach (VideoMatchPlan plan in plans)
            {
                try
                {
                    string title = context.Source.CommittedSeriesTitle(plan.RowIndex);
                    if (String.IsNullOrEmpty(title) || plan.Show == null || plan.Show.Id <= 0)
                        continue;

                    DataProviderObject target = context.Rows[plan.RowIndex].Target as DataProviderObject;
                    if (target == null) continue;
                    object id = target.GetProperty("LibraryId");
                    if (!(id is int) || (int)id <= 0) continue;
                    int mediaId = (int)id;
                    string path = VideoInfoEntry.ResolveLocalSeriesEpisodePath(mediaId, target.GetProperty("FilePath") as string);
                    Uri local;
                    if (!Uri.TryCreate(path, UriKind.Absolute, out local) || !local.IsFile || local.IsUnc)
                        continue;

                    SeriesEditionStore.Remember(mediaId, local.LocalPath, title, plan.Show.Id);
                    string key = SeriesEditionStore.ArtKey(title, plan.Show.Id);
                    if (!String.IsNullOrEmpty(key) && !savedShows.ContainsKey(key))
                        savedShows.Add(key, plan.Show);
                }
                catch (Exception error)
                {
                    FeatureLog.Error("save series edition", error);
                }
            }

            if (savedShows.Count == 0) return;
            try
            {
                SeriesCoverStore store = SeriesCoverStore.OpenDefault();
                SeriesMetadataStore metadata = SeriesMetadataStore.OpenDefault();
                foreach (KeyValuePair<string, ShowCandidate> saved in savedShows)
                {
                    string key = saved.Key;
                    ShowCandidate show = saved.Value;
                    store.RememberCommittedTvMazePoster(key, show.Id, PosterCache.CachedPath(show.PosterUrl));
                    if (store.GetCommittedTvMazeShowId(key) != show.Id) continue;

                    metadata.Save(key, new SeriesMetadata(show.Id, show.PremiereDateIso,
                        show.Network, show.Country, show.Summary));
                    SeriesPosterSource.QueueUpgrade(store, key, show.Id, show.OriginalPosterUrl);
                }
            }
            catch (Exception error)
            {
                FeatureLog.Error("save series cover", error);
            }
        }
    }

    public static partial class VideoInfoEntry
    {
        public static string ResolveLocalSeriesEpisodePath(int mediaId, string path)
        {
            if (!String.IsNullOrEmpty(path)) return path;
            int fileId;
            string localPath;
            return NativeVideoFileSave.TryResolveLocalFile(mediaId, out fileId, out localPath)
                ? localPath : ResolveLocalMoviePath(mediaId, null);
        }
    }
}
