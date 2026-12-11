using System;
using System.Collections;
using System.Diagnostics;
using System.Windows.Forms;
using EnhancedZune.SeriesArt;
using MicrosoftZuneLibrary;
using UIXControls;

namespace EnhancedZune.VideoInfo
{
    public static class MoviePosterMenu
    {
        public static IList CreateCommands(IList items)
        {
            ArrayList commands = new ArrayList(2);
            try
            {
                if (items == null || items.Count != 1) return commands;
                LibraryDataProviderListItem movie = items[0] as LibraryDataProviderListItem;
                if (movie == null || movie.TypeName != "Video" || !Object.Equals(movie.GetProperty("CategoryId"), 8))
                    return commands;
                object id = movie.GetProperty("LibraryId");
                if (!(id is int) || (int)id <= 0) return commands;
                int videoId = (int)id;
                string path = VideoInfoEntry.ResolveLocalMoviePath(videoId, movie.GetProperty("FilePath") as string);
                Uri fileUri;
                if (!Uri.TryCreate(path, UriKind.Absolute, out fileUri) || !fileUri.IsFile) return commands;

                MoviePosterStore store = MoviePosterStore.OpenDefault();
                bool canRestore;
                store.Resolve(videoId, path, out canRestore);
                MoviePosterCommand change = new MoviePosterCommand("Change poster",
                    delegate { PickPoster(store, videoId, path); });
                MoviePosterCommand restore = new MoviePosterCommand("Restore original poster",
                    delegate { store.RestoreDownloadedPoster(videoId, path); });
                restore.Available = canRestore;
                commands.Add(change);
                commands.Add(restore);
            }
            catch (Exception error) { FeatureLog.Error("movie poster menu", error); }
            return commands;
        }

        internal static bool OwnsCommand(object command)
        {
            return command is MoviePosterCommand;
        }

        private sealed class MoviePosterCommand : MenuItemCommand
        {
            internal MoviePosterCommand(string description, EventHandler action) : base(description)
            {
                Invoked += action;
            }
        }

        private static void PickPoster(MoviePosterStore store, int videoId, string moviePath)
        {
            WindowOwner owner = new WindowOwner();
            try
            {
                using (OpenFileDialog dialog = new OpenFileDialog())
                {
                    dialog.Title = "Change poster";
                    dialog.Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.webp";
                    dialog.CheckFileExists = true;
                    dialog.RestoreDirectory = true;
                    if (dialog.ShowDialog(owner) == DialogResult.OK &&
                        !store.SetCustomPoster(videoId, moviePath, dialog.FileName))
                        ShowInvalidImage(owner);
                }
            }
            catch (Exception error)
            {
                FeatureLog.Error("set movie poster", error);
                ShowInvalidImage(owner);
            }
        }

        private static void ShowInvalidImage(IWin32Window owner)
        {
            UIXControls.MessageBox.Show("Change poster", "This image could not be used as a poster.", null,
                UIXControls.DialogHelper.DialogOk, false);
        }

        private sealed class WindowOwner : IWin32Window
        {
            public IntPtr Handle
            {
                get
                {
                    using (Process process = Process.GetCurrentProcess())
                        return process.MainWindowHandle;
                }
            }
        }
    }
}
