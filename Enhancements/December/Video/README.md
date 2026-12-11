# December video source

- [Native](Native) contains the x64 libmpv backend, track and chapter enumeration, volume and audio effects, and playback adjustment storage. The saved legacy zoom slot is retained for profile compatibility. The window’s size control owns magnification.
- [SizeRefresh](SizeRefresh) contains the managed adapter's size synchronization methods. It observes both window bounds and video stream dimensions, then applies the update from the UI dispatcher. Its declarations bind to existing adapter members.
- [Finder](Finder) contains the managed movie and TV metadata search, matching, batch review, episode assignment, provider integration, poster operations and portable tag-write coordination. It references Zune’s CLR 2.0 assemblies and uses a separately compiled UIX resource.
- [Metadata](Metadata) contains the original video tag-worker source for MP4, Matroska and ASF operations. It targets .NET 8 and restores [TagLibSharp 2.3.0](https://www.nuget.org/packages/TagLibSharp/2.3.0).

## Build the native backend

Use Zig 0.15.2 on x64 Windows, the compatible OriginalEvrSink import library, and libmpv development files for the pinned mpv revision. See the [binary notices](../../../docs/DECEMBER-BINARY-NOTICES.md) for the original archive hash and build recipe. That archive omits the Direct3D 11 header. Add the matching upstream header to its own `include/mpv` directory before building. [Publisher release](https://github.com/zhongfly/mpv-winbuild/releases/tag/2026-11-02-a687796d9d) · [Direct3D 11 header](https://github.com/mpv-player/mpv/blob/a687796d9d0efded1787d497167facd462b8f2ee/include/mpv/render_d3d11.h)

Run from this directory with caller-provided paths. The output goes to your working directory.

~~~powershell
$mpv = 'D:/build-inputs/libmpv'
$sink = 'D:/build-inputs/OriginalEvrSink.dll.a'
zig cc -target x86_64-windows-gnu -std=c11 -O2 -Wall -Wextra -Werror -shared Native/ZuneMpvBackend.c Native/ZuneTracks.c Native/ZuneChapters.c Native/ZuneMpvBackend.def -o ZuneMpvBackend.dll $sink "$mpv/libmpv.dll.a" "-I$mpv/include" -lole32 -ladvapi32 -ldxguid
dotnet build Metadata/Worker/Worker.csproj -c Release
~~~

The native source is from the release-qualified build of `ZuneMpvBackend.dll` (SHA-256 `8AE89EBA36D7C87E35651C80B59AAFAD83BDD748CF7E650463FF2260D384C3D6`). The qualification compared the preceding binary’s imports and exports and ran 53 native persistence checks. The source package rebuild matched the shipped binary after excluding the linker timestamps and debug GUID. The x64 machine type, imports and exports matched exactly. The Finder managed sources were inputs to `ZuneVideoInfo.dll` (SHA-256 `4212CE522389679D1D133EDA1053D9A6D73FF3122AC7F10D5F727BD9A5261C85`). Its integrated build requires Zune references, the layout and resources, and the existing signing identity. The managed Finder and portable video tag-worker source each compiled. The Finder DLL was compiled unsigned for this check. The portable worker uses the supplied NuGet package reference. Use the approved bundle for the signed and frozen integration files.
