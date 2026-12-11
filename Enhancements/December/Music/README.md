# Music source

The projects here contain the December release's playback and analysis hosts, the album metadata provider, and two scoped patch builders. The [payload fingerprints](release-fingerprints.json) connect each source slice to its release artifact.

| Path | Implementation |
| --- | --- |
| [PlaybackHost](PlaybackHost) | FFmpeg decoding, WASAPI output, queue transitions, crossfade, spectrum data, playback speed, bass boost and gain protection. Includes the last MP3 trailer correction. |
| [SmartDj](SmartDj) | Managed analysis host and mix selection. It decodes music to PCM, derives audio features and ranks tracks on those features. The Rust PCM adapter is in [BlissWorker](SmartDj/BlissWorker). |
| [MetadataProvider](MetadataProvider) | Artist, album and track metadata normalization, provider selection, caching, image decoding and cover-file operations. |
| [VolumeFillPatch](VolumeFillPatch) | Rebuilds the scoped Music volume-fill correction. It follows the existing surface palette, retains the above-100% accent and leaves Video on its existing path. |
| [ArtistPhotoFilterPatch](ArtistPhotoFilterPatch) | Rebuilds the scoped Various Artists exclusion used by the photo worker and library display. |

## Build

Run from this directory with the .NET 8 SDK. The Windows hosts and signed patch builders target Windows.

~~~powershell
dotnet build PlaybackHost/ZuneMusicHost.csproj -c Release
dotnet build SmartDj/host/App/ZuneSmartDjHost.csproj -c Release
dotnet build MetadataProvider/Worker.csproj -c Release
dotnet build VolumeFillPatch/Patch.csproj -c Release
dotnet build ArtistPhotoFilterPatch/Patch.csproj -c Release
~~~

The playback host has its pinned NuGet lock file. The Smart DJ and metadata projects reference the pinned FFmpeg.AutoGen and TagLibSharp versions through NuGet so a portable build can restore them. The .NET 8 Smart DJ build resolves FFmpeg.AutoGen 7.0.0's .NET Standard 2.1 assembly, which matches the shipped binding. Build paths and publish settings can affect host executable bytes.

Runtime playback, analysis and image decoding require separately obtained native libraries. The qualified Music runtime uses FFmpeg 7 with avcodec 61, avformat 61, avutil 59 and swresample 5. The metadata image path also uses swscale 8. Smart DJ uses the matching Bliss worker and analysis profile. The released app integration consumes these components through its existing manifests and helper hashes.

## Verify

The gain check generates its own WAV files and writes a JSON report to a disposable directory. Supply the native FFmpeg 7 directory as a full path.

~~~powershell
$env:ZUNE_FFMPEG_PATH = (Resolve-Path ./inputs/ffmpeg7).Path
dotnet run --project PlaybackHost/ZuneMusicHost.csproj -c Release -- --gain-test ./scratch/gain.json
~~~

The scoped builders take known existing files and a local project signing key. Give both an output path in a separate staging directory. The expected hashes and method-level checks are in their sources.

~~~powershell
dotnet run --project VolumeFillPatch/Patch.csproj -c Release -- ./inputs/ZuneModernMusicTransport.dll ./scratch/ZuneModernMusicTransport.dll ./keys/project.snk
dotnet run --project ArtistPhotoFilterPatch/Patch.csproj -c Release -- ./inputs/ZuneLocalArtistPhotos.dll ./inputs/ZuneArtistPhotoDownloader.exe ./keys/project.snk ./scratch/photos
~~~

The volume builder checks the 122E7269 transport baseline and verifies its changed method, assembly identity, new module ID and signature. The release rebuild produced 425EB1D0 with the release key. A different signing key cannot pass the existing identity guard.

The full playback transport bridge, metadata UI/client and native bridge, Quickplay photo-menu integration, artist photo automation, and original artist downloader are frozen or build on other integration inputs. A common source build for those inputs is outside this slice. The patch builders use pre-existing enhanced binaries supplied by the build operator.

## Licenses

The project's separable .NET contributions follow the repository's [license scope](../../../LICENSE-SCOPE.md). NAudio, FFmpeg, FFmpeg.AutoGen, SoundTouch.Net, TagLibSharp and Mono.Cecil retain their upstream terms. The Rust Bliss adapter keeps its GPL-3.0-only manifest and uses the GPL-3.0-only upstream analysis library. Its build inputs and license are described [alongside it](SmartDj/BlissWorker).
