# December binary dependency notices

The Setup bundle carries Microsoft Zune, enhancement binaries and their dependencies. Enhanced Zune’s own contributions use the licenses described in [LICENSE-SCOPE.md](../LICENSE-SCOPE.md).

The release includes a **Third-Party Notices** ZIP with the notices shipped in the verified payload and the upstream mpv copyright and license files. [Download notices](https://github.com/DillaJS/Enhanced-Zune/releases/download/v2026.12.11/Enhanced-Zune-December-2026-Third-Party-Notices.zip)

## libmpv

The bundled `EnhancedVideo/libmpv-2.dll` is the full GPL x64 build of mpv at commit `a687796d9d0efded1787d497167facd462b8f2ee`. The DLL’s SHA-256 is `38CBB7119EBA1ADE5DD595EE79789FFC66F466F976F3779AB3FDFEF13F7C48B1`. Its upstream developer archive at the time of collection, `mpv-dev-x86_64-20261102-git-a687796d9d.7z`, had SHA-256 `1260E8FA973BB9634125ACEBEAB3AB061A8C2505E248ABCDFEDDC5E1A92931F2`. The publisher subsequently replaced the download under that name.

The upstream mpv source is pinned by commit. The original Windows build recipe and run describe the x64 build and its linked dependencies. [mpv source](https://github.com/mpv-player/mpv/tree/a687796d9d0efded1787d497167facd462b8f2ee) · [Build recipe source](https://github.com/zhongfly/mpv-winbuild/tree/37b83557ec1cb08a241defc77f60cb151f7b314c) · [Original build run](https://github.com/zhongfly/mpv-winbuild/actions/runs/41391545844)

[Other dependency credits and source links](../CREDITS.md#december-engines-and-dependencies)
