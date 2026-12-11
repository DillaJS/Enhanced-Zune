# December desktop additions

This folder contains original Enhanced Zune source for the accepted December desktop fixes. These tools rebuild individual components from the indicated local baselines. The full installer is built separately as described in the root build notes. The source here uses locally supplied Zune binaries and resources, and signed managed outputs require the project signing key. See the [license scope](../../../LICENSE-SCOPE.md) for the boundaries of the project's 0BSD license.

| Folder | Source included | Input required |
| --- | --- | --- |
| `NativeAutoScale` | Exact renderer byte patch. Missing or invalid scale follows the existing Windows DPI branch. All explicit choices keep their previous behavior. | The supported R3 `UIXRender.dll`. |
| `ManagedAutoScale` | Exact managed scale reader, setter, restart snapshot and Quickplay artwork patch. | The supported R3 staging tree containing `Program` and `User`, plus the project signing key. |
| `BuiltInZero` | Low-level style leaf patch. The fallback uses black Zero in Dark and white Zero in White. The separate Quickplay backdrop remains on its existing branch. | The supported locally extracted `STYLES.UIX` and its `_DATATABLE.UIB`. |
| `ThemeResources` | Resource generator for the 30 qualified Bass Boost, podcast speed and slideshow slider images. It reads the existing controls from a supplied DLL, preserves alpha, and checks the known output resource hashes. | The sanitized R4 `ZuneShellResources.dll`, which already includes the Zero fix. |
| `ThemeControls` | Managed theme selection for the new control variants and the drag-volume readout. | The R4 Auto-scale settings helper, the supported R4 music transport, and the project signing key. |
| `SlideshowCaptions` | Managed patch for Fast, Slow and the seconds caption. It follows the actual slider surface in Pictures and when a photo is open. | The settings helper built by `ThemeControls` and the project signing key. |
| `MusicBoostFill` | Managed patch that keeps the Music volume fill theme-correct across 100%. The existing Video palette is preserved. | The transport built by `ThemeControls` and the project signing key. |
| `LightModeVideoThumbnail` | Managed patch that connects optional background thumbnail work to Light mode. It retains the saved Video preference and the existing worker lifecycle. | The accepted predecessor `ZuneVideoSeries.dll`, `ZuneLightMode.dll`, and the project signing key. |
| `LightModeScan` | Managed settings, dialog and Windows folder picker source, plus the accepted Video manual-scan path. | Zune’s CLR2 assemblies, the Light mode dialog resource and the runtime’s native scanner and recognition modules. The integration inputs are separate from this managed source slice. |

## Working with the sources

Run the commands from this folder and use new files or directories for output. The Python native and style patchers use the standard library. The Windows theme resource generator also uses the packages pinned in `ThemeResources/requirements.txt`. The managed patch projects target .NET 8 with Mono.Cecil 0.11.6. Their generated helpers are built from their original CLR2-compatible base assemblies. Input hashes are checked by each patcher before it changes a file.

```powershell
py NativeAutoScale/PatchNativeFallback.py input/UIXRender.dll output/UIXRender.dll
py BuiltInZero/PatchFallback.py input/STYLES.UIX input/_DATATABLE.UIB output/STYLES.UIX
py -m pip install -r ThemeResources/requirements.txt
py ThemeResources/BuildThemeResources.py input/ZuneShellResources.dll output/ZuneShellResources.dll

dotnet run --project ManagedAutoScale -- input/r3 output/scale <signing-key>
dotnet run --project ThemeControls -- input/r4/Program output/theme <signing-key>
dotnet run --project SlideshowCaptions -- output/theme/ZuneScalingSettings.dll output/final/ZuneScalingSettings.dll <signing-key>
dotnet run --project MusicBoostFill -- output/theme/ZuneModernMusicTransport.dll output/final/ZuneModernMusicTransport.dll <signing-key>
dotnet run --project LightModeVideoThumbnail -- input/ZuneVideoSeries.dll input/ZuneLightMode.dll <signing-key> output/ZuneVideoSeries.dll
```

Replace `<signing-key>` with the path to an authorized local signing key for the supported project assembly identity. The key is a maintainer input. The Light mode thumbnail tool produces a fresh module ID each time, so its output hash can differ while the patch scope and behavior match. The `LightModeScan` directory provides the original managed implementation for inspection and integration into a compatible build. The files compile together with the .NET Framework 3.5 C# compiler for x64 against locally supplied `UIX.dll`, `UIXControls.dll`, `ZuneDBApi.dll` and the compatible `ZuneShell.dll`. The signed integration uses the original Zune library and scanner contracts.

Supply the required build tools and local Zune inputs separately. This folder contains only source and expected hashes. For the theme resource build, start with the exact sanitized DLL so its custom slots are already empty.
