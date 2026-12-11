using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using EnhancedZune.SeriesArt;
using Microsoft.Iris;
using MicrosoftZuneInterop;
using MicrosoftZuneLibrary;

namespace EnhancedZune.VideoInfo
{
    public sealed partial class FinderDialog
    {
        private IList pendingMoviePlans;

        private void RememberCommittedMoviePosters()
        {
            IList plans = pendingMoviePlans;
            pendingMoviePlans = null;
            if (plans == null) return;

            try
            {
                MoviePosterStore store = MoviePosterStore.OpenDefault();
                List<MoviePosterMatch> upgrades = new List<MoviePosterMatch>();
                foreach (MovieMatchPlan plan in plans)
                {
                    DataProviderObject row = context.Source.CommittedMovie(plan.RowIndex);
                    if (row == null) continue;
                    object id = row.GetProperty("LibraryId");
                    if (!(id is int) || (int)id <= 0) continue;
                    string path = VideoInfoEntry.ResolveLocalMoviePath((int)id, row.GetProperty("FilePath") as string);
                    if (String.IsNullOrEmpty(path)) continue;
                    Uri original = MoviePosterMatch.OriginalUri(plan.Movie.PosterUrl);
                    string cached = PosterCache.CachedPath(plan.Movie.PosterUrl);
                    if (!store.RememberMatch((int)id, path, plan.Movie.Id, cached) || original == null) continue;
                    string expected = store.CommittedAsset((int)id, path, plan.Movie.Id);
                    if (expected != null) upgrades.Add(new MoviePosterMatch((int)id, path, plan.Movie.Id, expected, original));
                }

                if (upgrades.Count > 0)
                    ThreadPool.QueueUserWorkItem(delegate(object ignored)
                    {
                        foreach (MoviePosterMatch match in upgrades) match.Upgrade(store);
                    });
            }
            catch (Exception error) { FeatureLog.Error("save movie poster", error); }
        }
    }

    public static partial class VideoInfoEntry
    {
        public static string ResolveLocalMoviePath(int videoId, string path)
        {
            if (!String.IsNullOrEmpty(path)) return path;
            if (videoId <= 0) return null;

            // Gallery rows can render before their slow SourceURL property is populated.
            // Read the same field directly for this video, as the native Collection summary does.
            try
            {
                using (QueryPropertyBag query = new QueryPropertyBag())
                {
                    query.SetValue("QueryView", 0);
                    object[] values = { String.Empty };
                    bool[] empty = { false };
                    int result = ZuneLibrary.GetFieldValues(videoId, EListType.eVideoList, 1,
                        new int[] { (int)SchemaMap.kiIndex_SourceURL }, values, empty, query).Int;
                    return result == 0 && !empty[0] ? values[0] as string : null;
                }
            }
            catch (Exception error)
            {
                FeatureLog.Error("read movie source", error);
                return null;
            }
        }
    }

    internal sealed class MoviePosterMatch
    {
        private readonly int videoId, movieId;
        private readonly string path, expected;
        private readonly Uri original;

        internal MoviePosterMatch(int videoId, string path, int movieId, string expected, Uri original)
        {
            this.videoId = videoId;
            this.path = path;
            this.movieId = movieId;
            this.expected = expected;
            this.original = original;
        }

        internal static Uri OriginalUri(string url)
        {
            Uri poster = PosterCache.Allowed(url);
            if (poster == null || poster.Host != "image.tmdb.org") return null;
            string[] pieces = poster.AbsolutePath.Split('/');
            if (pieces.Length != 5 || pieces[3].Length == 0 || !IsImageName(pieces[4])) return null;
            return new Uri("https://image.tmdb.org/t/p/original/" + pieces[4]);
        }

        private static bool IsImageName(string name)
        {
            if (!(name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) || name.Length <= 4) return false;
            for (int i = 0; i < name.Length - 4; i++)
                if (!(name[i] >= 'a' && name[i] <= 'z') && !(name[i] >= 'A' && name[i] <= 'Z') &&
                    !(name[i] >= '0' && name[i] <= '9') && name[i] != '-' && name[i] != '_') return false;
            return true;
        }

        internal void Upgrade(MoviePosterStore store)
        {
            try
            {
                if (store.CommittedAsset(videoId, path, movieId) != expected) return;
                byte[] bytes = SeriesPosterSource.GetOriginal(original);
                if (bytes != null) store.UpgradeMatch(videoId, path, movieId, expected, bytes);
            }
            catch (Exception error) { FeatureLog.Error("save original movie poster", error); }
        }
    }
}
