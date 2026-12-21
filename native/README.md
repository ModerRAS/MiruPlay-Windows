# Native AES67 output (ao=aes67)

This tree contains the Windows-only native parts for MiruPlay's optional AES67 / ST 2110-30 output. The bundled runtime is a custom build of the pinned mpv source; the stock shinchiro archive does not contain this AO.

## Pieces

- `aes67-tx-ffi/`: Rust `cdylib` exposing the stable C ABI in `include/aes67_tx_ffi.h`.
- `aes67-tx` 0.1.0 is a direct, exact-version crates.io dependency of the bridge (`aes67-tx = "=0.1.0"`). `aes67-tx-ffi/Cargo.lock` pins the registry checksum; no source copy is vendored in this repository. The crate is Apache-2.0; the release includes `licenses/Apache-2.0.txt` and `THIRD-PARTY-NOTICES.md`.
- `mpv/ao_aes67.c`: pull AO for mpv `bcde6b93cc`. It accepts mono/stereo/5.1/7.1, asks mpv for 48 kHz interleaved float32, reads 480-frame blocks with `ao_read_data(..., pad_silence=true)`, and submits every block to aes67-tx. Paused/EOF blocks are silence and keep the same frame timeline. mpv's existing DSP/loudness filter chain runs before this AO.
- `mpv/aes67-registration.patch`: adds the source to Meson's Windows block and registers `audio_out_aes67` in mpv's static AO table.
- `runtime-dist/miruplay-libmpv-aes67-0.42.0-miruplay.5.zip`: built runtime payload. It contains `libmpv-2.dll`, `aes67_tx_ffi.dll`, and 138 MSYS2 UCRT64 dependency DLLs (140 DLLs total).

## Runtime payload and hashes

- Archive SHA-256: `eb5ac476797dd1a8890d9d026ee4682e17d1da3d11857513d05ecdb40d5f5d55`
- `libmpv-2.dll` SHA-256: `6781f21ff688f3119fe00ac2e4b16b05d57f79aaf7e35a08b856b64bede42e2f`
- `aes67_tx_ffi.dll` SHA-256: `fa2a710baf50f9381d2fcdadf8c19831fa7b0bd4036d6621ad9605d0ab333c0e`
- mpv version string: `mpv v0.42.0-aes67-miruplay.5`; FFmpeg runtime version 9.1.

`tools/Get-LibMpvRuntime.ps1` verifies the archive and both principal DLLs, extracts all 140 DLLs into `runtime/libmpv`, and fails on a missing or unexpected payload. `tools/Publish-Release.ps1` checks the same hashes and DLL count again in the publish output. MiruPlay's `LibMpvNativeApi` temporarily adds the runtime directory to the process DLL search path while loading libmpv, so private dependencies beside it resolve without changing the machine PATH.

## Build the bridge

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"
$env:RUSTFLAGS = '-C target-feature=+crt-static'
cargo test --manifest-path native/aes67-tx-ffi/Cargo.toml --lib
cargo build --release --manifest-path native/aes67-tx-ffi/Cargo.toml
```

Output: `native/aes67-tx-ffi/target/release/aes67_tx_ffi.dll`. The static CRT keeps its dependencies to Windows system/UCRT API-set DLLs. Deploy it next to the custom `libmpv-2.dll`; the AO resolves it relative to the module containing libmpv, never from a random working-directory DLL. `--ao-aes67-library=<path>` is only a diagnostic override.

## Build libmpv

The payload was built from the pinned mpv `bcde6b93cc` source in an MSYS2 UCRT64 environment with GCC 16.2.0, Meson, Ninja, FFmpeg 9.1, libplacebo, libass, Vulkan/shaderc, and the other UCRT64 packages needed by the enabled mpv features. In a writable copy of the pinned source:

```text
git apply native/mpv/aes67-registration.patch
copy native/mpv/ao_aes67.c audio/out/ao_aes67.c
# The build used MPV_VERSION=0.42.0-aes67-miruplay.5 for runtime identification.
meson setup build-aes67-ucrt --backend=ninja --buildtype=release -Dgpl=true -Dlibmpv=true -Dcplayer=false -Dmanpage-build=disabled -Dhtml-build=disabled -Dpdf-build=disabled -Dtests=false --wrap-mode=nodownload
ninja -C build-aes67-ucrt
```

The output is `build-aes67-ucrt/libmpv-2.dll` (about 4.2 MB). Its non-system DLL closure was collected with UCRT64 `ldd` and stored flat beside it in the archive. The runtime is GPL-enabled and dynamically linked against MSYS2 UCRT64 libraries; redistribution must keep the corresponding licenses/source offer.

## Runtime options

MiruPlay's settings page writes these mpv options:

```text
ao=aes67
ao-aes67-interface=<local unicast IPv4>       required
ao-aes67-destination=<IPv4>                   default 239.69.0.1
ao-aes67-port=<even 1024..65534>              default 5004
ao-aes67-sap=yes|no                            default no
ao-aes67-payload-type=<96..127>                default 97 (OpenAES67 rx)
ao-aes67-ttl=<1..255>                          default 32
ao-aes67-encoding=l24|l16                      default l24
ao-aes67-packet-time-us=1000|4000              default 1000
ao-aes67-sap-interval-ms=<1000..300000>        default 30000
ao-aes67-lock-timeout-ms=<100..120000>         default 8000
ao-aes67-output-delay-ms=<0..5000>             default 20 (estimate until calibrated)
ao-aes67-ptp-domain=<0..127>                   default 0 (AES67-2023 Annex A)
```

All transport values above are persisted in MiruPlay settings and exposed in the AES67 advanced section. `--ao-aes67-library=<path>` is diagnostic only. The C ABI is version 2 and takes `payload_type` from the caller; the bridge no longer hardcodes 97. Dynamic RTP payload types 96..127 are accepted, and the SDP uses the same value as the RTP header.

## Verified behavior and remaining limits

- The bundled DLL was loaded in an isolated process and enumerated `aes67: Default (aes67)` in `audio-device-list`. On a real Intel I226-V NIC (`192.168.63.94`) with a reachable PTP grandmaster (`AE-6F-0D-FF-FE-8E-86-FC`, domain 0), the probe acquired lock, emitted SDP/RTP and played through the custom AO. Wrong PTP domain 1 timed out with code -5, produced no sound and did not fall back.
- OpenAES67 0.1.1 `rx` captured the MiruPlay stream in L24/48 kHz. Mono, stereo, 5.1 and 7.1 each produced PCM with zero reported loss, duplicates or late packets; dominant-frequency analysis of the received WAV matched every expected channel. SAP discovery returned the MiruPlay SDP with PT 97, 48-frame packets, `SMPTE2110.(71)` and PTP identity.
- aes67-tx defaults to RTP payload type 96, while OpenAES67 `rx` expects 97 and discarded every packet as `wrongPayloadType`. MiruPlay therefore defaults to 97, but the value is now configurable end-to-end (MiruPlay advanced settings → AO → C ABI → `Config.payload_type`). Rebuilt runtime v2 was verified with default 97 (7,381 packets, zero loss) and an explicit 96 (SDP and startup log both PT 96).
- Pause held the RTP timeline with silence (about 0.98 s measured gap, 3.01 s total active tone) and EOF continued transmitting silence until process exit, with zero reported receiver loss. A seek from ~1.74 s to 2.0 s jumped from 600 Hz to 900 Hz at the seek deadline without a measurable extended stale tail at the receiver's 5 ms analysis resolution.
- The first version is a continuous pull AO. Pause and EOF keep transmitting silence; no reset callback is installed so mpv does not stop the feeder while paused.
- Sender creation blocks inside AO init until PTP lock or `lock-timeout-ms`; a normal mpv start can wait several seconds before reporting failure.
- aes67-tx 0.1.0 has no flush/epoch API. The software receiver did not expose a long stale tail on seek, but physical receivers with deeper jitter buffers can still hold old packets; the feeder stays alive across mpv's EOF `ao_stop_streaming()` signal and does not fabricate a sender re-anchor.
- The AO reports `out_time_ns = block start + 10 ms block span + ao-aes67-output-delay-ms`. The default 20 ms is a starting estimate, not a calibrated physical receiver/display latency. Digital RTP capture and PCM content were verified; audible speaker output, display lip-sync and mid-stream PTP-loss recovery remain unmeasured.
- 5.1 expects mpv's native FL,FR,FC,LFE,BL,BR order and labels it as L,R,C,LFE,Ls,Rs. 7.1 feeds mpv's native FL,FR,FC,LFE,BL,BR,SL,SR through an explicit map to aes67-tx's L,R,C,LFE,Ls,Rs,Lrs,Rrs order. OpenAES67 `rx` writes the RTP wire order into its WAV without reordering to WAVE channel-mask order, so its received 7.1 channels are `[FL300, FR400, FC500, LFE600, Ls900, Rs1000, Lrs700, Rrs800]`, matching the explicit map.
