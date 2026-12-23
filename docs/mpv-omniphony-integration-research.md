# mpv-omniphony / Omniphony 接入调研

> 日期：2026-12-21（UTC+8） · 性质：调研结论（初稿）；同日已按结论落地，实施进展见下方说明。
> 关联文档：[HDR、全景声直通与 Dolby Vision 说明](playback-hdr-atmos.md)。本文第 2 节的 Omniphony 事实以本报告为准，旧文该节是 2026-12-14 之前的快照。

> **实施更新（2026-12-21 晚）**：已用 `mgth/mpv orender-v0.8.0` + `ao_aes67.c` 自建合并运行时（`runtime-dist/miruplay-libmpv-spatial-0.42.0-miruplay.7.zip`，144 DLL，含 `ad_orender`/`ao_asio`/`ao_aes67` 与 `orender.dll` + 三个桥 DLL），ABI 3 的 `ao_aes67` 支持 1–64 声道。因此下文“首版不支持 AES67/ASIO 多声道、7.1.4/9.1.6 留到后面、先做 spike”的阶段性建议已被实施取代：现在空间音频可与 ASIO（`ao=asio`）或 AES67（16ch/64ch）组合，仍与直通、DSP 图互斥。实测 libmpv + ad_orender 把 1s E-AC-3 JOC 样本渲染为 12ch(7.1.4) 与 16ch(9.1.6) / 48 kHz / float32 WAV；未在真实 ASIO/AES67 硬件上验证。

## 结论先说

1. **mpv-omniphony 不是解码器库本身。** 真正解码的是 [harletty-bridge](https://github.com/harletty/harletty-bridge) 的三个 Rust 插件（Dolby / DTS / IAMF），对象渲染是 [Omniphony](https://github.com/mgth/Omniphony) 的 `liborender`（VBAP）；`mpv-omniphony` 只是打包仓库，代码在 [`mgth/mpv`](https://github.com/mgth/mpv) fork 的 `ad_orender` 解码器和 `ao_asio` 输出里。它确实能**在播放器内软件解码并渲染** TrueHD Atmos、E-AC-3/AC-3 JOC、DTS / DTS-HD / DTS:X / Auro-3D 和 IAMF（Eclipsa）。
2. **输出是 N 声道 float PCM，不是 Atmos/DTS:X 码流。** 对象经 VBAP 渲染到配置的扬声器布局（仓库现提供 8 个 legacy 布局（2.0–7.1）与 12 个 Dolby Atmos overhead 布局（2.1.2/3.1.2/4.1.2/4.1.4/5.1.2/5.1.4/7.1.2/7.1.4/7.1.6/9.1.2/9.1.4/9.1.6）；同一套布局也用于 DTS:X / DTS:X Pro 对象渲染），再回到 mpv 的音频链交给 AO。因此它与现有“功放解码 Atmos”的位流直通是**两种互斥路线**，不会点亮功放的 Atmos/DTS:X 灯。
3. **可行，且不必自己写解码器。** 上游已发布 `libmpv-omniphony-v0.8.0-windows-x86_64.zip`：`libmpv-2.dll` 与上游 libmpv 同一 C ABI，MiruPlay 现有的 P/Invoke 嵌入方式可直接加载；许可证 GPL-3.0-or-later 与本仓库一致。
4. **推荐做法：保留现有默认运行时，新增一个由本仓库自建的“合并运行时”**——以 `mgth/mpv` 的 `orender-v0.8.0`（基于 mpv v0.42.0）为底，移植我们的 `native/mpv/ao_aes67.c`，把 `orender.dll` + 三个 harletty 桥 DLL 一起打进 `runtime-dist`，用新哈希门禁校验。空间音频作为**默认关闭的实验性设置**；打开后只对本次播放会话设置 `ad=orender` 等选项。
5. **首版不要碰直通、DSP 和 AES67 三条现有音频路径**：直通与对象渲染二选一；空间音频开启时跳过 MiruPlay 的 DSP/响度滤波图（`channelsplit` 只认 stereo/5.1/7.1）；AES67 AO 只接受 mono/stereo/5.1/7.1（≤8 声道）。这三件事任意一项都能把“多声道已渲染”变回静音/失败。
6. **先做半天到一天的 spike 再立项**：直接用官方 zip + harletty v0.10.0 + 真实片源，用独立小 harness 验证 5.1/7.1 走 WASAPI 能出声、声道顺序正确、seek/切轨正常。此前只验证过 v0.7.0 的离线 TrueHD→9.1.6 WAV 渲染，v0.8.0 实时播放尚未实测。

## 1. 上游三个仓库与数据流

| 仓库 | 作用 | 版本 / 许可（2026-12-21 核对） |
| --- | --- | --- |
| [mgth/Omniphony](https://github.com/mgth/Omniphony) | 渲染引擎与布局；`orender.dll` 就是它的 C ABI；另有 `orender.exe` / Studio / CLI | **v0.8.0**（2026-12-18），GPL-3.0-or-later |
| [mgth/mpv-omniphony](https://github.com/mgth/mpv-omniphony) | 构建 / 打包 / CI，**不含 mpv 代码**；发布 Windows SDK 与播放器 zip | **v0.8.0**（2026-12-18），`mpv-fork.env` 钉 `mpv` 为 `v0.42.0` + fork `orender-v0.8.0`（`65d88ee5…`）；fork 为 GPL-2.0-or-later |
| [harletty/harletty-bridge](https://github.com/harletty/harletty-bridge) | 三个解码插件：`harletty_dolby_bridge.dll`、`harletty_dts_bridge.dll`、`harletty_iamf_bridge.dll` | **v0.10.0**（2026-12-17）；`bridge_api 0.6.0`，要求 Omniphony ≥ 0.7.0（0.8.0 可用）；GPL-3.0-or-later 包装，内含 Apache-2.0 / LGPL-2.1-or-later 等组件 |

数据流（Windows 嵌入 libmpv 时）：

```text
容器里的 TrueHD / E-AC-3 / AC-3 / DTS… 访问单元（AU）
  → mpv demux
  → ad_orender（mgth/mpv fork，显式 --ad=orender 才启用）
  → liborender（orender.dll）加载 harletty_*_bridge.dll
  → 解码出 PCM + OAMD 对象元数据 → VBAP 到扬声器布局
  → N 声道交错 float PCM 回 mpv 音频链（可被重采样，和位流直通不同）
  → mpv AO：wasapi / asio（fork 自带）/ aes67（我们自己的）/ pcm（导出用）
```

要点（源码核对）：

- 选择门控在 fork 的 `filters/f_decoder_wrapper.c`：只有 codec 为 `truehd / eac3 / ac3 / dts / iamf` 且 `ad` 偏好列表含 `orender` 时才把 `ad_lavc` 换成 `ad_orender`。`ad` 是优先级表：`--ad=orender` 后其他解码器仍会作为后备；AAC/FLAC/Opus 等照旧走 lavc。**所以必须显式设置 `ad=orender`，不设置就是完全不启用。**（SDK zip 的 README 写“on by default for the codecs ad_orender claims”与 v0.8.0 源码不符，以源码为准。）
- v0.8.0 的 `ad_orender` 对整条轨道保持选中。**对象轨**走空间 VBAP；**纯声道内容**由 `--ad-orender-channel-mode` 决定：默认 `auto/spatial` 会连普通 5.1 也经虚拟 bed 重新 VBAP；设 `host` 则交给原生子解码器（`--ad-orender-host-decoder=lavc` 或 `spdif`），只让带对象的轨走对象渲染。首版应设 `host` + `lavc`，这样普通 DTS-HD MA/AC3 5.1 的听感与今天一致。
- 输出布局由 `--ad-orender-config` 指向的 Omniphony YAML 决定（`layouts/*.yaml` 的扬声器坐标表），不是 `ad_orender` 的命令行开关。可通过 `--ad-orender-bridge-path` 覆盖桥路径；三个桥用 Windows 的 `;` 列表或重复传多个 DLL 文件路径。**必须是 DLL 文件而不是目录**，给目录会建引擎失败并回退原生解码（旧版只在 verbose 日志可见）。`--ad-orender-library` 必须显式给 `orender.dll` 绝对路径：它按“宿主 exe 同目录”找，而 MiruPlay 的 DLL 在 `runtime/libmpv` 子目录。
- mpv 侧硬上限：通过 mpv 的布局最多 64 声道（FFmpeg 重采样同样）；引擎本身支持更宽。对我们够用。
- v0.8.0 源码注释明确：没有配置文件时 OSC **默认开启**并监听 9000；我们的产品应生成并传入自己的一份 config（`render.osc: false`），避免防火墙弹窗、端口冲突，也不受用户机器上 Studio 保存的全局配置影响。
- v0.7.0 上曾实测过的坑（升级 0.8.0 后要复测）：9.1.6 布局曾需 `--audio-channels=unknown16` 才能避免 mpv 按自己的声道位序重排（否则顶部/wide 声道静音）。7.1.4 是否不需要、以及 v0.8.0 是否仍如此，需用测试音轨确认声道顺序。

## 2. 能解什么、不能解什么

| 输入 | 支持 | 说明 |
| --- | --- | --- |
| TrueHD（含 Atmos / MAT） | ✅ Dolby 桥 | 对象元数据 OAMD → VBAP |
| E-AC-3（Dolby Digital Plus）与 AC-3，含 JOC/Atmos | ✅ Dolby 桥 | 流媒体常见的 DD+ Atmos；普通 AC3 无对象 |
| DTS、DTS-HD、DTS:X、Auro-3D（DTS-HD 承载） | ✅ DTS 桥 | DTS:X 对象支持是 0.8/0.9 才补全的较新功能，验证面应比 TrueHD 更大 |
| IAMF / Eclipsa Audio | ✅ IAMF 桥 | Windows 版把 Opus 静态链接进桥 |
| AAC / FLAC / Opus 等普通音频 | 不经 orender | 仍走 mpv lavc；`channel-mode=host` 时上述 5 类 codec 的纯声道轨也走 lavc |
| 输出 | 20 个可选布局：8 个 legacy（2.0 / 2.1 / 4.0 / 4.1 / 5.0 / 5.1 / 6.1 / 7.1）与 12 个 Dolby Atmos overhead 布局（2.1.2 / 3.1.2 / 4.1.2 / 4.1.4 / 5.1.2 / 5.1.4 / 7.1.2 / 7.1.4 / 7.1.6 / 9.1.2 / 9.1.4 / 9.1.6），DTS:X 共用 | 通过 YAML 扬声器坐标任意定；电平/削波由渲染器检测计量，v0.7.0 源码核查时**无 limiter**（v0.8.0 未逐行复核） |

必须讲清的限制：

- 这是独立实现的对象解码 + VBAP，不是 Dolby/DTS 官方认证的解码器；不要宣传成“Dolby Atmos 认证”。
- 输出端必须真的收 N 声道 PCM。常见的 Windows/HDMI 功放 WASAPI 端点多数只暴露 7.1（8 声道）；**12 声道的 7.1.4 或 16 声道的 9.1.6 需要支持多声道的 ASIO 接口/虚拟声卡或专业多声道设备**，否则 AO 协商失败。首版优先提供 5.1 / 7.1（8 声道以内）布局，让普通用户不换硬件也能得到对象下混；5.1.2 也是 8 声道但 Windows 标准扬声器掩码未必接受，需实测。
- Windows 包只发 x64，二进制未签名。
- 本次没有实测 v0.8.0 实时播放，也没有 DTS:X 样本的实测结论；下面第 7 节是验证清单。

## 3. 上游 Windows SDK 的可用性与接入前检查

`https://github.com/mgth/Omniphony/releases/download/mpv-v0.8.0/libmpv-omniphony-v0.8.0-windows-x86_64.zip` 已下载核对：

- 64,194,378 字节，SHA-256 `a35db5b3381b779f05ccc68d2b2d4767824c1f16596ee00b0385d555beb442f7`；86 个文件 / 76 个 DLL。
- 关键成员：`libmpv-2.dll`（18,277,384 字节）、`orender.dll`（14,993,408 字节）、`omniphony-tracker.exe`（3,618,304 字节，头部追踪辅助，可随包保留）、`include/orender.h`、`mpv.def`、`libmpv.dll.a`。
- 依赖 DLL 包含 `libplacebo-387.dll`、`avcodec-63.dll`、`avformat-63.dll`、`swresample-7.dll`、`dovi.dll`、`libdav1d.dll`。上游 README 称 stable 轨自 mpv v0.42.0 起同样带原生 DV Profile 7 FEL，但这套依赖是“已发布版本”，不是 MiruPlay 现在钉的 shinchiro 20261111 构建的精确版本，**必须用 MiruPlay 的能力探测和 FEL 样片复核**。
- harletty v0.10.0 Windows zip 已核对：2,200,461 字节，SHA-256 `81f6a40fc6338c8adc3bc11436ff151396775b3f290f4847b378d9f3017d2903`，内含三个桥 DLL 与 `LICENSE.GPL-3.0` / `LICENSE.LGPL-2.1` / `LICENSE.Apache-2.0` / `LICENSE.Opus` / `LICENSE.iamf-rs` / `LICENSES.txt` / `NOTICE.dca`。
- 已知未实测：官方 zip 的 libmpv 是否与 MiruPlay 当前的 `MpvRuntimeCapabilityProbe` 全部兼容（版本串、`libplacebo` 探测、FEL 判定），以及 7.1.4 在真实设备上的 WASAPI 协商。

网络与依赖细节（若走自建）：上游 stable 构建的关键 meson 参数是 `-Dorender=enabled -Dasio=enabled`，ASIO 需要 Steinberg SDK 头（CI 里拉 setup-asio-sdk action）；libmpv SDK 与播放器包是同一构建。`ad_orender` 的引擎与桥都在运行时 `dlopen`，构建 libmpv 时不需要先有 `orender.dll`。这对我们在 MSYS2 UCRT64 里复用现有 `native/README.md` 的构建流程很关键。

## 4. 对照 MiruPlay Windows 现状

| 维度 | 现状（本仓库） | 与 Omniphony 的交叉影响 |
| --- | --- | --- |
| 运行时 | `runtime/libmpv/libmpv-2.dll`，shinchiro mpv `20261111-git-bcde6b93cc` = **mpv v0.42.0-38-gbcde6b93c**；libplacebo 7.391.0、FFmpeg N-128766（含 `dovi_split`）；140 DLL；`native/README.md` 记录 MSYS2 UCRT64 / GCC 16.2 构建与自定义 `ao=aes67` | mpv-omniphony v0.8.0 底是 **v0.42.0 发布 tag**（比当前 pin 旧 38 个提交），自带依赖版本也不同。直接换官方 zip 等于同时换了视频栈与 FFmpeg/libplacebo，需要 HDR/FEL 能力回归 |
| 加载方式 | `Services/LibMpvRuntime.cs` 进程内加载 `libmpv-2.dll`，把运行时目录临时加入 DLL 搜索路径；`LibMpvPlaybackSession.cs` 逐项 `SetOption` | 同一 C ABI 可用；新加 DLL 仍在 `runtime/libmpv`，`orender.dll` 路径需显式传，不能依赖“宿主 exe 同目录”搜索 |
| 码流直通 | 设置开启时 `audio-spdif` + `audio-exclusive`，直通 `truehd,eac3,ac3,dts,dts-hd`；设备拒绝时会回退 PCM 解码 | `ad=orender` 同时存在时，回退可能从 lavc 变成 orender（`ad` 是偏好表）。首版在直通模式下**不要设置 `ad=orender`**，让两条路线显式互斥 |
| DSP / 响度 | `AudioDspFilterGraphCompiler` 生成 `channelsplit`（channel_layout 为 7.1 / 5.1 / stereo）、`alimiter` 等的 `lavfi` 图，并带 `--audio-channels=auto`、`--audio-spdif=no`、`--audio-exclusive=no` | `channelsplit` 只按 2/6/8 声道布局配置；`ad_orender` 输出 8–16 声道 float 时图形不匹配（至少 12/16 声道会失败/被重混）。v1 空间音频与 MiruPlay DSP 互斥（跳过整段 DSP 设置）；后续再决定只为 7.1/5.1 布局开放 |
| AES67 / ST 2110-30 | `ao=aes67`，优先级高于直通；`ao_aes67.c` 只接受 mono / stereo / 5.1 / 7.1，`AES67_MAX_CHANNELS 8`；忽略独占与直通但会经过 mpv 音频链 | 7.1.4/9.1.6 不能直进 AES67；空间音频开启时先禁用/忽略 AES67，或未来仅允许 5.1/7.1 布局作为显式组合并重测 |
| 许可 | 本仓库 GPL-3.0-or-later，运行时 `-Dgpl=true`；第三方声明在 `THIRD-PARTY-NOTICES.md` | Omniphony / mpv-omniphony / harletty 包装为 GPL-3.0-or-later，兼容。需补：新组件的许可文本、修改的 mpv fork 源码获取方式/对应源码、FFmpeg/libplacebo 等的既有声明 |

当前 pin 比 fork 基线新的 38 个提交及依赖版本差是**最大的隐性回归面**；设置页能力探测会诚实地把 FEL 标成“不支持”，但用户不会接受视频功能倒退。

## 5. 方案对比与推荐

| 方案 | 做法 | 优点 | 缺点 / 结论 |
| --- | --- | --- | --- |
| A. 官方 SDK 直接替换默认运行时 | 用 `libmpv-omniphony` zip 的 DLL 换掉 `runtime/libmpv` | 最快、零构建；官方构建 | 丢掉 `ao=aes67`（他们的构建没有我们的 AO），视频栈回退到旧 pin/旧依赖，FEL 等能力待验证。**只适合作为 P0 评估包，不做最终方案** |
| **B. 自建合并运行时（推荐）** | 以 `mgth/mpv` `orender-v0.8.0` 为底（必要时把 orender 补丁序列 rebase 到 `bcde6b93`），加回 `native/mpv/ao_aes67.c` + `aes67-registration.patch`；按上游 `release.yml` 的 meson 参数构建，产出新的 `runtime-dist` zip 与哈希；`Get-LibMpvRuntime.ps1` / `Publish-Release.ps1` 更新校验 | 保留 AES67 与现有应用代码；每 3–6 个月 rebase 上游 tag 即可；与上游构建方式一致 | 需要 Windows MSYS2 构建链与 CI；FEL/HDR 回归、ASIO SDK 头（仅当启用 `ao_asio`）与许可声明工作量。仍是目前最平衡的路线 |
| C. `orender.exe` 伴生进程 + 虚拟声卡 | 播放器位流交给外部进程，PCM 经虚拟设备回环 | 不动 libmpv | 延迟/音画同步/暂停/seek/音量全部另做；还要用户装虚拟声卡。**不推荐** |
| D. 直接在 C# 里 P/Invoke `liborender` C ABI 并自管解码 | 自己把压缩 AU 喂给引擎 | 理论上最可控 | 要重做 ad_orender 胶水（时间戳、seek、缓冲、轨道切换、通道布局、OSC 生命周期），并自解 TrueHD/EAC3/DTS 容器；投入远大于复用 fork。**当前不做** |
| E. 等上游 mpv 合并 | — | — | `ad_orender` / `ao_asio` 目前只在 `mgth/mpv` fork，没有进 mpv 0.42.0 上游；不能作为排期前提 |

方案 B 的两个子选项：

- **B1（先做）**：从 fork tag `orender-v0.8.0` 拉分支 `miruplay/spatial`，只加回我们的 AES67 两个文件与注册补丁。改动最少、与上游 tag 对齐；代价是视频栈从 pin 的 `bcde6b93` 回到 `v0.42.0`，依赖（libplacebo 7.39x / FFmpeg 9.1）版本对齐官方 zip。验收必须过 HDR10/HDR10+/DV P7 FEL 样片与设置页能力探测。
- **B2（B1 不过时）**：在 MiruPlay 当前 pin `bcde6b93` 上 cherry-pick `mpv-omniphony` 导出的 `orender/` 补丁序列（README 的 `scripts/export-patches.sh`，共 40+ 个 orender 补丁；ASIO 单独一组可不要），保留 `ao_asio` 可选。视频栈零漂移，但每次上游更新都要重放补丁。

## 6. 首版落地清单

1. **运行时**：`native/` 增加 `spatial/` 构建说明与补丁来源记录；`native/runtime-dist/` 新增合并 zip（含 `orender.dll`、三个桥 DLL、`omniphony-tracker.exe`、全部依赖与新 `libmpv-2.dll`）；更新 `tools/Get-LibMpvRuntime.ps1`、`tools/Publish-Release.ps1` 的哈希/DLL 数（现有 140 DLL 的计数也会变）。
2. **设置**：`AppSettingsStore` 新增 `AudioSpatialEnabled`（默认 `false`，旧 settings.json 兼容）与 `AudioSpatialLayout`（首版 `5.1` / `7.1`，可扩展 `5.1.2` / `7.1.4` / `9.1.6`）；UI 用 Fluent 风格开关 + 说明文字（“软件解码并渲染对象音频，输出多声道 PCM；不等同于功放 Atmos 直通；需要与声道数匹配的输出设备”）。五语言资源同步。
3. **选项（只在本次会话启用时下发）**，在 `LibMpvPlaybackSession` 的音频初始化里追加：

```csharp
// 仅当 spatialActive：音频直通关闭、AES67 关闭、MiruPlay DSP 未启用
SetOption("ad", "orender");
SetOption("ad-orender-library", Path.Combine(runtimeDirectory, "orender.dll"));
SetOption("ad-orender-bridge-path", string.Join(';', new[] {
    "harletty_dolby_bridge.dll", "harletty_dts_bridge.dll", "harletty_iamf_bridge.dll",
}.Select(name => Path.Combine(runtimeDirectory, name))));
SetOption("ad-orender-config", spatialConfigPath); // 本应用自管 YAML：布局 + osc: false
SetOption("ad-orender-channel-mode", "host");   // 只有对象轨走 VBAP，纯声道轨回 lavc
SetOption("ad-orender-host-decoder", "lavc");
SetOption("audio-channels", "auto");
// 不设置 audio-spdif；不编译/不添加 --af DSP 图
```

   同时必须在 `LibMpvPlaybackSession` 中显式处理优先级：`audio-spdif` 开启（`MpvAudioPassthroughMode` 非 Off）时不设 `ad=orender`；`AudioAes67Enabled` 时不设；`AudioDsp.Enabled` 时首版不启用（或在 UI 上置灰并解释）。“direct/exclusive”模式可以保留，但需在 7.1 端点上实测；最稳妥先用默认 WASAPI 自动模式。
4. **自管配置**：把布局 YAML 与 base config 放进 `runtime/libmpv/omniphony/`，config 写 `render.osc: false`（v1 不需要 Studio 监督），bridge 与布局都指向运行时目录的绝对路径——不要读 `%ProgramData%\omniphony\config.yaml`，否则用户装了 Studio 后行为会被外部状态改变。
5. **能力探测/降级**：`MpvRuntimeCapabilityProbe` 增加“orender 可用”检查（能否列出/加载 `ad_orender` 与引擎 ABI 匹配，例如启动一次 `ad=orender` 的 throwaway client）；运行时缺 DLL 时设置项禁用并回退现有解码，不抛给用户。日志中必须确认 `ad_orender` 真正创建成功，而不是 `orender_create failed` 后静默回 lavc（旧版只有 verbose 才能看到）。
6. **默认关闭**：不开启空间音频时 `ad` 不设置，行为与今天完全一致——这是回滚路径，也是发布默认值。

## 7. 分阶段与验证矩阵

| 阶段 | 内容 | 退出条件 |
| --- | --- | --- |
| P0 spike（0.5–1 天，不改产品） | 官方 `libmpv-omniphony-v0.8.0` zip + harletty v0.10.0 + 布局 config；最小 harness（可用 C# P/Invoke 或 mpv 播放器 zip） | TrueHD Atmos→7.1 WAV/PCM 各声道非静音且顺序对；E-AC3 JOC、DTS:X、DTS-HD MA（非 X）、AC3 5.1（host mode 与现 lavc 逐样本/听感一致）；AAC/FLAC 不受影响 |
| P0 稳定性 | pause/resume、±60 s seek、切音轨、EOF、连续 1 小时、CPU/内存/延迟 | 无崩溃、无累积漂移、音画同步可接受、CPU 留余量 |
| P1 合并运行时构建 | B1 分支 + ao_aes67；打包；哈希门禁；跑现有测试 | `dotnet test` 全量 + Release build 通过；`MpvRuntimeCapabilityProbe` 报告 HDR/FEL 与现版本一致；AES67 回归用例通过 |
| P2 产品接入 | 设置/持久化/五语言/Fluent UI；选项下发与优先级；能力探测；日志 | 开关关闭行为零变化；开启后 7.1 真机出声；直通/AES67/DSP 冲突路径有测试 |
| P3 硬件扩展（可选） | `ao=asio` 输出、7.1.4/9.1.6 多声道、AES67 仅 5.1/7.1 组合、Studio OSC 监督 | 至少一台真实 12 声道设备或 ASIO 接口实测 |

真实片源至少准备：TrueHD Atmos（UHD-BD）、E-AC3 JOC（流媒体）、DTS:X、DTS-HD MA 5.1 非 X、AC3 5.1；外加普通 AAC/FLAC 对照。仓库不提交任何版权片源。

## 8. 风险与未决问题

- **视频回归**：v0.42.0 tag vs 当前 `bcde6b93`（38 commits）与依赖版本差；FEL 需 `libplacebo` EL 重建 API + 带 `dovi_split` 的 FFmpeg。上游 stable README 声称已带 FEL（依赖含 `dovi.dll`、`libplacebo-387.dll`），但必须用本仓库能力探测 + FEL 样片确认，不能只看 README。
- **DTS:X / Auro-3D / IAMF 样本面**：DTS:X 对象是桥 0.8–0.10 才补齐的功能，回归样本和已知问题要按上游 `docs/dtsx-*.md` 跟；不要首版就把 DTS:X 当成熟功能宣传。
- **削波**：v0.7.0 源码核查时渲染路径无 limiter；首版在不启用 MiruPlay DSP（含 alimiter）的情况下，高电平对象混音可能削波。后续要评估把 MiruPlay 的 limiter 作为独立后级滤波器（并保证声道布局兼容），或使用引擎自身计量/电平设置。
- **多声道输出**：WASAPI 端点 `audio-exclusive` 与 5.1.2/7.1.4 协商、驱动最大声道数、Windows 声音设置里的扬声器配置都会影响成败；7.1 以下是最确定的首发范围。
- **版本/ABI 耦合**：引擎 ABI 0.12、bridge_api 0.6.0；harletty v0.10.0 针对 v0.7.0 构建但桥接口同 0.6.0，可与 v0.8.0 引擎加载。三者的精确版本与 SHA-256 必须和运行时 zip 一起钉死；升级要成组做。
- **许可与声明**：`docs/playback-hdr-atmos.md` 旧文“harletty-bridge 为 Apache-2.0、需用户自行提供”已过时：包装是 GPL-3.0-or-later，可以随 GPL-3.0-or-later 的 MiruPlay 分发，但要带 `LICENSE.GPL-3.0`、`LICENSE.LGPL-2.1`、`LICENSE.Apache-2.0` 等与对应源码获取方式，更新 `THIRD-PARTY-NOTICES.md`。
- **未签名二进制**：上游 zip 无签名，SmartScreen/杀软可能拦；更新运行时说明与安装器提示。
- **误以为已启用**：桥路径写错（给了目录）会静默回 lavc；必须用日志/探针识别真正走的是 `ad_orender` 还是回退。

## 9. 一页决策建议

- **值得做**：它填的是 MiruPlay 目前没有的能力——没有 Atmos/DTS:X 功放或只想用本地扬声器/耳机时，软件对象渲染仍能得到三维声场；且现有 C ABI、GPL 许可、自建运行时路径都相容。
- **不要把它当直通替代品**：功放 Atmos/DTS:X 直通继续默认保留；空间音频是第二条可选路线，默认关闭。
- **最小下一步**：按 P0 清单用官方 SDK zip 做 0.5–1 天的 spike；通过后按 B1 建合并运行时，先只发 5.1/7.1、WASAPI、无 DSP、无 AES67、直通关的 MVP；用真机验证“出声 + 声道顺序 + 切轨/seek + 视频 HDR/FEL 无回归”后再扩到 7.1.4/9.1.6 与 ASIO。

## 10. 来源

- mpv-omniphony v0.8.0：<https://github.com/mgth/mpv-omniphony/tree/v0.8.0>（README、`mpv-fork.env`、`packaging/libmpv-README.md`、`scripts/export-patches.sh`）
- Omniphony v0.8.0：<https://github.com/mgth/Omniphony/tree/v0.8.0>（`docs/mpv-omniphony.md`、`docs/install/windows.md`、`layouts/`）
- harletty-bridge v0.10.0：<https://github.com/harletty/harletty-bridge/releases/tag/v0.10.0>（README、`.omniphony-ref`）
- SDK zip 与桥 zip：上面的 release 资产；核对时下载到本地临时目录，按大小/SHA-256/成员清单核验。源码浅克隆了 `Omniphony/`、`mpv-omniphony/`、`harletty-bridge/`，mpv 源码切片（`ad_orender_v080.c`、`ao_asio_v080.c`、`f_decoder_wrapper_v080.c`）用于行号引用。
- 本仓库：`runtime/libmpv/README.md`、`native/README.md`、`native/mpv/ao_aes67.c`、`docs/playback-hdr-atmos.md`、`src/MiruPlay.Windows/Services/LibMpvPlaybackSession.cs`、`AudioDspFilterGraphCompiler.cs`、`tools/Get-LibMpvRuntime.ps1`、`THIRD-PARTY-NOTICES.md`。
- 先前实证（wiki 记录，v0.7.0 时代）：TrueHD Atmos 30.5 s 渲染到 9.1.6 16ch float WAV 约 1.9 s；`--ad-orender-bridge-path` 必须传 DLL 文件；`--audio-channels=unknown16` 保证声道顺序。
