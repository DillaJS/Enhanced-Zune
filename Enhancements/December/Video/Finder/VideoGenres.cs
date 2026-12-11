using System;
using System.Collections;
using System.Collections.Generic;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    public static class VideoGenres
    {
        private static readonly string[] movieSuggestions = {
            "Action", "Adventure", "Animation", "Comedy", "Crime", "Documentary", "Drama",
            "Family", "Fantasy", "History", "Horror", "Music", "Mystery", "Romance",
            "Science Fiction", "Thriller", "TV Movie", "War", "Western"
        };

        private static readonly string[] tvSuggestions = {
            "Action", "Adventure", "Anime", "Children", "Comedy", "Crime", "Documentary", "Drama",
            "Espionage", "Family", "Fantasy", "Food", "History", "Horror", "Legal", "Medical", "Music",
            "Mystery", "Nature", "Romance", "Science Fiction", "Sports", "Supernatural", "Thriller",
            "Travel", "War", "Western"
        };

        private static readonly StringId[] supersededSuggestions = {
            StringId.IDS_VIDEO_GENRE_ACTION_ADVENTURE,
            StringId.IDS_VIDEO_GENRE_DOCUMENTARY_BIO,
            StringId.IDS_VIDEO_GENRE_FAMILY_CHILDREN,
            StringId.IDS_VIDEO_GENRE_SCIFI_FANTASY,
            StringId.IDS_VIDEO_GENRE_THRILLER_MYSTERY,
            StringId.IDS_VIDEO_GENRE_OTHER
        };

        public static IList MovieSuggestions { get { return Suggestions(GenreMetadataHelper.CannedMovieGenres, movieSuggestions); } }
        public static IList TvSuggestions { get { return Suggestions(GenreMetadataHelper.CannedTVGenres, tvSuggestions); } }
        public static IList OtherSuggestions { get { return Suggestions(GenreMetadataHelper.CannedOtherGenres, movieSuggestions); } }

        public static IList PickerSuggestions(StringSet merged)
        {
            string[] excluded = Array.ConvertAll<StringId, string>(supersededSuggestions, Shell.LoadString);
            StringSet choices = new StringSet();
            foreach (string value in merged.ToList())
            {
                if (Array.Exists(excluded, delegate(string label) {
                    return String.Equals(label, value, StringComparison.CurrentCultureIgnoreCase);
                })) continue;
                bool scienceFiction = String.Equals(value, "Science-Fiction", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(value, "Science Fiction", StringComparison.OrdinalIgnoreCase);
                choices.Add(scienceFiction ? "Science Fiction" : value);
            }
            return choices.ToList();
        }

        private static IList Suggestions(IList original, string[] additional)
        {
            SortedDictionary<string, string> names = new SortedDictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (string value in original)
                names[value] = value;
            foreach (string value in additional)
                if (!names.ContainsKey(value))
                    names[value] = value;
            return new List<string>(names.Values);
        }

        internal static string[] ReadProviderValues(object value)
        {
            List<string> result = new List<string>();
            Dictionary<string, bool> seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            List<object> values = value as List<object>;
            if (values == null)
            {
                AddValue(result, seen, value as string);
            }
            else
            {
                foreach (object item in values)
                    AddValue(result, seen, item as string);
            }
            return result.ToArray();
        }

        internal static string Join(string[] genres)
        {
            return genres == null ? String.Empty : String.Join("; ", genres);
        }

        private static void AddValue(List<string> result, Dictionary<string, bool> seen, string value)
        {
            if (String.IsNullOrEmpty(value))
                return;
            value = value.Trim();
            if (value.Length > 0 && value.IndexOfAny(new char[] { ';', '\r', '\n', '\0' }) < 0 && !seen.ContainsKey(value))
            {
                seen.Add(value, true);
                result.Add(value);
            }
        }
    }
}
