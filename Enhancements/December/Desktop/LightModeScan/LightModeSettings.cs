using System;
using System.IO;
using System.Security;
using Microsoft.Iris;
using UIXControls;
using ZuneUI;

namespace EnhancedZune.LightMode
{
    public static class LightModeSettings
    {
        private static readonly string[] Captions =
        {
            "Disable automatic library scans. Zune checks folders for added, removed, or changed files only when you choose Scan…. Edits you make in Zune still save right away.",
            "Disable optional background tasks. Start Smart DJ analysis and artist photo downloads yourself. Zune stays on your current screen when idle.",
            "Disable automatic device sync. Zune still detects your device. Choose Sync Now when you’re ready to sync."
        };

        private static SettingsSession session;
        private static readonly Command scan = new Command(null, "Scan…", delegate { new ScanDialog().Show(); });
        private static readonly BackgroundAvailability taskAvailability = new BackgroundAvailability();

        public static BooleanChoice LibraryScans { get { return GetOption(0); } }
        public static BooleanChoice BackgroundTasks { get { return GetOption(1); } }
        public static BooleanChoice DeviceSync { get { return GetOption(2); } }
        public static Command Scan { get { return scan; } }
        public static bool OptionalTasksControlAvailable { get { return !Options.OptionalBackgroundTasksDisabled; } }
        public static bool OptionalTasksControlPaused { get { return Options.OptionalBackgroundTasksDisabled; } }
        public static BackgroundAvailability TaskAvailability { get { return taskAvailability; } }

        private static BooleanChoice GetOption(int index)
        {
            Management management = ZuneShell.DefaultInstance.Management;
            if (session == null || !Object.ReferenceEquals(management, session.Management))
                session = new SettingsSession(management);
            return session.GetOption(index);
        }

        private sealed class SettingsSession
        {
            internal readonly Management Management;
            private readonly BooleanChoice[] choices = new BooleanChoice[Captions.Length];
            private readonly ProxySettingDelegate[] commits = new ProxySettingDelegate[Captions.Length];
            private bool synchronizing;

            internal SettingsSession(Management management)
            {
                Management = management;
                for (int index = 0; index < choices.Length; index++)
                {
                    int option = index;
                    commits[index] = delegate(object value) { Save(option, (bool)value); };
                    choices[index] = new BooleanChoice(null, Captions[index]);
                    choices[index].ChosenChanged += delegate { UpdatePending(option); };
                }
            }

            internal BooleanChoice GetOption(int index)
            {
                if (!Management.CommitList.ContainsKey(commits[index]))
                    ReadSaved(index);
                return choices[index];
            }

            private void ReadSaved(int index)
            {
                synchronizing = true;
                try { choices[index].Value = Options.IsEnabled(index); }
                finally { synchronizing = false; }
            }

            private void UpdatePending(int index)
            {
                if (synchronizing)
                    return;

                bool selected = choices[index].Value;
                if (selected == Options.IsEnabled(index))
                    Management.CommitList.Remove(commits[index]);
                else
                    Management.CommitList[commits[index]] = selected;
            }

            private void Save(int index, bool selected)
            {
                try { Options.Commit(index, selected); }
                catch (IOException error) { ReportSaveError(index, error); }
                catch (UnauthorizedAccessException error) { ReportSaveError(index, error); }
                catch (SecurityException error) { ReportSaveError(index, error); }
                catch (InvalidOperationException error) { ReportSaveError(index, error); }
            }

            private void ReportSaveError(int index, Exception error)
            {
                ReadSaved(index);
                MessageBox.Show("Light mode", "Zune couldn't save this setting. " + error.Message, (EventHandler)null);
            }
        }
    }

    public sealed class BackgroundAvailability : ModelItem
    {
        internal BackgroundAvailability()
        {
            Options.Changed += delegate
            {
                FirePropertyChanged("Available");
                FirePropertyChanged("Paused");
            };
        }

        public bool Available { get { return LightModeSettings.OptionalTasksControlAvailable; } }
        public bool Paused { get { return LightModeSettings.OptionalTasksControlPaused; } }
    }
}
