# libmpv runtime

MiruPlay bundles a custom Windows x64 libmpv build containing the `ao=aes67` network audio driver:

- Payload: `native/runtime-dist/miruplay-libmpv-aes67-0.42.0-miruplay.4.zip`
- Archive SHA-256: `2fb43cd94a1c3392ccf3429c6a1dfb6f26a6fe134c86011a99d8e8a2ab408a51`
- `libmpv-2.dll` SHA-256: `30e337059f07123511f446b6ced9ddaa18c8710c27828a22c7bf52d57f285f0a`
- `aes67_tx_ffi.dll` SHA-256: `cb72b0756f7a813ebfce99b98844e035c9994c8e891da2357334afd3d79ca6b6`
- Version: `mpv v0.42.0-aes67-miruplay.4`, based on mpv `bcde6b93cc` plus `native/mpv/aes67-registration.patch` and `native/mpv/ao_aes67.c`.
- Runtime dependencies: 138 MSYS2 UCRT64 DLLs shipped beside libmpv; the archive contains 140 DLLs total.

The DLLs are excluded from Git and acquired with `tools/Get-LibMpvRuntime.ps1`, which verifies the archive and copies the payload into this directory. Build and provenance details are in `native/README.md`.

MiruPlay loads `libmpv-2.dll` in-process and temporarily adds its directory to the process DLL search path so the private dependencies and `aes67_tx_ffi.dll` resolve. When the embedded runtime is unavailable, normal local playback can still use the Windows system player with degraded controls and WebDAV playback reports that the embedded backend is unavailable. AES67 is stricter: when enabled, a missing or incompatible runtime fails closed and never falls back to a local audio device or system player.
