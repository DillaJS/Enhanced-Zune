using System;
using System.Diagnostics;
using System.IO;

namespace EnhancedZune.CombinedSetup {
 internal static class SetupLaunch {
  // Only the ordinary parent handles the worker's exit code 10. The worker
  // must not be started directly by a private update script.
  internal static void OpenZune(string programRoot) {
   if (WindowsComponents.Elevated)
    throw new InvalidOperationException("Open Zune requires the ordinary setup launcher.");
   string root = Path.GetFullPath(programRoot);
   string executable = Path.Combine(root, "Zune.exe");
   if (!File.Exists(executable))
    throw new FileNotFoundException("Zune could not be found in the installation folder.", executable);
   Process.Start(new ProcessStartInfo(executable) {
    UseShellExecute = true,
    WorkingDirectory = root
   });
  }
 }
}
