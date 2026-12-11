# December 2026 source coverage

| Area | Editable source | Build inputs and limits |
| --- | --- | --- |
| Setup and Recovery | [Packager, installer engine, prerequisite handling, hardware classification and profile defaults](../installer/README.md) | Repackage using separately supplied originals, payload, runtime and artwork pinned by SHA-256. Recovery reproduces exactly. The public Setup verifier uses a generalized profile-path check. |
| Desktop | [Auto scale, builtin backgrounds, themed controls, slideshow captions, Music volume and Light mode scan](../Enhancements/December/Desktop/README.md) | Resource and IL patchers need compatible baselines. Signed managed patches need the matching project key. The Music and Video native scan integrations remain supplied inputs. |
| Music | [Playback host, Smart DJ host and Bliss adapter, album-info worker, and scoped volume and artist-photo patchers](../Enhancements/December/Music/README.md) | Native decoder libraries, exact Bliss upstream revision and some signed integration components are supplied separately. |
| Video | [Native libmpv backend, managed size refresh and Finder source, and portable tag worker](../Enhancements/December/Video/README.md) | libmpv headers, the EVR import library, signed Zune references, UIX resource integration and other companion components are supplied separately. |
| Other December enhancements | Product documentation and frozen package inputs | Some Pictures, Podcasts, Radio, media import, library, artwork and desktop changes remain in frozen integration components. There is no complete one-command rebuild of the entire enhancement payload. |

The source package carries the previous RC7 snapshot and the December additions. Microsoft application source, new prebuilt components, user media and private signing material are outside the December source package. See [license scope](../LICENSE-SCOPE.md) and [third-party dependencies](../CREDITS.md).

## Historical RC7 source coverage

This table describes the preserved RC7 engineering package. It distinguishes implementation source from frozen shipping inputs. It does not claim that all surviving development folders have already been recovered or audited.

| Area | Available here | Important gap |
| --- | --- | --- |
| Installer and recovery | `Setup.cs`, `SetupUI.cs`, `BackgroundResources.cs`, `Slots.cs`, `RuntimeTrust.cs` | Some full transaction tests require private original-file and prior-release fixtures. |
| Original-media handling and prerequisites | `MediaInstall.cs`, `Prerequisites.cs`, `WindowsComponents.cs`, `WindowsComponents.ps1` | Original Microsoft setup/media and Windows feature payloads are not included. |
| Crossfade audio engine | `Enhancements/CrossfadeHost` including pinned host dependencies | The host alone is not a complete Zune integration build. |
| Crossfade bridge/settings | `Enhancements/Bridge`, `Enhancements/CrossfadePatch` | Compatible Zune references, pre-patch inputs and signing workflow are required to regenerate shipping signed components. |
| Repeat-one repair | `Enhancements/RepeatOne`, `Enhancements/RepeatOnePatch` | Original reference/resource inputs and signing workflow are required. |
| Playback tests | `Enhancements/Tests` | Only the audio/output project is directly runnable as documented; other fixtures need their original harness. |
| Earlier renderer, scaling, themes, artwork, photos and Mixview changes | Frozen patch payload, component hashes, feature/provenance notes | No complete standalone editable build of these historical changes is provided by this snapshot. Further surviving source may be recovered in future work. |
| Microsoft Zune | User-supplied originals used by the installer | Microsoft source and full Microsoft DLLs are not included or relicensed. |

## Why the payload exists

The installer embeds a ZIP of compressed added components and binary deltas, with hashes and compatibility metadata. Compiling this installer from source reproduces its packaging around these fixed bytes. It does not prove that every embedded helper was regenerated from the visible source.

The payload contains executable material and derivative resource changes, not only plain-text patch instructions. Separating it as a release asset is repository organization, not a redistribution-rights determination. See [license scope](../LICENSE-SCOPE.md).

## How history will be represented

The first commit imports the preserved RC7 source. Later commits describe repository preparation and future changes. Earlier release notes can be added when supported by preserved packages; invented earlier commits or guessed dates will not be used.

## Source availability is separate from ownership

The Microsoft resource base, the inherited third-party dark edits and our subsequent code/asset work have different provenance. A source or patch file being visible here is not a license grant over its inputs or embedded content. Compiled `ManagementGeneral.uib` and derivative `ManagementGeneral.uix`, frozen payloads and historical patch material require rights review before any code-only publication. See [CREDITS.md](../CREDITS.md) and [the audit](ATTRIBUTION-AUDIT.md).
