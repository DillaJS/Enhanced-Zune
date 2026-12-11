# Installing the December 2026 update

These instructions apply to the December Setup and its matching Recovery tool. For older packages, see the [RC7 installation guide](docs/INSTALLING-RC7.md).

1. Compare **Enhanced-Zune-Setup.exe** against the SHA-256 in the release checksum file.
2. Close Zune normally. Open Setup and select **Install**. Approve the Windows prompt if shown.
3. On a fresh PC, Setup can run the included original Microsoft x64 Zune installer. It can enable missing Windows media components and install the bundled .NET Desktop Runtime required by the enhancement helpers. Windows may need an internet connection to retrieve optional components.
4. Wait for Setup to finish, then open Zune. Keep the backup Setup created for program recovery.

Setup supports recognized existing Microsoft and Enhanced Zune installations and is designed to preserve the Collection and user choices. Read any compatibility message if the installed files differ from recognized inputs.

## Fresh defaults

On a standard detected machine, a fresh profile starts with the Dark theme, Auto UI scale, Premium image quality, a 200% maximum music volume, the Radio tab shown, and automatic artist-photo downloads, Smart DJ analysis and background thumbnail preparation enabled. Saving a cover can also update compatible music files by default. Screen graphics uses Zune’s hardware detection.

On constrained or unclassified machines, Setup chooses Basic image quality and turns off those three optional background tasks. Display and Light mode settings can be adjusted afterward.

## Recover program files

Use **Enhanced-Zune-Recovery.exe** from the same package as Setup. Close Zune, then select the matching Setup backup when asked. Recovery verifies the backup before restoring program and helper files. Keep a separate backup of your media and Collection.
