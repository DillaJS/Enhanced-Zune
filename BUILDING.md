# Building Enhanced Zune

## December 2026 Setup and Recovery

The current installer targets x64 Windows. The [installer build guide](installer/README.md) gives the command, .NET SDK version, directory structure and checksum-pinned external inputs.

The checked-in packager builds Setup and Recovery around the supplied frozen files. The documented rebuild verified all 344 enhancement files, 56 original installer files, the Desktop Runtime, and the matching manifests. Recovery reproduced the approved binary byte for byte. The repository’s Setup source generalizes an internal profile-path check, so the rebuilt wrapper has a different hash from the approved EXE even though the embedded files match.

## Edit individual enhancements

- [Desktop, settings and appearance](Enhancements/December/Desktop)
- [Music playback, Smart DJ and metadata](Enhancements/December/Music)
- [Video playback and metadata](Enhancements/December/Video)

Some components build independently. Integrations with the original Zune runtime can require compatible references, pinned binaries, an external toolchain or a signing key. See the [source coverage](docs/SOURCE-COVERAGE.md) for the boundary of each build.

## Historical RC7

The earlier installer can be rebuilt using the [RC7 build guide](docs/BUILDING-RC7.md). See [REBUILD.md](REBUILD.md) for the historical signed integration and payload details.
