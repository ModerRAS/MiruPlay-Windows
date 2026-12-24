# Third-Party Notices

MiruPlay Windows is distributed under GPL-3.0-or-later. The release package also contains third-party components governed by their own licenses.

## mpv/libmpv Windows build

- Project: mpv v0.42.0 with the spatial decoder of [mpv-omniphony](https://github.com/mgth/mpv-omniphony) (fork source `mgth/mpv` tag `orender-v0.8.0`), plus MiruPlay's `native/mpv/ao_aes67.c` and `native/mpv/aes67-registration.patch`.
- License information: https://github.com/mpv-player/mpv/blob/master/Copyright and the fork's `README.md` / `THIRD-PARTY-NOTICES.md`. The fork is GPL-2.0-or-later; `ao_asio.c` is GPLv3 (Steinberg ASIO SDK headers used under its GPLv3 option), and `ad_orender.c` is GPLv3. The combined build is GPL-3.0-or-later, matching MiruPlay.
- Build: MSYS2 UCRT64 GCC 16.2.0, Ninja/Meson, `-Dgpl=true -Dlibmpv=true -Dorender=enabled -Dasio=enabled -Dasio-sdk=...`, FFmpeg 9.1 (with `dovi_split`), libplacebo 387 (`PL_API_VER >= 370`, Dolby Vision Profile 7 FEL), libass, Vulkan/shaderc and the runtime's other MSYS2 UCRT64 libraries.
- Payload: `native/runtime-dist/miruplay-libmpv-spatial-0.42.0-miruplay.8.zip` (144 DLLs: libmpv, aes67_tx_ffi, orender.dll, three harletty bridge DLLs and 138 dependency DLLs; list and digests in `native/runtime-dist/runtime-manifest.json`). Archive SHA-256 `9b1d46e199be2ff4d1c0f325678a6ec89c6eabe65df901012becc20ae4879691`.
- Packaged files: `runtime/libmpv/libmpv-2.dll` SHA-256 `2a812bd7e209901b0abe4ce3ac0a856fa450e8d6683eb1f99b4e66fb67f0cc14`; `runtime/libmpv/aes67_tx_ffi.dll` SHA-256 `f549768e90441ff70491f84e3718974d1846c89038e42b4222b0bb53fa5031ee`.

The runtime DLLs remain the property of their respective upstream projects and are redistributed under their own licenses. Their MSYS2 package names/versions are recorded alongside the payload manifest; the mpv copyright and GPL/LGPL texts plus FFmpeg's license summary and GPL/LGPL texts remain under `licenses/`.

## Omniphony spatial audio engine and harletty-bridge (ad_orender runtime)

- Engine: [Omniphony](https://github.com/mgth/Omniphony) v0.8.0 (`orender.dll`, `omniphony-tracker.exe`, VBAP renderer, decoder bridge API), GPL-3.0-or-later. License text: `licenses/Omniphony-GPL-3.0.txt`.
- Decoder bridge: [harletty-bridge](https://github.com/harletty/harletty-bridge) v0.10.0 — `harletty_dolby_bridge.dll` (Dolby TrueHD / E-AC-3 JOC / AC-3, including the Apache-2.0 `truehd` decoder; MiruPlay's GPL-3.0-or-later object-detection patch is in `native/harletty/has-objects-from-decoded-oamd.patch`), `harletty_dts_bridge.dll` (DTS / DTS-HD / DTS:X / Auro-3D; the DCA code is LGPL-2.1-or-later), `harletty_iamf_bridge.dll` (IAMF/Eclipsa; `iamf-rs`). The bridges are GPL-3.0-or-later. License and notice texts: `licenses/harletty/`.
- Base speaker layout presets and the generated `runtime/spatial/configs/*.yaml` files come from Omniphony v0.8.0 `layouts/` (same GPL-3.0-or-later), with MiruPlay additions (2.1.2, 3.1.2, 4.1.2, 4.1.4, 5.1.4, 7.1.6, 9.1.2, 9.1.4) and top-middle alignment for the `.2` presets. These modifications remain under GPL-3.0-or-later.
- Decoder code is an independent implementation (Dolby/DTS official certification is not claimed). It renders to N-channel float PCM; it does not pass through Atmos/DTS:X bitstreams to an AVR.

## aes67-tx (native AES67 output bridge)

- Project: aes67-tx 0.1.0
- Upstream source: https://github.com/ModerRAS/aes67-tx/tree/v0.1.0
- Crates.io package: https://crates.io/crates/aes67-tx/0.1.0 (direct exact-version dependency of the bridge; checksum pinned in `native/aes67-tx-ffi/Cargo.lock`)
- License: Apache License 2.0; the license text is included as `licenses/Apache-2.0.txt` in the release.
- Usage: resolved directly from crates.io and statically linked into the bridge as the transport engine for the custom `ao=aes67` output. The AES67-enabled runtime ships the bridge DLL beside `libmpv-2.dll`; this notice and the Apache-2.0 license text must accompany redistributions.

## RIFE frame interpolation enhancement pack (optional, separately distributed)

The optional RIFE enhancement pack is not bundled into the Windows application installer or portable
package. Users download it from the project's GitHub Release asset in the desktop settings page or
import the downloaded archive there; it is installed separately under
`%LOCALAPPDATA%\MiruPlay\enhance\rife`.

- Pack version: `2026.11`; archive `rife-2026.11.7z`
- Archive SHA-256: `6d7b73986787273402db1ebc5d946cef63bcc209e28112cdd0c40499f79e609f` (31,240,946 B)
- Layout: `runtime/enhance/rife/{manifest.json,vs-plugins/,licenses/,selftest/}` (installed copy under `%LOCALAPPDATA%\MiruPlay\enhance\rife`)
- Components and licenses:
  - VapourSynth R73 (Python binding and VSScript/VSPipe binaries) - LGPL-2.1. Upstream: https://github.com/vapoursynth/vapoursynth. The DLLs are separate dynamically linked files; license text in `licenses/VapourSynth-LGPL-2.1.txt`.
  - Python 3.14.3 runtime - PSF-2.0. Upstream: https://www.python.org. License text in `licenses/Python-PSF-2.0.txt`.
  - RIFE ncnn Vulkan VapourSynth plugin (`librife_windows_x86-64.dll`, r9_mod_v33) - MIT (Copyright 2021-2022 HolyWu). Upstream: https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan. License text in `licenses/RIFE-ncnn-Vulkan-MIT.txt`.
  - ncnn (statically linked into the plugin) - BSD-3-Clause (Tencent). Upstream: https://github.com/Tencent/ncnn. License text in `licenses/ncnn-BSD-3-Clause.txt`.
  - RIFE model weights (rife-v4.6 / rife-v4.25-lite, converted by styler00dollar) - MIT (Megvii RIFE). Upstream: https://github.com/hzwer/ECCV2022-RIFE. License text in `licenses/RIFE-MIT.txt`.
- The pack's own `manifest.json` pins every file with SHA-256; the Windows client verifies the archive hash and each file before installing and rejects unexpected or missing files.

## SDL3 (gamepad backend)

- Project: SDL (Simple DirectMedia Layer)
- Upstream: https://github.com/libsdl-org/SDL
- Release: SDL 3.4.20 (2026-11-03), asset `SDL3-3.4.20-win32-x64.zip`
- Archive SHA-256: `368bed8b24e44ad9ea372990814f2343fcfb9e468abb7f8f4a3bc146c7304752`
- Packaged file: `runtime/sdl3/SDL3.dll`
- DLL SHA-256: `66844f10251cc1c10619ed5d8e4e3224f564900ee6d69ba87d63de782addae40`
- License: zlib (see `licenses/SDL3-zlib.txt`)

MiruPlay loads SDL3 dynamically for the optional TV-mode gamepad backend
(DualSense/DualShock/Switch Pro/8BitDo and Xbox controllers). When the DLL is
absent, MiruPlay falls back to the Windows XInput backend.

## Anime4K (optional video shaders)

- Project: Anime4K
- Upstream: https://github.com/bloc97/Anime4K
- Release: v4.0.1, asset `Anime4K_v4.0.zip`
- Archive SHA-256: `139cd282086457c5adc79caf7b75b8b825091d71c9b54958c18745fea62d7ed7`
- Packaged files: nine shader files under `runtime/shaders/anime4k/` (see
  `runtime/shaders/README.md`; each file is verified by SHA-256 in
  `tools/Get-Anime4KShaders.ps1`)
- License: MIT (see `licenses/Anime4K-MIT.txt`)

MiruPlay loads these GLSL shaders through libmpv's `--glsl-shaders` user-shader
support when the user enables an Anime4K preset. The presets are optional and are
skipped for HDR content; when the packaged shader files are missing playback falls
back to the built-in scaler.

## .NET and NuGet components

The self-contained package includes the Microsoft .NET runtime and the dependencies declared in `src/MiruPlay.Windows/MiruPlay.Windows.csproj`, including ASP.NET Core, Microsoft.Data.Sqlite, SQLitePCLRaw, Google.Protobuf, and gRPC for .NET.

Every release contains a `licenses` directory with:

- `NuGet-Packages.json`, generated from the restored assets file with exact package versions, license expressions, and repository URLs.
- Full Apache-2.0, MIT/.NET, and Protobuf BSD-3-Clause license texts.
- License and third-party-notice files copied from each exact restored .NET runtime and NuGet package.
- The mpv and FFmpeg copyright/license texts described above.

Those packaged files are the redistribution notices for the release; this overview does not replace them.
