# Native AES67 output (ao=aes67)

This tree contains the Windows-only native parts for MiruPlay's optional AES67 / ST 2110-30 output and the spatial-audio runtime. The bundled runtime is a custom build of the mpv-omniphony fork (`mgth/mpv` tag `orender-v0.8.0`, based on mpv v0.42.0): it carries `ad_orender` (Atmos/DTS:X object decoding), `ao_asio` and MiruPlay's `ao_aes67`. The stock shinchiro archive contains none of these.

## Pieces

- `aes67-tx-ffi/`: Rust `cdylib` exposing the stable C ABI in `include/aes67_tx_ffi.h`.
- `aes67-tx` 0.1.0 is a direct, exact-version crates.io dependency of the bridge (`aes67-tx = "=0.1.0"`). `aes67-tx-ffi/Cargo.lock` pins the registry checksum; no source copy is vendored in this repository. The crate is Apache-2.0; the release includes `licenses/Apache-2.0.txt` and `THIRD-PARTY-NOTICES.md`.
- `mpv/ao_aes67.c`: pull AO for mpv `v0.42.0`/`orender-v0.8.0`. It accepts **any mpv channel layout with 1..=64 channels** (mono/stereo/5.1/7.1 keep their legacy labels and 7.1 reorder; other layouts are passed by index with an explicit channel count, e.g. 12-channel 7.1.4 or 16-channel 9.1.6). It asks mpv for 48 kHz interleaved float32, reads 480-frame blocks with `ao_read_data(..., pad_silence=true)`, and submits every block to aes67-tx. Paused/EOF blocks are silence and keep the same frame timeline. mpv's existing DSP/loudness filter chain runs before this AO.
- `mpv/aes67-registration.patch`: adds the source to Meson's Windows block and registers `audio_out_aes67` in mpv's static AO table.
- `mpv/ao_asio-openaes67.patch`: fork `ao_asio.c` changes for OpenAES67 0.1.1's ASIO 64x64 driver: it reports `ASIOSTInt32MSB` but actually stores little-endian samples, and its driver name is matched to select that quirk; other drivers keep the spec-correct big-endian conversion.
- `mpv/ad_orender-channel-labels.patch`: adds mpv speaker IDs for the renderer's `Tsl`/`Tsr` labels. The shipped spatial configs also set `output_channel_mapping: by_name`, so `ad_orender` hands mpv positional channel maps. That lets mpv/swresample downmix the rendered layout for a smaller output (for example stereo WASAPI/ASIO or 7.1 on an 8-output ASIO interface) instead of truncating a positionless channel map. Full-size ASIO/AES67 outputs still receive the renderer's layout order unchanged.
- `harletty/has-objects-from-decoded-oamd.patch`: TrueHD object-detection fix for harletty-bridge v0.10.0 (`d62e870`). It replaces the declared-presentation check in `DolbyPipeline::has_objects` with a decoded non-bed OAMD object flag, so plain TrueHD (including streams claiming presentation 3 without object metadata) stays on the host PCM/fallback path. With `ad_orender` channel-mode `host`, real Atmos TrueHD still reports decoded dynamic objects and keeps spatial rendering. The patch also carries a Rust regression test and its public `truehd` test fixture: plain TrueHD must not report objects, while real dynamic OAMD must. Apply on a clean harletty-bridge v0.10.0 checkout with `git apply`; the bundled Dolby bridge DLL was rebuilt with this patch.
- `runtime-dist/miruplay-libmpv-spatial-0.42.0-miruplay.8.zip`: built runtime payload. It contains `libmpv-2.dll`, `aes67_tx_ffi.dll`, `orender.dll`, the three harletty bridge DLLs (`harletty_dolby_bridge.dll`, `harletty_dts_bridge.dll`, `harletty_iamf_bridge.dll`), and 138 dependency DLLs (144 DLLs total).

## Runtime payload and hashes

- Archive SHA-256: `9b1d46e199be2ff4d1c0f325678a6ec89c6eabe65df901012becc20ae4879691` (84,918,058 bytes)
- `libmpv-2.dll` SHA-256: `7909d13f2523a6075b4b0717647dbb3308f9b34ace22b5b53735f9a7945c5b05`
- `aes67_tx_ffi.dll` SHA-256: `f549768e90441ff70491f84e3718974d1846c89038e42b4222b0bb53fa5031ee`
- Engine: Omniphony v0.8.0 (`orender.dll`); bridges: harletty-bridge v0.10.0 (bridge API 0.6.0). FFmpeg runtime 9.1, libplacebo 387 (`PL_API_VER >= 370` for DV P7 FEL), libdovi present. `libmpv-2.dll` reports `v0.42.0`.

`tools/Get-LibMpvRuntime.ps1` verifies the archive and both principal DLLs, extracts all 144 DLLs into `runtime/libmpv`, and fails on a missing or unexpected payload. `tools/Publish-Release.ps1` checks the same hashes and DLL count again in the publish output. MiruPlay's `LibMpvNativeApi` temporarily adds the runtime directory to the process DLL search path while loading libmpv, so private dependencies beside it resolve without changing the machine PATH. Spatial runtime options and generated engine configs are copied from `runtime/spatial/{layouts,configs}` into the app output.

## Build the bridge

```powershell
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"
$env:RUSTFLAGS = '-C target-feature=+crt-static'
cargo test --manifest-path native/aes67-tx-ffi/Cargo.toml --lib
cargo build --release --manifest-path native/aes67-tx-ffi/Cargo.toml
```

Output: `native/aes67-tx-ffi/target/release/aes67_tx_ffi.dll`. The static CRT keeps its dependencies to Windows system/UCRT API-set DLLs. Deploy it next to the custom `libmpv-2.dll`; the AO resolves it relative to the module containing libmpv, never from a random working-directory DLL. `--ao-aes67-library=<path>` is only a diagnostic override.

## Build libmpv

The payload was built from the `mgth/mpv` fork tag `orender-v0.8.0` (mpv v0.42.0, commit `65d88ee54f9b9534230b34ec11f310e0a592397e`) in an MSYS2 UCRT64 environment with GCC 16.2.0, Meson, Ninja, FFmpeg 9.1, libplacebo 387, libass, Vulkan/shaderc, the other UCRT64 packages needed by the enabled mpv features, and the Steinberg ASIO SDK (used under its GPLv3 option; not committed). In a writable copy of the fork source:

```text
git apply native/mpv/aes67-registration.patch
git apply native/mpv/ao_asio-openaes67.patch
git apply native/mpv/ad_orender-channel-labels.patch
cp native/mpv/ao_aes67.c audio/out/ao_aes67.c
meson setup _b --backend=ninja --buildtype=release -Dgpl=true -Dlibmpv=true -Dcplayer=false \
  -Dmanpage-build=disabled -Dhtml-build=disabled -Dpdf-build=disabled -Dtests=false \
  -Dwrap_mode=nodownload -Dorender=enabled -Dasio=enabled -Dasio-sdk=<ASIO-SDK-root>
ninja -C _b libmpv-2.dll
```

The output is `_b/libmpv-2.dll` (4,383,491 bytes). Its non-system DLL closure was collected with UCRT64 `ldd`, combined with `orender.dll` (Omniphony v0.8.0) and the three harletty v0.10.0 bridge DLLs, and stored flat in the archive. The runtime is GPL-enabled and dynamically linked against MSYS2 UCRT64 libraries; redistribution must keep the corresponding licenses/source offer. Spatial audio needs `orender.dll` + the three bridge DLLs; the app passes their absolute paths with `--ad-orender-library` and `--ad-orender-bridge-path` (a `;`-separated list of DLL files, not directories).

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

All transport values above are persisted in MiruPlay settings and exposed in the AES67 advanced section. `--ao-aes67-library=<path>` is diagnostic only. The C ABI is version 3: `layout` presets remain, and `channel_count` (1..=64) plus optional `channel_labels` carry arbitrary layouts such as 9.1.6. `payload_type` comes from the caller; dynamic RTP payload types 96..127 are accepted and the SDP uses the same value as the RTP header.

Spatial audio options written when the user enables it (default off):

```text
ad=orender,lavc
ad-orender-library=<runtime>/libmpv/orender.dll
ad-orender-bridge-path=<runtime>/libmpv/harletty_dolby_bridge.dll;<dts>;<iamf>
ad-orender-config=<output>/runtime/spatial/configs/<layout>.config.yaml
ad-orender-channel-mode=host
ad-orender-host-decoder=lavc
ad-orender-osc=no
# only when output=asio (not with AES67): ao=asio, asio-device=<name>
```

The config YAML embeds `render.current_layout` for one of the 20 selectable presets: the 8 legacy layouts (2.0, 2.1, 4.0, 4.1, 5.0, 5.1, 6.1, 7.1) plus the 12 Dolby Atmos overhead speaker-guide layouts (2.1.2, 3.1.2, 4.1.2, 4.1.4, 5.1.2, 5.1.4, 7.1.2, 7.1.4, 7.1.6, 9.1.2, 9.1.4, 9.1.6). The `.2` presets use the top-middle pair (TSL/TSR), `.4` uses top-front/top-rear (TFL/TFR/TBL/TBR), and `.6` adds top-middle. The same speaker-layout presets render DTS:X and DTS:X Pro object streams; 7.1.6 covers the 14-channel Pro arrangement. Only object-bearing streams are VBAP-rendered; plain channel tracks use lavc in `host` mode. `--ad-orender-bridge-path` must list DLL files. `--ad-orender-library` must be an absolute path because the DLL is not beside `MiruPlay.exe`. Spatial audio disables bitstream passthrough; the DSP filter graph is skipped while spatial audio is on. AES67 is a separate AO choice and coexists with spatial audio (it accepts the rendered 1–64-channel PCM for the layouts above). `ao_asio` options: `--ao=asio`, `--asio-device=<driver>`, plus optional `--asio-buffer-size`, `--asio-sample-rate`, `--asio-sample-type`, `--asio-channel-offset`.

## Verified behavior and remaining limits

- The bundled DLL was loaded in an isolated process and enumerated `aes67: Default (aes67)` in `audio-device-list`. On a real NIC with a reachable PTP grandmaster (domain 0), the probe acquired lock, emitted SDP/RTP and played through the custom AO. Wrong PTP domain 1 timed out with code -5, produced no sound and did not fall back.
- OpenAES67 0.1.1 `rx` captured the MiruPlay stream in L24/48 kHz. Mono, stereo, 5.1 and 7.1 each produced PCM with zero reported loss, duplicates or late packets; dominant-frequency analysis of the received WAV matched every expected channel. SAP discovery returned the MiruPlay SDP with PT 97, 48-frame packets, `SMPTE2110.(71)` and PTP identity.
- aes67-tx defaults to RTP payload type 96, while OpenAES67 `rx` expects 97 and discarded every packet as `wrongPayloadType`. MiruPlay therefore defaults to 97, but the value is now configurable end-to-end (MiruPlay advanced settings → AO → C ABI → `Config.payload_type`). Rebuilt runtime v2 was verified with default 97 (7,381 packets, zero loss) and an explicit 96 (SDP and startup log both PT 96).
- Pause held the RTP timeline with silence (about 0.98 s measured gap, 3.01 s total active tone) and EOF continued transmitting silence until process exit, with zero reported receiver loss. A seek from ~1.74 s to 2.0 s jumped from 600 Hz to 900 Hz at the seek deadline without a measurable extended stale tail at the receiver's 5 ms analysis resolution.
- The first version is a continuous pull AO. Pause and EOF keep transmitting silence; no reset callback is installed so mpv does not stop the feeder while paused.
- Sender creation blocks inside AO init until PTP lock or `lock-timeout-ms`; a normal mpv start can wait several seconds before reporting failure.
- aes67-tx 0.1.0 has no flush/epoch API. The software receiver did not expose a long stale tail on seek, but physical receivers with deeper jitter buffers can still hold old packets; the feeder stays alive across mpv's EOF `ao_stop_streaming()` signal and does not fabricate a sender re-anchor.
- The AO reports `out_time_ns = block start + 10 ms block span + ao-aes67-output-delay-ms`. The default 20 ms is a starting estimate, not a calibrated physical receiver/display latency. Digital RTP capture and PCM content were verified; audible speaker output and display lip-sync remain unmeasured (mid-stream PTP-loss behavior is noted below).
- 5.1 expects mpv's native FL,FR,FC,LFE,BL,BR order and labels it as L,R,C,LFE,Ls,Rs. 7.1 feeds mpv's native FL,FR,FC,LFE,BL,BR,SL,SR through an explicit map to aes67-tx's L,R,C,LFE,Ls,Rs,Lrs,Rrs order. OpenAES67 `rx` writes the RTP wire order into its WAV without reordering to WAVE channel-mask order, so its received 7.1 channels are `[FL300, FR400, FC500, LFE600, Ls900, Rs1000, Lrs700, Rrs800]`, matching the explicit map.
- ABI 3 layouts beyond the legacy presets, including the immersive presets (e.g. 12-channel 7.1.4, 14-channel 7.1.6/9.1.4, 16-channel 9.1.6), are sent in renderer output order with an explicit `channel_count`; `aes67-tx`'s flow planner limits 4 ms L24/L16 to 16 channels (2 channels per flow, 8 flows) while the 1 ms profile (default) reaches 64 channels. `--ad-orender-channel-mode=host` keeps normal channel-based tracks on lavc; object tracks remain VBAP-rendered. `ao_asio` (fork) accepts positionless N-channel maps up to the driver's output count and uses `--asio-device` when set (this fork declares the AO option prefix `asio`).
- **OpenAES67 0.1.1 loopback tests (2026-12-22, local test NIC):** `ao=asio` + `asio-device=OpenAES67 ASIO 64x64` + `--channels 16` through `openaes67 bridge` delivered a 16-tone float32 WAV with every channel at max 0.20 / RMS -17.9 dB and the expected 300..1800 Hz order; `ao=aes67` (1 ms L24, 16 ch) produced two 8-channel flows (`239.69.9.40:5304` and `239.69.9.41:5304`) that OpenAES67 `rx` captured with 3,855 packets / 3.855 s each, 0 lost, matching tones 300..1000 and 1100..1800 Hz. The first ASIO attempt failed because the driver's Int32MSB buffers are little-endian; the quirk patch fixed it (logged as `OpenAES67 ASIO quirk: Int32MSB buffers are little-endian`). `openaes67 bridge` needs a downlink stream to reach prebuffer before it starts uplinking; the test used a 12/16-channel `openaes67 tx` on the downlink group.
- Real JOC Atmos fixture through `ad_orender` → `ao=asio` (7.1.4) captured 12 channels with the expected RMS after the quirk fix. The synthetic 1 s fixture is active only in channel 0 (same offline), so the multi-channel content proof is the 16-tone PCM tests above, not that fixture.
- **Real feature-film check (2026-12-22, Dolby Vision Profile 7 + TrueHD 7.1 Atmos MKV, an interior scene):** `ad_orender` selected for the TrueHD object track. Direct `ao=pcm` at 9.1.6 gave 16 channels with 12 active (TFL/TFR/TBL/TBR ≈ −34 dB, TSL/TSR ≈ −64 dB, FWL/FWR silent in this scene). The same scene through `ao=aes67` (1 ms L24, 16 ch) produced two flows captured by OpenAES67 `rx`: 10,061 packets / 10.061 s each, 0 lost, 6 active channels in flow0 (FL,FR,C,LFE,SL,SR) and 6 in flow1 (BL,BR,TFL,TFR,TBL,TBR), matching the PCM capture. Through `ao=asio` (7.1.4) + OpenAES67 `bridge` + `rx` the same scene captured 12 active channels (RMS −13..−39 dB, peaks ≤ −0.27 dB, no 1 kHz test tone). Video regression on the same file with `vo=gpu-next` (D3D11, `hwdec=auto-safe`): logs show `Dolby Vision Profile 7 splitter: BL stream 0, virtual EL stream 1 (dependent_track)`, `[el_pair]` and libplacebo v7.387.0 / API 387 with no errors. Note: `openaes67 bridge` runs 6 s unless `--seconds` is given; a longer capture needs `--seconds`, a 12-channel L24 downlink `tx`, and the L24 `--codec` for both directions.
## Long-run and embedded UI verification

- **WPF end-to-end flow.** A temporary local source with a generated video plus E-AC-3 JOC track was added through the WPF library, scanned, opened from the series detail page and played with the real UI controls. The settings page was used to enable spatial audio, choose 9.1.6, ASIO and OpenAES67 ASIO 64x64. The player displayed 16 objects and the log recorded the libmpv backend. OpenAES67 `rx` captured the ASIO output (16 channels, 48 kHz, 24 bit, 140.004 s, 140,004 packets, 0 lost/duplicate/late; peak -6.5 dBFS, RMS -26.9 dBFS on the only active channel of the test stream). The temporary settings, progress and source were removed afterwards.
- **Natural-end teardown fix.** Destroying a kept-open spatial video session immediately after natural EOF could crash the WPF process (access violation in libmpv termination). `LibMpvPlaybackSession.DisposeCoreAsync` now sends `stop` to unload the kept-open file and waits briefly for the output to drain before destroying the native client. Two consecutive WPF replays then reached natural completion (`completed=True`) with the process still alive.
- **10-minute OpenAES67 ASIO loopback (9.1.6, 16 channels).** A 600 s rendered JOC test stream played through `ao=asio` with `OpenAES67 ASIO 64x64`, then `openaes67 bridge` and `rx` captured 606.003 s (606,003 packets, 0 lost/duplicate/late). A 10 ms envelope analysis found 399 tone bursts at the fixture cadence (about 0.5 s tone and 1 s gap) with no interior gap over the 601.25 s active span; the remaining time was initial prebuffer and drain silence. The bridge logged ring drops only at shutdown after the playback window.
- **10-minute physical ASIO (9.1.6, 16 channels).** Studio 1824c USB ASIO (20 inputs / 18 outputs) opened at 48 kHz, float32, 512-frame buffer and reached `END_FILE reason 0` after 600.11 s. The run was muted; no acoustic or electrical output capture was taken.
- **10-minute AES67 two-flow (9.1.6, 16 channels).** The output was split over two 8-channel L24 RTP flows. Both OpenAES67 `rx` instances captured 599.987 s / 599,987 packets with 0 lost/duplicate/late. The flow carrying output channels 0-7 contained 399 tone bursts at the expected cadence with no interior gap (longest off interval 1.03 s); the other flow was digital silence because the fixture drives only the first output channel.
- **Behavior under concurrent load and NSP comparison.** During an earlier three-way concurrent acceptance run, one AES67 run lost PTP lock about four minutes in and re-acquired it around four seconds later (receiver captured 596.071 s instead of 600 s; mid-run PTP recovery interrupted audio). Source comparison found that NSP's Rust AES67 sender is the codebase from which `aes67-tx` 0.1.0 was extracted: its 1 ms pacer, Windows MMCSS Pro Audio high-priority worker and PTP announce/fit timeout are the same, with no alternate clock path or NSP-specific protection from PTP loss. Repeat verification ran two three-way concurrent rounds (330 s and 600 s) with PTP diagnostics enabled; neither lost lock. In the full 600 s round all three paths were active: Studio ASIO ran for 600.01 s, OpenAES67 ASIO loopback carried audio for the playback window and captured 606.003 s, and both AES67 flows captured 599.986 s with 0 lost/duplicates/late and 399 expected tone bursts in the active flow (no interior gap). PTP stayed `locked` throughout the 600 s (600 locked samples, zero lock-lost messages); the pacer reported MMCSS Pro Audio high, 0 dropped slots, 0 ring drops and 0 send errors. The earlier interruption was not reproducible and its cause was not established; no sender code was changed for this follow-up.
- **Two-channel and smaller-output compatibility (2026-12-23).** With spatial audio enabled, ordinary non-object tracks bypass the renderer through the host decoder and keep their original layout: a 48 kHz stereo AAC clip with 440 Hz left / 660 Hz right produced a clean two-channel stream through shared-mode WASAPI (captured via a virtual-cable loopback), ASIO (OpenAES67 two-channel bridge loopback, 0 lost/duplicate/late packets) and AES67 (two-channel L24 RTP, SDP `L24/48000/2`, `SMPTE2110.(ST)`, labels `L,R`, 0 loss). Ordinary 5.1 AAC was downmixed correctly by a stereo WASAPI endpoint, while ASIO and AES67 preserved all six channels (`L,R,C,LFE,Ls,Rs`; the AAC-coded LFE was strongly attenuated). The spatial-disabled/default WASAPI path is unchanged.
- **Atmos with fewer output channels.** `ad_orender` previously exposed its rendered 16-channel 9.1.6 output as a positionless map. On a stereo WASAPI endpoint mpv could only remap the first two channels (center/surround/height were dropped), and ASIO with fewer than 16 outputs kept only the first available channels. The dedicated channel-label patch plus `output_channel_mapping: by_name` in all shipped layout configs makes the map positional. After rebuilding, a 9.1.6 JOC render remixed correctly to stereo on a two-channel WASAPI endpoint, and on a muted physical ASIO interface limited to 8 or 2 outputs negotiated 7.1 or stereo and performed a positional `Remix` instead of truncating. A multi-tone 5.1 AC3 rendered through the spatial renderer into stereo carried the front, center and surround tones in both channels in a captured stereo WAV. Full 16-channel ASIO and AES67 9.1.6 runs still completed with 16 channels and zero receiver loss. Selecting a matching smaller layout also works (5.1.2 JOC tested at 8 channels over both ASIO loopback and AES67, 0 loss). AES67 is a fixed network stream with no receiver channel discovery: a sink that supports fewer channels than the selected layout must select a matching layout (for example 5.1 for a 6-channel sink, 5.1.2 for 8, 7.1.4 for 12 or 9.1.6 for 16); plain stereo content is sent as a two-channel stream rather than upmixed. Selecting 2.0 (or 2.1) also makes object content usable on a two-channel (or 2.1) AES67 sink.
- **Complete layout selector (2026-12-23).** The settings dropdown exposes all 20 bundled layouts: 8 legacy layouts plus the 12 Dolby Atmos overhead speaker-guide layouts (2.1.2, 3.1.2, 4.1.2, 4.1.4, 5.1.2, 5.1.4, 7.1.2, 7.1.4, 7.1.6, 9.1.2, 9.1.4, 9.1.6). The eight newly added presets are 2.1.2, 3.1.2, 4.1.2, 4.1.4, 5.1.4, 7.1.6, 9.1.2 and 9.1.4. The `.2` layouts use the top-middle height pair (TSL/TSR), `.4` uses top-front/top-rear, and `.6` adds top-middle. The same layout table serves DTS:X and DTS:X Pro object streams; 7.1.6 is the 14-channel Pro arrangement. All eight new presets and the corrected 5.1.2/7.1.2 presets were loaded with a JOC fixture through ad_orender and WASAPI: each built the expected speaker layout, exposed the matching positional channel map, and ended with `END_FILE reason 0`; a looped 5.1.4 run produced a non-silent virtual-cable capture. Unit tests assert the full ordered layout list, every channel count, and each config's speaker count.
- **Scope and limits.** DTS:X playback was not tested (out of scope). The host exposed no HDMI/AVR endpoint, so only physical USB ASIO and software AES67/ASIO loopback were exercised; the physical ASIO run was muted and no speaker acoustics, AVR rendering or display lip-sync were measured. The WPF UI end-to-end run used a generated local clip; real-film verification remains the separate harness run noted above.
