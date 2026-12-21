# libmpv runtime

MiruPlay bundles a custom Windows x64 libmpv build containing the `ao=aes67` network audio driver:

- Payload: `native/runtime-dist/miruplay-libmpv-aes67-0.42.0-miruplay.5.zip`
- Archive SHA-256: `eb5ac476797dd1a8890d9d026ee4682e17d1da3d11857513d05ecdb40d5f5d55`
- `libmpv-2.dll` SHA-256: `6781f21ff688f3119fe00ac2e4b16b05d57f79aaf7e35a08b856b64bede42e2f`
- `aes67_tx_ffi.dll` SHA-256: `fa2a710baf50f9381d2fcdadf8c19831fa7b0bd4036d6621ad9605d0ab333c0e`
- Version: `mpv v0.42.0-aes67-miruplay.5`, based on mpv `bcde6b93cc` plus `native/mpv/aes67-registration.patch` and `native/mpv/ao_aes67.c`.
- Runtime dependencies: 138 MSYS2 UCRT64 DLLs shipped beside libmpv; the archive contains 140 DLLs total.

The DLLs are excluded from Git and acquired with `tools/Get-LibMpvRuntime.ps1`, which verifies the archive and copies the payload into this directory. Build and provenance details are in `native/README.md`.

MiruPlay loads `libmpv-2.dll` in-process and temporarily adds its directory to the process DLL search path so the private dependencies and `aes67_tx_ffi.dll` resolve. When the embedded runtime is unavailable, normal local playback can still use the Windows system player with degraded controls and WebDAV playback reports that the embedded backend is unavailable. AES67 is stricter: when enabled, a missing or incompatible runtime fails closed and never falls back to a local audio device or system player.
