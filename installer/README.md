# Full Windows installer and Recovery source

This directory contains the source used to build the x64 Setup and Recovery tools for `enhanced-zune-final-2026-12-11`. Setup installs the frozen enhancement bundle and, when needed, starts the original Zune installer and adds the required Windows components. Recovery uses the same manifest to restore program and helper files from a matching Setup backup.

## Build inputs

Use x64 Windows, PowerShell 7, .NET Framework 4.x, and the x64 .NET SDK 8.0.428 in the standard Windows location. Supply the frozen enhancement archive, original Microsoft installer media, .NET Desktop Runtime installer, matching release manifest, and installer artwork in a separate directory outside the checkout. The exact sizes and SHA-256 values are in [frozen-inputs.json](frozen-inputs.json).

```text
Inputs/
  setup/
    payload.zip
    original-zune-x64.zip
  release-payload/
    release-manifest.json
  prerequisites/
    windowsdesktop-runtime-8.0.31-win-x64.exe
  visual-reference/
    Installer.ico
    zunesetup_exe-2-410x152.png
    zunesetup_exe-3-90x35.png
    zunesetup_exe-5-62x25.png
    zunesetup_exe-6-62x25.png
    zunesetup_exe-17-360x5.png
    zunesetup_exe-18-360x5.png
  recovery/assets/
    Recovery.ico
    zunesetup_exe-2-410x152.png
    zunesetup_exe-3-90x35.png
    zunesetup_exe-5-62x25.png
    zunesetup_exe-6-62x25.png
```

The release manifest is the frozen companion to the file inside `payload.zip`. Supply the archive as recorded in the input list. Repacking it changes the archive hash even when individual file contents are identical. The stock media inventory and the Windows component commands are part of the installer source here.

## Rebuild

From the repository root, run:

```powershell
pwsh -File ./installer/Build.ps1 -InputDirectory 'D:/Enhanced-Zune/Inputs' -OutputDirectory 'D:/Enhanced-Zune/Rebuilt'
```

The command verifies the supplied inputs, builds both executables and checks the actual embedded Setup bundle and the Recovery manifest before exporting `Enhanced-Zune-Setup.exe`, `Enhanced-Zune-Recovery.exe`, and `SHA256SUMS.txt`. It reports each rebuilt file's SHA-256 and whether its bytes match the original final release. Use a fresh output directory when repeating a build.

The documented rebuild verified all 344 enhancement files, all 56 original installer files, the bundled runtime, and matching embedded manifests. Recovery reproduced byte-for-byte. The published Setup source uses a generic Windows profile-path check in the bundle verifier. That source change gives the rebuilt Setup a different SHA-256 from the original final EXE while preserving the exact frozen payload, Microsoft media, runtime, and release manifest.
