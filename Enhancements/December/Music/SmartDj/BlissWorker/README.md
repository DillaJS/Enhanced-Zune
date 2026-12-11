# PCM analysis adapter

This is the Rust adapter used by the December Smart DJ release, with the upstream directory made repository-relative. Its default build reads mono 22,050 Hz little-endian float32 PCM and returns Bliss feature vectors via JSON lines. The optional qualification decoder is a separate build target.

Put Bliss 0.13.0 source revision [0de922dd6121e11f958509f05a30444dcf2d12d2](https://github.com/Polochon-street/bliss-rs/tree/0de922dd6121e11f958509f05a30444dcf2d12d2) at **vendor/bliss-rs**. Use a Rust toolchain with the Windows x64 GNU target to reproduce the release build configuration. Cargo uses the included lock file and the upstream checkout.

~~~console
cargo build --locked --release
~~~

With crates cached, the release build used **--offline --locked --release**. The default build enables the upstream **analysis** feature. The repository contains the adapter source and lock file. The pinned upstream checkout and Cargo dependencies are separate inputs.

The adapter crate and Bliss use GPL-3.0-only. See [the license](LICENSE-bliss.txt).
