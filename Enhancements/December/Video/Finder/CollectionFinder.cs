using System;
using System.Collections;
using Microsoft.Iris;
using MicrosoftZuneLibrary;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    public static partial class VideoInfoEntry
    {
        internal static bool CanFindCollectionSelection(IList items)
        {
            if (items == null || items.Count == 0)
                return false;

            foreach (object item in items)
            {
                LibraryDataProviderListItem video = item as LibraryDataProviderListItem;
                if (video == null || !String.Equals(video.TypeName, "Video", StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        public static void OpenCollectionFinder(IList items, IList sourceList, bool disableSourceListRefresh)
        {
            if (!Application.IsApplicationThread || !CanFindCollectionSelection(items))
                return;

            ListReleaseBehaviorManager retention = new ListReleaseBehaviorManager();
            bool opened = false;
            try
            {
                ArrayList selection = new ArrayList(items);
                retention.KeepItemsInMemory(selection);
                MetadataEditVideo draft = new MetadataEditVideo(selection);
                if (draft.CreationFailed)
                    return;

                VideoEditContext context = Editing.CreateContext(draft, selection);
                Command validatedOK = new Command(draft as IModelItemOwner, "FINISH",
                    delegate(object sender, EventArgs args)
                    {
                        try
                        {
                            if (!ValidateForFinish(draft))
                                return;
                            if (!Editing.HasPendingOrModified(draft))
                            {
                                NativeSaveFailed(draft, null);
                                return;
                            }

                            if (disableSourceListRefresh && sourceList != null)
                                LibraryPage.DisableAutoRefresh(sourceList);
                            draft.Commit();
                            NativeSaveCompleted(draft);
                        }
                        catch (Exception error)
                        {
                            NativeSaveFailed(draft, error);
                        }
                    });

                FinderDialog dialog = new FinderDialog(context, validatedOK, retention);
                dialog.Show();
                opened = true;
            }
            catch (Exception error)
            {
                FeatureLog.Error("collection finder", error);
            }
            finally
            {
                if (!opened)
                    retention.RestoreDefaultBehavior();
            }
        }
    }
}
