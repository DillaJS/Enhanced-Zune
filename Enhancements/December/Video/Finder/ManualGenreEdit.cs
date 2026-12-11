using System;
using System.Collections;
using System.Collections.Generic;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    public static partial class ManualGenreEdit
    {
        private sealed class Additions
        {
            internal readonly WeakReference Draft;
            internal string Preview;
            internal string Selected;

            internal Additions(MetadataEditMedia draft)
            {
                Draft = new WeakReference(draft);
            }
        }

        private static readonly List<Additions> pending = new List<Additions>();

        private static Additions Find(MetadataEditMedia draft)
        {
            Additions result = null;
            for (int index = pending.Count - 1; index >= 0; index--)
            {
                Additions value = pending[index];
                object owner = value.Draft.Target;
                if (owner == null) pending.RemoveAt(index);
                else if (ReferenceEquals(owner, draft)) result = value;
            }
            return result;
        }

        public static void Choose(MetadataEditMedia draft, string selected)
        {
            MetadataEditProperty genre = GetGenre(draft);
            if (genre == null || String.IsNullOrEmpty(selected)) return;
            Choose(draft, genre, genre.Value, selected);
        }

        private static void Choose(MetadataEditMedia draft, MetadataEditProperty genre, string before, string selected)
        {
            Additions entry = Find(draft);
            if (entry != null && !String.Equals(before, entry.Preview, StringComparison.Ordinal))
            {
                pending.Remove(entry);
                entry = null;
            }

            // Stock can display a nonempty shared value when the first row is blank.
            // Use each row's own genres for any untouched multi-video selection.
            IList items = DraftAggregation.mediaList.GetValue(draft) as IList;
            bool perVideo = entry != null || (!genre.Modified && items != null && items.Count > 1);
            string result = Merge(genre, before, selected);
            if (result.Length > genre.Descriptor.MaxTextLength || !genre.Descriptor.IsValid(result, genre.State))
                return;
            bool markModified = false;
            if (perVideo)
            {
                string picked = Merge(genre, entry == null ? null : entry.Selected, selected);
                if (String.Equals(result, genre.OriginalValue, StringComparison.Ordinal))
                {
                    PropertySource source;
                    Dictionary<object, string> values;
                    if (!TryChanges(draft, genre, picked, out source, out values)) return;
                    markModified = values.Count > 0;
                }
                if (entry == null)
                {
                    entry = new Additions(draft);
                    pending.Add(entry);
                }
                entry.Preview = result;
                entry.Selected = picked;
            }
            genre.Value = result;
            if (markModified && !genre.Modified) DraftAggregation.SetFlags(genre, true, genre.Valid);
        }

        internal static bool Prepare(MetadataEditMedia draft)
        {
            Release(draft, false);
            MetadataEditProperty genre = GetGenre(draft);
            if (genre == null || !genre.Modified) return true;
            Additions entry = Find(draft);
            if (entry == null || genre.Value != entry.Preview)
            {
                genre.Value = Merge(genre, genre.Value, null);
                return genre.Valid;
            }

            PropertySource source;
            Dictionary<object, string> values;
            if (!TryChanges(draft, genre, entry.Selected, out source, out values)) return false;
            Editing.SourceField.SetValue(draft, new PreparedSource(source, genre.State, values));
            return true;
        }

        private static bool TryChanges(MetadataEditMedia draft, MetadataEditProperty genre, string picked,
            out PropertySource source, out Dictionary<object, string> values)
        {
            IList targets = DraftAggregation.mediaList.GetValue(draft) as IList;
            source = Editing.SourceField.GetValue(draft) as PropertySource;
            values = new Dictionary<object, string>();
            if (targets == null || source == null) return false;
            foreach (object item in targets)
            {
                string prior = genre.Descriptor.ConvertToString(source.Get(item, genre.Descriptor), genre.State);
                string result = Merge(genre, prior, picked);
                if (result.Length > genre.Descriptor.MaxTextLength || !genre.Descriptor.IsValid(result, genre.State))
                    return false;
                if (!String.Equals(prior, result, StringComparison.Ordinal)) values[item] = result;
            }
            return true;
        }

        internal static Dictionary<string, string> ForFile(MetadataEditMedia draft, object item, Dictionary<string, string> shared)
        {
            PreparedSource source = Editing.SourceField.GetValue(draft) as PreparedSource;
            if (source == null) return shared;
            Dictionary<string, string> row = new Dictionary<string, string>(shared, shared.Comparer);
            row.Remove("Genre");
            string value;
            if (source.Values.TryGetValue(item, out value)) row["Genre"] = value;
            return row;
        }

        internal static string ForFinder(MetadataEditMedia draft, MetadataEditProperty individual, string common)
        {
            Additions entry = Find(draft);
            MetadataEditProperty genre = GetGenre(draft);
            if (entry == null || genre == null || genre.Value != entry.Preview) return common;
            return Merge(individual, individual.Value, entry.Selected);
        }

        internal static void Release(MetadataEditMedia draft, bool committed)
        {
            if (!(draft is MetadataEditVideo)) return;
            PreparedSource source = Editing.SourceField.GetValue(draft) as PreparedSource;
            if (source != null) Editing.SourceField.SetValue(draft, source.Original);
            if (committed)
            {
                Additions entry = Find(draft);
                if (entry != null) pending.Remove(entry);
            }
        }

        private static MetadataEditProperty GetGenre(MetadataEditMedia draft)
        {
            return draft is MetadataEditVideo ? draft.GetProperty(MetadataEditMedia.GenreDescriptor) : null;
        }

        private static string Merge(MetadataEditProperty genre, string before, string added)
        {
            SortedDictionary<string, string> genres = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string input in new string[] { before, added })
            {
                if (String.IsNullOrEmpty(input) || input == genre.Descriptor.UnknownString ||
                    input == genre.Descriptor.MultiValueString) continue;
                foreach (string part in input.Split(';'))
                {
                    string label = part.Trim();
                    string key = String.Equals(label, "Science-Fiction", StringComparison.OrdinalIgnoreCase)
                        ? "Science Fiction" : label;
                    if (key.Length > 0 && !genres.ContainsKey(key)) genres.Add(key, label);
                }
            }
            return String.Join("; ", new List<string>(genres.Values).ToArray());
        }

        private sealed class PreparedSource : PropertySource
        {
            internal readonly PropertySource Original;
            internal readonly Dictionary<object, string> Values;
            private readonly object state;

            internal PreparedSource(PropertySource original, object state, Dictionary<object, string> values)
            {
                Original = original;
                this.state = state;
                Values = values;
            }

            public override bool NeedsCommit { get { return Original.NeedsCommit; } }
            public override object Get(object item, PropertyDescriptor property) { return Original.Get(item, property); }
            public override void Commit(object item) { Original.Commit(item); }

            public override void Set(object item, PropertyDescriptor property, object value)
            {
                if (property.DescriptorName == "Genre")
                {
                    string prepared;
                    if (Values.TryGetValue(item, out prepared))
                        Original.Set(item, property, property.ConvertFromString(prepared, state));
                    return;
                }
                Original.Set(item, property, value);
            }
        }
    }
}
