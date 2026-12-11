# Credits and attribution

## Microsoft and its original contributors

Microsoft and its licensors created the original Zune desktop application, Iris/UIX framework, branding, fonts, original interface and assets. These are not creations of Enhanced Zune and are not made open source by this project.

## Pre-existing third-party Dark Zune modification — creator unknown

**Enhanced Zune development began with an already modified, third-party dark-themed `ZuneShellResources.dll`, not Microsoft's untouched resource DLL. The project owner did not create that original dark modification and claims no credit for it.**

We acknowledge and thank the unknown creator(s) of those pre-existing dark adaptations. The original download location, creator identity and applicable redistribution license have not been established. If you can identify the exact original package, please provide a primary source or file evidence; a visually similar theme is not enough to establish authorship.

The saved inherited DLL is identified by SHA-256 `BCE5801AAAF06666BE238E5F85068BBC2E45ADBE1C27B211727F2BD1E42CF691`. The Microsoft-stock comparison DLL is `073E43F83B2E5AE9FC4C16516F681A374D757FF3574E51CFEEE1D9205783B854`.

The inherited DLL already contained 275 PNG resources with visible color/alpha/geometry changes relative to stock, including all 11 built-in desktop backgrounds. Many additional PNG byte changes were re-encoding only. Later resizing, recoloring, pairing or enhancement of inherited content does not erase its provenance or establish exclusive ownership.

## Enhanced Zune project's subsequent work

The project's contribution is the subsequent integration and fixes: renderer responsiveness, scaling, artwork-quality controls, theme-selection and text/control behavior, custom-background management, local artist-photo behavior, Mixview/navigation changes, playback controls, repeat-one repair, crossfading, and installer/recovery work, to the extent supported by the preserved source and project records.

This describes later work on top of Microsoft Zune and the inherited dark baseline. It does not claim that the project created the original dark artwork, all underlying graphics, or every resource in its payload. See [source coverage](docs/SOURCE-COVERAGE.md) and the [resource provenance audit](docs/ATTRIBUTION-AUDIT.md).

## Dependencies and tools

The optional crossfade helper uses NAudio 2.2.1 and the Microsoft .NET runtime. Their upstream notices remain in `ZuneCrossfade-Licenses.txt`. Those licenses do not license Microsoft Zune, inherited dark artwork, or unrelated project content. AI-assisted development does not change these attribution boundaries.

## December engines and dependencies

- [mpv/libmpv](https://github.com/mpv-player/mpv/tree/a687796d9d0efded1787d497167facd462b8f2ee) powers video playback. The frozen installer uses the GPL/full x64 build from [zhongfly/mpv-winbuild](https://github.com/zhongfly/mpv-winbuild/releases/tag/2026-11-02-a687796d9d). Its [build workflow record](https://github.com/zhongfly/mpv-winbuild/actions/runs/41391545844) identifies how that binary was built.
- [FFmpeg](https://ffmpeg.org/) decodes audio, and [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) supplies the managed bindings. The Music payload includes separate license files for both.
- [NAudio](https://github.com/naudio/NAudio) supplies the Windows audio output integration. [SoundTouch.Net](https://github.com/owoudenberg/soundtouch.net) supplies time stretching for adjustable playback speed.
- [bliss-audio](https://github.com/bliss-rs/bliss-rs) powers the audio analysis used by Smart DJ. Its Rust adapter and exact upstream pin are documented in the [Smart DJ source](Enhancements/December/Music/SmartDj/BlissWorker). The adapter carries its own GPL-3.0-only notice.
- [TagLibSharp](https://github.com/mono/taglib-sharp/tree/b5ae84f2e84087bf160bb0471420200dd2b5d809) reads and writes supported media tags. [NetVips](https://github.com/kleisauke/net-vips) and [libvips](https://github.com/libvips/libvips) support additional picture decoding. The installer ships Microsoft .NET Desktop Runtime 8.0.31.

## License boundaries

Our own subsequent contributions use [0BSD](LICENSE). Microsoft material, inherited dark-theme work and dependencies are excluded from that grant. The unknown dark creator's identity and redistribution terms remain unestablished; acknowledgment is not a permission grant. See [LICENSE-SCOPE.md](LICENSE-SCOPE.md).
