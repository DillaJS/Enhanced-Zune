using System;
using System.Collections;
using Microsoft.Iris;
using UIXControls;

namespace EnhancedZune.VideoInfo
{
    public sealed class VideoFileWriteDetailRow
    {
        private readonly string file;
        private readonly string description;

        internal VideoFileWriteDetailRow(string file, string description)
        {
            this.file = file;
            this.description = description;
        }

        public string File { get { return file; } }
        public string Description { get { return description; } }
    }

    public sealed class VideoFileWriteDetailsDialog : DialogHelper
    {
        private readonly string title;
        private readonly string summary;
        private readonly string reportText;
        private readonly IList rows;
        private readonly Command copyDetails;
        private readonly Command close;

        internal VideoFileWriteDetailsDialog(string title, string summary, IList rows, string reportText)
            : base("res://ZuneShellResources!VideoTagDetails.uix#TagDetailsContentUI")
        {
            this.title = title;
            this.summary = summary;
            this.rows = rows;
            this.reportText = reportText;
            copyDetails = new Command(null, "Copy details", CopyReport);
            close = new Command(null, "OK", OnClose);
            Cancel.Invoked += OnClose;
        }

        public string Title { get { return title; } }
        public string Summary { get { return summary; } }
        public IList Rows { get { return rows; } }
        public Command CopyDetails { get { return copyDetails; } }
        public Command Close { get { return close; } }

        private void CopyReport(object sender, EventArgs args)
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText(reportText);
            }
            catch (System.Runtime.InteropServices.ExternalException error)
            {
                FeatureLog.Error("copy video tag details", error);
            }
        }

        private void OnClose(object sender, EventArgs args)
        {
            Cancel.Invoked -= OnClose;
            Hide();
        }
    }
}
