using System;
using System.Collections.Generic;
using System.Threading;
using EnhancedZune.SeriesArt;

namespace EnhancedZune.VideoInfo
{
    internal static class SeriesPosterSource
    {
        sealed class PendingUpgrade
        {
            internal readonly SeriesCoverStore Store;
            internal readonly string Title;
            internal readonly int ShowId;
            internal readonly Uri Original;

            internal PendingUpgrade(SeriesCoverStore store, string title, int showId, Uri original)
            {
                Store = store;
                Title = title;
                ShowId = showId;
                Original = original;
            }
        }

        static readonly object gate = new object();
        static readonly Queue<string> order = new Queue<string>();
        static readonly Dictionary<string, PendingUpgrade> waiting = new Dictionary<string, PendingUpgrade>();
        static bool running;

        internal static string OriginalUrl(string value)
        {
            Uri uri = TvMazeImage(value);
            return uri == null ? null : uri.AbsoluteUri;
        }

        static Uri TvMazeImage(string value)
        {
            Uri uri = PosterCache.Allowed(value);
            return uri != null && uri.Host == "static.tvmaze.com" ? uri : null;
        }

        // Called only after a native match and its cover association have saved.
        // This worker has its own queue and never occupies the Finder thumbnail lock.
        internal static void QueueUpgrade(SeriesCoverStore store, string title, int showId, string originalUrl)
        {
            string key = SeriesCoverStore.NormalizeShowIdentity(title);
            Uri original = TvMazeImage(originalUrl);
            if (store == null || key == null || showId <= 0 || original == null) return;
            lock (gate)
            {
                if (!waiting.ContainsKey(key)) order.Enqueue(key);
                waiting[key] = new PendingUpgrade(store, title, showId, original);
                if (!running) running = ThreadPool.QueueUserWorkItem(RunPending);
            }
        }

        static void RunPending(object ignored)
        {
            while (true)
            {
                string key;
                PendingUpgrade work;
                lock (gate)
                {
                    if (order.Count == 0)
                    {
                        running = false;
                        return;
                    }
                    key = order.Dequeue();
                    work = waiting[key];
                    waiting.Remove(key);
                }

                try
                {
                    string expected = work.Store.GetCommittedTvMazePosterAsset(work.Title, work.ShowId);
                    if (expected == null) continue;
                    byte[] bytes = GetOriginal(work.Original);
                    if (bytes == null) continue;
                    lock (gate)
                        if (waiting.ContainsKey(key)) continue;

                    work.Store.TryUpgradeCommittedTvMazePoster(work.Title, work.ShowId, expected, bytes);
                }
                catch (Exception error)
                {
                    FeatureLog.Error("save original series poster", error);
                }
            }
        }

        internal static byte[] GetOriginal(Uri uri)
        {
            MovieWebTransport.Response response = MovieWebTransport.Get(uri.Host, uri.PathAndQuery,
                SeriesCoverStore.MaximumTvMazeOriginalBytes, "image/jpeg, image/png", null);
            if (response.Status != 200 || response.ContentType == null || response.Bytes == null) return null;
            int end = response.ContentType.IndexOf(';');
            string mime = (end < 0 ? response.ContentType : response.ContentType.Substring(0, end)).Trim();
            return String.Equals(mime, "image/jpeg", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(mime, "image/png", StringComparison.OrdinalIgnoreCase) ? response.Bytes : null;
        }
    }
}
