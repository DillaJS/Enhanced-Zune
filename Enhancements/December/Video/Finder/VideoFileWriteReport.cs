using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Microsoft.Iris;

namespace EnhancedZune.VideoInfo
{
    internal enum VideoTagOutcome { NotWritten, Partial, Unconfirmed }

    internal sealed class VideoFileWriteReport
    {
        sealed class Problem
        {
            internal readonly string File;
            internal readonly VideoTagOutcome Outcome;
            internal readonly string Reason;
            internal readonly IList<string> Fields;

            internal Problem(string file, VideoTagOutcome outcome, string reason, IList<string> fields)
            {
                File = file;
                Outcome = outcome;
                Reason = reason;
                Fields = fields;
            }
        }

        const string Saved = "Your changes were saved in Zune.";
        const string Title = "Video file tags";
        readonly List<Problem> problems = new List<Problem>();

        internal int Count { get { return problems.Count; } }
        internal string FirstReason { get { return problems[0].Reason; } }

        internal void Add(VideoFileEdit file, VideoTagOutcome outcome, string reason, IList<string> fields)
        {
            if (String.IsNullOrEmpty(reason))
                reason = outcome == VideoTagOutcome.Unconfirmed ? "The file writer did not provide a verified result." :
                    "Zune could not write the requested video tags.";
            problems.Add(new Problem(file.DisplayPath, outcome, reason, fields));
        }

        internal void Add(VideoFileWriteReport report)
        {
            problems.AddRange(report.problems);
        }

        internal void AddBatch(IEnumerable<VideoFileEdit> files, VideoTagOutcome outcome, string reason)
        {
            foreach (VideoFileEdit file in files) Add(file, outcome, reason, null);
        }

        internal string Summary
        {
            get
            {
                int unconfirmed = 0;
                foreach (Problem problem in problems)
                    if (problem.Outcome == VideoTagOutcome.Unconfirmed) unconfirmed++;
                int unsaved = problems.Count - unconfirmed;
                string summary = Saved;
                if (unsaved != 0)
                    summary += " Some changes could not be saved to " + FileCount(unsaved) + ".";
                if (unconfirmed != 0)
                    summary += " Zune could not verify the changes to " + FileCount(unconfirmed) + ".";
                return summary;
            }
        }

        static string FileCount(int count)
        {
            return count == 1 ? "1 video file" : count + " video files";
        }

        internal string DetailText
        {
            get
            {
                StringBuilder text = new StringBuilder();
                foreach (Problem problem in problems)
                {
                    if (text.Length > 0) text.AppendLine();
                    text.AppendLine(problem.File);
                    text.Append(DescribeProblem(problem));
                }
                return text.ToString();
            }
        }

        static string DescribeProblem(Problem problem)
        {
            StringBuilder text = new StringBuilder();
            switch (problem.Outcome)
            {
                case VideoTagOutcome.NotWritten:
                    text.AppendLine("Could not save changes to this file.");
                    break;
                case VideoTagOutcome.Partial:
                    text.AppendLine("Some requested fields could not be saved to this file.");
                    break;
                default:
                    text.AppendLine("File changes could not be verified.");
                    break;
            }
            text.AppendLine(problem.Reason);
            if (problem.Fields != null && problem.Fields.Count > 0)
            {
                text.Append("Fields skipped in the file update");
                foreach (string field in problem.Fields)
                    text.Append("\r\n  ").Append(FieldName(field));
                text.AppendLine();
            }
            return text.ToString();
        }

        static string FieldName(string field)
        {
            switch (field)
            {
                case "ArtistName": return "Artist";
                case "CategoryId": return "Video type";
                case "ComposerName": return "Composer";
                case "ConductorName": return "Conductor";
                case "EpisodeNumber": return "Episode number";
                case "ReleaseDate": return "Release date";
                case "SeasonNumber": return "Season number";
                case "SeriesTitle": return "Series";
                default: return field;
            }
        }

        internal void Show()
        {
            Command details = new Command(null, "VIEW DETAILS", delegate
            {
                Microsoft.Iris.Application.DeferredInvoke(delegate(object unused) { ShowDetails(); }, null);
            });
            details.Available = true;
            UIXControls.MessageBox.Show(Title, Summary, details, "OK", false);
        }

        void ShowDetails()
        {
            try
            {
                ArrayList rows = new ArrayList(problems.Count);
                foreach (Problem problem in problems)
                    rows.Add(new VideoFileWriteDetailRow(problem.File, DescribeProblem(problem).TrimEnd('\r', '\n')));
                VideoFileWriteDetailsDialog details = new VideoFileWriteDetailsDialog(Title, Summary,
                    ArrayList.ReadOnly(rows), Summary + "\r\n\r\n" + DetailText);
                details.Show();
            }
            catch (Exception error)
            {
                FeatureLog.Error("show video tag details", error);
            }
        }
    }
}
