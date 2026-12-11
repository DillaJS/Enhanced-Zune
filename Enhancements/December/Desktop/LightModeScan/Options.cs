using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace EnhancedZune.LightMode
{
    public static class Options
    {
        internal const string RegistryPath = @"Software\Microsoft\Zune\LightMode";
        private static readonly string[] Names =
        {
            "AutomaticLibraryScansDisabled", "OptionalBackgroundTasksDisabled", "AutomaticDeviceSyncDisabled"
        };

        private static readonly object Gate = new object();
        private static volatile int enabledFlags = ReadFlags();

        public static event EventHandler Changed;

        public static bool AutomaticLibraryScansDisabled { get { return IsEnabled(0); } }
        public static bool OptionalBackgroundTasksDisabled { get { return IsEnabled(1); } }
        public static bool AutomaticDeviceSyncDisabled { get { return IsEnabled(2); } }

        internal static bool IsEnabled(int index)
        {
            return (enabledFlags & (1 << index)) != 0;
        }

        internal static void Commit(int index, bool enabled)
        {
            lock (Gate)
            {
                if (IsEnabled(index) == enabled)
                    return;

                if (index == 0 && enabled)
                    LibraryScan.EnsureAvailable();

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                    key.SetValue(Names[index], enabled ? 1 : 0, RegistryValueKind.DWord);

                int flag = 1 << index;
                enabledFlags = enabled ? enabledFlags | flag : enabledFlags & ~flag;
            }

            EventHandler changed = Changed;
            if (changed != null)
                changed(null, EventArgs.Empty);
        }

        private static int ReadFlags()
        {
            int result = 0;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                {
                    if (key == null)
                        return 0;

                    for (int index = 0; index < Names.Length; index++)
                    {
                        object value = key.GetValue(Names[index]);
                        if (value is int && (int)value == 1)
                            result |= 1 << index;
                    }
                }
            }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
            catch (SecurityException) { return 0; }
            return result;
        }
    }
}
