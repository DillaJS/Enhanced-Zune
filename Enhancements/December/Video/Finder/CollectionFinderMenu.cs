using System;
using System.Collections;
using System.Reflection;
using Microsoft.Iris;
using MicrosoftZuneLibrary;
using ZuneUI;

namespace EnhancedZune.VideoInfo
{
    public static partial class VideoInfoEntry
    {
        private static class MenuProxy
        {
            private const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic;
            private static readonly Type ProxyType = typeof(ModelItem).Assembly.GetType(
                "Microsoft.Iris.Markup.AssemblyLoadResult", true);
            private static readonly MethodInfo UnwrapMethod = ProxyType.GetMethod(
                "UnwrapObject", Flags, null, new Type[] { typeof(object) }, null);
            private static readonly MethodInfo WrapMethod = ProxyType.GetMethod(
                "WrapObject", Flags, null, new Type[] { typeof(object) }, null);
            private static readonly Type NotifyListType = typeof(ModelItem).Assembly.GetType(
                "Microsoft.Iris.ModelItems.NotifyList", true);
            private static readonly Type ReverseListType = typeof(ModelItem).Assembly.GetType(
                "Microsoft.Iris.Markup.AssemblyObjectProxyHelper+ReverseProxyList", true);

            internal static bool IsReverseList(IList value)
            {
                return value != null && value.GetType() == ReverseListType;
            }

            internal static IList NativeList(IList value)
            {
                return IsReverseList(value) ? (IList)Wrap(value) : value;
            }

            internal static IList MakeNativeList(IList values)
            {
                return (IList)Activator.CreateInstance(NotifyListType, new object[] { values });
            }

            internal static object Unwrap(object value)
            {
                return UnwrapMethod.Invoke(null, new object[] { value });
            }

            internal static object Wrap(object value)
            {
                return WrapMethod.Invoke(null, new object[] { value });
            }
        }

        private sealed class CollectionFinderMenuCommand : MenuItemCommand
        {
            private readonly IList items;
            private readonly IList sourceList;
            private readonly bool disableSourceListRefresh;

            internal CollectionFinderMenuCommand(
                IList items, IList sourceList, bool disableSourceListRefresh)
                : base("Find video info")
            {
                this.items = items;
                this.sourceList = sourceList;
                this.disableSourceListRefresh = disableSourceListRefresh;
                Invoked += Open;
            }

            private void Open(object sender, EventArgs args)
            {
                OpenCollectionFinder(items, sourceList, disableSourceListRefresh);
            }
        }

        public static IList AddCollectionFinderMenu(
            IList options, MenuItemCommand edit, IList selectedItems, IList sourceList,
            bool onDevice, bool disableSourceListRefresh)
        {
            if (options == null)
                return null;

            // AssemblyMethodSchema already unwraps incoming Iris lists. Read their
            // original native rows to avoid unwrapping an IDisposable item twice.
            IList nativeOptions = MenuProxy.NativeList(options);
            IList nativeItems = MenuProxy.NativeList(selectedItems);
            ArrayList snapshot = null;
            if (!onDevice && edit != null && !edit.Hidden && edit.Available &&
                nativeItems != null && nativeItems.Count != 0)
            {
                snapshot = new ArrayList(nativeItems.Count);
                foreach (object selected in nativeItems)
                    snapshot.Add(selected as LibraryDataProviderListItem ?? MenuProxy.Unwrap(selected));
                if (!CanFindCollectionSelection(snapshot))
                    snapshot = null;
            }

            IList posterCommands = snapshot != null && snapshot.Count == 1 && IsLocalMoviesView() ?
                MoviePosterMenu.CreateCommands(snapshot) : null;

            ArrayList updated = null;
            bool added = false;
            for (int i = 0; i < nativeOptions.Count; i++)
            {
                object row = nativeOptions[i];
                object command = row as UIXControls.MenuItemCommand ?? MenuProxy.Unwrap(row);
                if (command is CollectionFinderMenuCommand || MoviePosterMenu.OwnsCommand(command))
                {
                    if (updated == null)
                        updated = CopyMenuPrefix(nativeOptions, i);
                    continue;
                }

                if (updated != null)
                    updated.Add(row);
                if (!added && snapshot != null && Object.ReferenceEquals(command, edit))
                {
                    if (updated == null)
                        updated = CopyMenuPrefix(nativeOptions, i + 1);
                    CollectionFinderMenuCommand finder = new CollectionFinderMenuCommand(
                        snapshot, sourceList, disableSourceListRefresh);
                    updated.Add(MenuProxy.Wrap(finder));
                    if (posterCommands != null)
                        foreach (object posterCommand in posterCommands)
                            updated.Add(MenuProxy.Wrap(posterCommand));
                    added = true;
                }
            }

            if (updated == null)
                return options;

            // Provide the native NotifyList through a reverse proxy only when
            // Iris will wrap the managed return value back to its native list.
            IList result = MenuProxy.MakeNativeList(updated);
            return MenuProxy.IsReverseList(options) ? (IList)MenuProxy.Unwrap(result) : result;
        }

        private static bool IsLocalMoviesView()
        {
            ZuneShell shell = ZuneShell.DefaultInstance;
            VideoLibraryPage page = shell == null ? null : shell.CurrentPage as VideoLibraryPage;
            return page != null && page.IsCurrentPage && !page.ShowDeviceContents && page.View == VideoLibraryView.Movies;
        }

        private static ArrayList CopyMenuPrefix(IList options, int count)
        {
            ArrayList updated = new ArrayList(options.Count + 1);
            for (int i = 0; i < count; i++)
                updated.Add(options[i]);
            return updated;
        }
    }
}
