using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Iris;
using UIXControls;

namespace EnhancedZune.LightMode
{
    public sealed class ScanDialog : DialogHelper
    {
        private static readonly string[] Sections = { "Music", "Pictures", "Videos", "Podcasts" };
        private static readonly int[] MediaTypes =
        {
            (int)EMediaTypes.eMediaTypeAudio, (int)EMediaTypes.eMediaTypeImage,
            (int)EMediaTypes.eMediaTypeVideo, (int)EMediaTypes.eMediaTypePodcastEpisode
        };
        private readonly Command[] tabs;
        private int current;
        private bool closed;
        private string status = String.Empty;

        public ScanDialog() : base("res://ZuneShellResources!LightMode.uix#ScanLibrary")
        {
            tabs = new Command[Sections.Length];
            for (int index = 0; index < tabs.Length; index++)
            {
                int tab = index;
                tabs[index] = new Command(null, Sections[index], delegate { Select(tab); });
            }
            tabs[0].Selected = true;
            ScanAll = new Command(null, "Scan all folders", delegate { RequestScan(MediaTypes[current], null); });
            ScanSelected = new Command(null, "Scan selected folders…", delegate { Pick(); });
            CloseCommand = new Command(null, "Close", delegate { Close(); });
            Cancel.Invoked += delegate { Close(); };
        }

        public Command Music { get { return tabs[0]; } }
        public Command Pictures { get { return tabs[1]; } }
        public Command Videos { get { return tabs[2]; } }
        public Command Podcasts { get { return tabs[3]; } }
        public Command ScanAll { get; private set; }
        public Command ScanSelected { get; private set; }
        public Command CloseCommand { get; private set; }
        public string ScanAllText { get { return "Scans all the folders already included for " + Sections[current] + "."; } }
        public string Status { get { return status; } }

        private void Select(int next)
        {
            if (current == next)
                return;

            tabs[current].Selected = false;
            current = next;
            tabs[current].Selected = true;
            SetStatus(String.Empty);
            FirePropertyChanged("ScanAllText");
        }

        private void Pick()
        {
            ScanSelected.Available = false;
            int tab = current;
            try
            {
                FolderPicker.Show(delegate(string[] folders, Exception error)
                {
                    if (closed)
                        return;

                    ScanSelected.Available = true;
                    if (error != null)
                        ShowError(error);
                    else if (folders != null)
                        ConfirmFolders(tab, folders);
                });
            }
            catch (Exception error)
            {
                ScanSelected.Available = true;
                ShowError(error);
            }
        }

        private void ConfirmFolders(int tab, string[] folders)
        {
            try
            {
                int mediaType = MediaTypes[tab];
                List<string> outside = new List<string>();
                foreach (string folder in folders)
                {
                    LibraryScan.ValidateFolderChoice(mediaType, folder);
                    if (!LibraryScan.IsIncluded(mediaType, folder))
                        outside.Add(folder);
                }

                if (outside.Count == 0)
                {
                    RequestScan(mediaType, folders);
                    return;
                }

                string section = Sections[tab];
                string confirmation = outside.Count == 1
                    ? "This folder is outside your " + section + " folders. Add it to " + section + " and scan it along with its subfolders?"
                    : "These folders are outside your " + section + " folders. Add them to " + section + " and scan them along with their subfolders?";
                string message = String.Join(Environment.NewLine, outside.ToArray()) +
                    Environment.NewLine + Environment.NewLine + confirmation;
                Command add = new Command(null, "Add and scan", delegate { AddAndScan(mediaType, folders, outside); });
                MessageBox.Show("Add folder", message, add, "Cancel", false);
            }
            catch (Exception error) { ShowError(error); }
        }

        private void AddAndScan(int mediaType, string[] folders, List<string> outside)
        {
            try
            {
                foreach (string folder in outside)
                {
                    // A preceding choice may already have included this subfolder.
                    if (!LibraryScan.IsIncluded(mediaType, folder))
                        LibraryScan.AddFolder(mediaType, folder);
                }
                RequestScan(mediaType, folders);
            }
            catch (Exception error) { ShowError(error); }
        }

        private void RequestScan(int mediaType, string[] folders)
        {
            try
            {
                LibraryScan.Scan(mediaType, folders, delegate(Exception error)
                {
                    if (!closed)
                        SetStatus(String.Empty);
                    ShowError(error);
                });
                SetStatus("Scan requested.");
            }
            catch (Exception error) { ShowError(error); }
        }

        private void SetStatus(string value)
        {
            status = value;
            FirePropertyChanged("Status");
        }

        private static void ShowError(Exception error)
        {
            MessageBox.Show("Scan library", error.GetBaseException().Message, (EventHandler)null);
        }

        private void Close()
        {
            closed = true;
            Hide();
        }
    }
}
