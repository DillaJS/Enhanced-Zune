using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Iris;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    internal sealed class VideoFileEdit
    {
        static readonly string[] standardFields = new string[] {
            "Title", "ArtistName", "Genre", "ComposerName", "ConductorName",
            "CategoryId", "SeriesTitle", "SeasonNumber", "EpisodeNumber", "ReleaseDate", "Description"
        };

        internal readonly string Path;
        internal readonly string DisplayPath;
        internal readonly int MediaId;
        internal readonly Dictionary<string, string> Changes;
        internal readonly Dictionary<string, string> Context;
        long ticket;
        internal bool Approved;
        internal string PreparationFailure;

        VideoFileEdit(int mediaId, DataProviderObject video, Dictionary<string, string> changes,
            Dictionary<string, string> context)
        {
            MediaId = mediaId;
            Changes = changes;
            Context = context;
            string path;
            PreparationFailure = NativeVideoFileSave.BeginSave(mediaId, out path, out ticket);
            if (PreparationFailure == null) Path = path;
            DisplayPath = String.IsNullOrEmpty(path) ? DisplayName(video, mediaId) : path;
        }

        static string DisplayName(DataProviderObject video, int mediaId)
        {
            try
            {
                string path = video.GetProperty("FilePath") as string;
                if (!String.IsNullOrEmpty(path)) return path;
                string title = video.GetProperty("Title") as string;
                if (!String.IsNullOrEmpty(title)) return title;
            }
            catch (Exception error) { FeatureLog.Error("read video file name", error); }
            return "Video " + mediaId.ToString(CultureInfo.InvariantCulture);
        }

        internal void Complete(bool committed)
        {
            long active = ticket;
            ticket = 0;
            if (active == 0) return;
            Approved = NativeVideoFileSave.EndSave(active, committed) && committed;
            if (committed && !Approved)
                PreparationFailure = "Zune could not confirm the file's link to the Collection after saving the edits.";
        }

        internal static List<VideoFileEdit> CaptureManual(MetadataEditMedia model)
        {
            List<VideoFileEdit> edits = new List<VideoFileEdit>();
            if (!(model is MetadataEditVideo)) return edits;
            IList selected = DraftAggregation.mediaList.GetValue(model) as IList;
            if (selected == null) return edits;

            Dictionary<string, string> changed = ReadFields(model, null);
            if (changed.Count == 0) return edits;
            try
            {
                foreach (object item in selected)
                {
                    DataProviderObject video = item as DataProviderObject;
                    if (video == null) continue;
                    VideoFileEdit edit = Capture(video, ManualGenreEdit.ForFile(model, item, changed));
                    if (edit != null) edits.Add(edit);
                }
            }
            catch
            {
                foreach (VideoFileEdit edit in edits) edit.Complete(false);
                throw;
            }
            return edits;
        }

        internal static VideoFileEdit CaptureFinder(MetadataEditVideo model, object item, ICollection<string> approvedFields)
        {
            return Capture(item as DataProviderObject, ReadFields(model, approvedFields));
        }

        static VideoFileEdit Capture(DataProviderObject video, Dictionary<string, string> changed)
        {
            if (video == null) return null;
            object id = video.GetProperty("LibraryId");
            if (!(id is int) || (int)id <= 0) return null;
            if (changed.Count == 0)
            {
                FeatureLog.Write("video file tags no editable values id=" + id);
                return null;
            }
            // The ASF layout uses Title and SubTitle differently in its TV category.
            // Supply this context even when only one of the affected fields was edited.
            Dictionary<string, string> context = new Dictionary<string, string>();
            foreach (string name in new string[] { "Title", "SeriesTitle", "CategoryId" })
            {
                string value;
                if (!changed.TryGetValue(name, out value))
                    value = Serialize(name, video.GetProperty(name));
                if (!String.IsNullOrEmpty(value)) context.Add(name, value);
            }
            return new VideoFileEdit((int)id, video, changed, context);
        }

        static Dictionary<string, string> ReadFields(MetadataEditMedia model, ICollection<string> approvedFields)
        {
            Dictionary<string, string> changes = new Dictionary<string, string>();
            foreach (string field in standardFields)
            {
                MetadataEditProperty property = model.GetProperty(field);
                bool approved = approvedFields != null && approvedFields.Contains(field);
                if (property == null || (!property.Modified && !approved) || !property.Valid) continue;
                if (property.Value == property.Descriptor.MultiValueString &&
                    property.Descriptor.MultiValueString != property.Descriptor.UnknownString)
                    continue;

                // SP uses the existing Zune flag. Keep the numeric file field empty.
                if ((field == "EpisodeNumber" && EpisodeSpecial.IsLabel(property.Value)) ||
                    String.Equals(property.Value, property.Descriptor.UnknownString, StringComparison.Ordinal))
                    changes.Add(field, String.Empty);
                else
                    changes.Add(field, Serialize(field, property.ConvertToData()));
            }
            return changes;
        }

        static string Serialize(string field, object value)
        {
            if (value == null) return String.Empty;
            if (field == "ReleaseDate")
                return value is DateTime && (DateTime)value != DateTime.MinValue
                    ? ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : String.Empty;
            if (field == "EpisodeNumber" && value is int && (int)value <= 0)
                return String.Empty;
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? String.Empty;
        }
    }
}
