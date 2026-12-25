# AES67 长前瞻 #1 风险：custom mpv 原生 lookahead 节点 spike 实测

> 2026-12-21 · 接续 [stock mpv 探针](aes67-mpv-lookahead-spike.md) 与 [设计复核](aes67-gpu-mimo-design-review.md)。
> 范围：自编 mpv v0.42.0（MSYS2 UCRT64）中插入实验性上游原生节点，真实异步 FIR worker、30 s 前瞻队列、pause/seek/EOF 和 generation 作废、PCM 捕获对照。
> **不是** MiruPlay 产品集成：未接真实 GPU/Vulkan、`ao_aes67`、AES67/PTP、WASAPI 或视频硬解并发。

## 1. 结论

上一轮 stock mpv 探针把 #1 风险定位到两个具体陷阱：大 AO 缓冲在 EOF 后暂停会阻塞并被 `ao_drain` 清空；天真推迟音频 PTS 会破坏 A/V 同步。本轮把节点放到真正该在的位置——**输出滤镜链之后、AO feeder 之前**——并在真实 mpv 中做了最小可用实现，结果支持这条架构路线：

- **节点放在上游成立**：H=30 s 的 ready 前瞻在后台建成，AO 保持 0.2 s 小缓冲；没有 stock `ao=null` 的 `ao_drain` 阻塞，音频不等待整 30 s 预充即起播。
- **30 s 前瞻真的在 mpv 内成立**：45 s 节目在墙钟 4.220 s 时节点报告 `ahead=30.000s ready=120 chunks pending=0`；`time-pos`/`audio-pts` 正常推进。
- **pause/resume、near-EOF pause、自然 EOF 全部通过**：EOF 后暂停 ack 4.0 ms、resume 0.4 ms，节目总时长只增加暂停的 2 s；12 s 节目 12.143 s 正常结束。
- **seek/flush 与旧代次 GPU 任务作废成立**：seek ack 7.9–8.3 ms；reset 递增 generation、丢 pending/ready；慢 worker 下旧 generation 的在途结果被丢弃（`STALE_DISCARD job_gen=0 current_gen=1`），新代次从目标位置重建并恢复播放。
- **输出 PCM 正确**：真实 mpv 滤镜链 + `ao=pcm` 捕获到 9,216,000 个 float 样本，与独立 float64 零相位 FIR oracle 的**每个样本误差都 ≤ 1.87e-9**（相对 RMS -153.42 dB）；无丢样、无重复、边界补零一致。

同时发现两个必须写进产品设计的新问题：

1. **非关键帧 seek 会先计算目标之前的预滚 PCM**。mpv 从更早关键帧解码送入节点；节点按首帧 PTS 开工，导致 1.2 s 发 seek 到 30 s（关键帧在 25 s）时，mpv 到 4.579 s 才 `audio ready / starting audio playback`，seek 后多等约 **3.37 s**，预算了约 5 s 旧位置 PCM 后才追上目标。产品节点必须获得 seek target/handshake，或在提交 GPU 前跳过 pre-target 样本。
2. **spike 节点内存约为 188 MiB（H=30 s）**：raw 环 95.5 MiB，加上复制的 pending job 窗口/ready 结果最多约 92 MiB；虽然不再有 stock AO 大缓冲的数百 MiB 膨胀，但正式实现仍应改为单份固定 input/ready 环与零拷贝引用，而不是每块复制窗口。

因此，**#1 风险的 stock AO/天真 PTS 分支已被证伪，自定义上游节点的核心契约已被真 mpv 证实；Phase 2 门槛仍未完全关闭**，剩余缺口是真实流式 GPU 内核（全 625001 taps、D=6.5 s）、真实 `ao_aes67` 与真机 A/V 时钟。

## 2. 实现范围

新增 overlay 在 `tools/MpvLookaheadSpike/native/`：

- `af_lookahead_spike.c/.h`：一个 `mp_filter`，由 `player/audio.c` 插在 `mp_output_chain` 输出与 `ao_filter` 输入之间（仅 5 行接线；`mp_pin_connect(lookahead[in], chain[out])`、`mp_pin_connect(ao[in], lookahead[out])`）。
- 真实计算：65 taps 对称归一化窗 sinc 低通（`fc=0.12`，Hann 窗），零相位中心 `D=32` 样本；每个 250 ms chunk 在独立 worker 线程运行，先用 sleep 模拟 GPU 耗时（默认 20 ms/chunk）。
- 有界队列：`H=30 s` 前瞻，`raw` 历史环按 `H+2*chunk+3*D+2 s` 容量分配；worker 结果进入 ready 队列，按累计输出样本数生成连续 PTS。
- generation：`spell_reset()`（mpv seek/flush 会重置滤镜树）原子递增 generation，清空 pending/ready 与 raw；worker 计算前后各检查一次 generation，旧任务直接丢弃。
- EOF：输入到 EOF 后只调度 `[0,N)` 的剩余样本（左右越界按 0），排空后写 `MP_FRAME_EOF`。`MPV_LOOKAHEAD_TAIL=1` 可追加 D 个尾响应样本（本轮场景用默认 0）。
- 仅接收 packed/planar float PCM；本 spike 跑 16ch/48 kHz packed float（`fmt=0x5`）。

修改到 mpv 本身的只有 Meson 源列表与 `player/audio.c` 的接线，见 `native/mpv-lookahead-spike.patch`；其余节点是纯新增文件。

## 3. 实测矩阵

环境同上一轮：Windows x64，AMD Radeon 780M 所在机器；mpv 用 MSYS2 UCRT64 gcc 16.2.0、FFmpeg 9.1、libplacebo 7.387.0 从 v0.42.0 源树重编（CLI，`libmpv=false`、无 lua/javascript）。测试文件为已有 `mimo16_12s.mkv`/`mimo16_45s.mkv`（16ch/48k float）。

| 场景 | 配置 | 结果 | 证据 |
|---|---|---|---|
| 30 s 长前瞻稳态 | 45 s 夹具，H=30，chunk=250 ms，delay=20 ms | PASS：`FIRST_OUTPUT` 29 ms，`audio ready/starting` 0.100 s；4.220 s 时 `computed=34.750 s ahead=30.000 s ready=120 pending=0`；播放正常推进 | `native_h30.*` |
| 播放中暂停 3 s | 同 H=30，2.520 s 请求 pause | PASS：pause ack 4.0 ms，resume ack 0.3 ms；`time-pos/playback-time` 停在 2.400 s，恢复后继续，无 delaying audio | `native_pause.*` |
| EOF 后/尾段暂停 2 s | 12 s 夹具，H=30，10.214 s 请求 pause | PASS：ack 4.0 ms / 0.4 ms；停 2 s 后自然退出 14.168 s（无暂停 12.143 s + 2.001 s 暂停 + 24 ms 额外开销），`FINAL outputs=48 samples=576000 resets=0 stale=0` | `native_pause_eof.*` |
| 自然 EOF 排空 | 12 s 夹具，H=30，delay=20 ms | PASS：0.048 s 起播；`EOF_SENT wall_ms=11615`，11.988 s `finished playback reason 0`，12.143 s 退出；输出 576000 样本 | `native_eof.*` |
| 关键帧 seek + flush | 45 s，H=30，3.019 s seek 到 25 s | PASS：seek ack 8.3 ms；`RESET gen=1 pending_dropped=26 ready_dropped=93`；新代次 30 ms 后 `FIRST_OUTPUT pts=25.003`，3.03 s 已重新起播，样本继续 | `native_seek.*` |
| 慢 worker + 旧代次在途任务作废 | 45 s，H=4，delay=150 ms，1.2 s seek 到 25 s | PASS：ack 7.9 ms；`RESET gen=1 pending_dropped=14 ready_dropped=1`；随后 `STALE_DISCARD job_gen=0 current_gen=1 phase=before_compute`；新结果 150 ms 后输出 `pts=25.003`，约 1.63 s 已见 `time-pos=25.133` | `native_gen.*` |
| 非关键帧 seek 到 30 s | 45 s，H=4，delay=150 ms，1.2 s seek 到 30 s（关键帧 25 s） | **FAIL（集成契约缺口）**：seek ack 8.5 ms，但 mpv 4.579 s 才 `audio ready / starting audio playback`；新代次首个 PTS=25.003，说明节点先算了 5 s 目标之前 pre-roll | `native_stale.*` |
| PCM 内容与 float64 oracle | 12 s，H=1，delay=0，chunk=100 ms，taps=65，`ao=pcm` | PASS：WAV 36,864,068 B = 68 B 头 + 576000×16×4 B；9,216,000 样本全在 1e-6 内，最大误差 1.873e-9，相对 RMS -153.42 dB | `native_capture.*`, `native_compare.json` |

补充：`native_pause` 在 13 s 窗口末由探针主动 quit（日志 `finished playback reason 3`），不是自然 EOF；`native_pause_eof` 与 `native_eof` 才是自然退出（reason 0）。

## 4. PCM 正确性细节

`ao=pcm` 在真实 mpv 里拿到经过节点处理后的最终输出，节点在 mpv 的 output chain 之后，因此这次对比覆盖了“框架吐出帧 → 节点异步 FIR → mpv 拼回时间线 → PCM 写出”的样本完整性。

- 输入与输出 raw float32：576,000 帧/声道 × 16ch = 9,216,000 样本；输入 peak 0.03125，RMS 0.022093。
- Float64 参考：用与 C 节点完全相同的零相位 65-tap 归一化 Hann-window sinc（`D=32`），通过 FFT 直接卷积；边界按零填充。
- 输出 peak 0.031315621，oracle peak 0.031315621；最大绝对误差 1.87309e-9，RMS 4.7238e-10，相对 RMS 2.1336e-8（-153.42 dB），峰值误差 -174.55 dBFS。
- 前 64 样本边界最大误差 1.5768e-9，尾部 64 样本 1.4330e-9，中间 1.8731e-9；边界没有少算尾/首。
- `verify_capture.py` 可复跑，JSON 见 `results-custom/native_compare.json`。

## 5. 内存与延迟观测

### 5.1 内存

- H=30 节点原始环日志 `raw_mb=95.5`（`raw_cap ≈ 30.75 s × 48k` 帧 ×16ch float32）。
- spike 每个 pending job 复制 `(chunk+2D)×ch` 浮点窗口约 0.772 MiB；最坏 120 个排队/完成的 30 s 载荷约 92 MiB。
- 45 s 夹具 H=30 实测（包含自编 MSYS2 mpv 自身映射）：采样 WorkingSet 236.3→249.2 MiB，PrivateBytes 229.6→231.7 MiB，PeakWorkingSet 采样约 251 MiB。
- H=4 慢 worker 场景：WS 78.8→97.1 MiB、Private 70.0→79.1 MiB，说明大部分增量随 H 和队列载荷变化。
- 对比上一轮 stock `ao=null` H=30：WS 265.1 MiB、Private 410.6 MiB。上游节点没有消除这条 30 s PCM 队列的成本，但把成本放回可预测的节点内存；正式版用单份 input ring + ready ring/零拷贝可把每样本数据副本减掉。

注意：自编 MSYS2 mpv 自身 WorkingSet/Private 基线高于官方 stock CLI，不能把整进程内存全算到节点头上；节点自身可解释的缓冲约 95.5 + 最多 92 MiB。

### 5.2 启动/吞吐

- H=30/delay=20 ms 时，首个 chunk（250 ms 音频）在 29 ms 输出，mpv 约 0.10 s 起音，**没有等 30 s ready 才起播**；30 s `ahead` 在 4.220 s 达到。
- worker 每 20 ms 产 250 ms 音频，稳态约 12.5× 实时；这是 simulated latency 下的参考，不代表真实 GPU 的尾延迟。
- D=32（0.67 ms）很小，所以这个节点不重测 6.5 s 中心延迟的起播等待；那一部分由上一轮 `lavfi` 时序模型验证（延迟 6.5 s 后必须丢掉启动静音并还原 PTS）。

## 6. 本轮发现的产品级问题

### 6.1 非关键帧 seek 的 pre-roll 计算与起播延迟（高）

mp4/mkv 视频关键帧间隔远大于音频帧；精确 seek 到目标 T 时，mpv 从 ≤T 的关键帧/音频起点送样本，由核心丢弃 T 之前的输出。测试文件 45 s 夹具关键帧在 0, 8.333, 16.667, 25, 33.333, 41.667 s。

- seek 到关键帧对齐的 25 s：节点重置后第一帧 PTS=25.003，正常 30 ms 出新块，3.03 s 起音。
- seek 到 30 s：重置后第一输入 PTS=25.003，节点把它当新节目起点，先调度/计算 5 s pre-roll；mpv 日志显示 1.140 s `execute seek`，4.579 s 才 `audio ready / starting audio playback`（3.44 s 后）；直到 mpv 收到覆盖目标的音频才起播。
- 本 spike 只有 65 taps 且 worker 150 ms/chunk 都会多等 3.37 s；真实 D=312500（6.5 s）时，如果每块前向窗口要在 pre-roll 上多做，延迟、无用 GPU 算力和显存/拷贝都会成倍放大。
- 需要在 reset 时传入 mpv 的 seek target（或上游提供 `reset_to(pts)`/generation 与 target），在提交第一个 GPU window 前跳过 `pts < target` 的输入，仅保留 `[target-D, target)` 的历史或明确首窗补零；并在 PTS 上把 `out_start` 锚到目标/目标之后的真实样本 PTS，而不是盲信 reset 后第一帧。

### 6.2 spike 的内存复制不是产品实现

+raw 环 95.5 MiB + pending job 窗口副本 + ready 结果约 92 MiB；真实产品应在 pinned host 环内按样本范围引用，GPU 只保留常量频谱/工作区，不为每个任务复制整窗。否则 H=60 s 时载荷约翻倍，叠加真 GPU 1.3 GiB 频谱后容易超出低显存/共享内存预算。

### 6.3 EOF 仍需明确产品语义

本节点默认只输出 `[0,N)`（`MPV_LOOKAHEAD_TAIL=0`）并已实测自然 EOF。零相位 FIR 若要求保留原始结尾之后的 post-ringing，需要输出 `[0,N+D)`；设计/产品需要明确“只播到文件结尾”还是“完整尾音”，后者会多出最多 D 样本（6.51 s），并且 AO 的 EOF 排空/暂停策略要一起定义。代码保留了 D 尾响应开关，但本轮未把它纳入通过矩阵。

### 6.4 PTS 不是整数 seek target

seek 到 25 s 后第一块 PTS 为 25.003 s（音频帧/关键帧起点），不是 25.000 s。下游对 A/V 同步的记账必须用节点实际 PTS 与样本偏移，不能用“seek 目标 + 样本数/采样率”假设完全相等；否则毫秒级误差在长时间播放/多次 seek 后会积累或触发错误丢样。

## 7. 对设计的更新建议

1. 保留“上游有界 lookahead 节点 → ready ring → AO”的架构；不要把 30–60 s 队列放入 AO 的 device/soft buffer。
2. 把节点放进自编 mpv 的 `mp_filter` 输出链与 AO feeder 之间，按 generation 作废旧工作在本次 spike 已验证可行；正式版需要单独的设计文档/上游维护成本评估（GPL 源修改）。
3. 增加 `seek target` 握手/丢弃 pre-target 的契约（本轮真实发现），并将它加入 Phase 2 验收。
4. 真实启动等待要分两段：D 零相位初始不可输出窗口（设计 6.51 s，预充策略另定）与队列 H 的后台填充；不要让 H 全满才起音。
5. 继续做真实 GPU worker（Vulkan 分区 MIMO、160M taps、H=30–60 s、真实视频并发）替换本 spike 的 CPU 65-tap + sleep 模型；然后才接 `ao_aes67`/AES67。

## 8. 验收判定

| 设计问题 | 本轮状态 |
|---|---|
| mpv 上游能否持有几十秒前瞻 | **部分通过**：真实 mpv 内上游节点可达 H=30 s，稳态/暂停正常；未测 H=60 s、真实 GPU 延迟 |
| pause/resume | **通过（spike 范围）**：mid-stream 与 near-EOF 均低毫秒 ack、无阻塞、自然结束；实际 AES67 AO 待测 |
| seek/flush | **通过 + 发现缺口**：关键帧对齐 seek 与慢 worker generation 作废通过；非关键帧 seek pre-roll 需产品修复 |
| EOF | **通过（默认语义）**：自然 EOF 输出数正确、无丢样；完整零相位尾响应策略待定 |
| 旧代次 GPU 任务丢弃 | **模型通过**：reset 丢 pending/ready + 在途 worker 结果 generation 校验 `STALE_DISCARD`；真实 Vulkan 异步队列待测 |
| PCM 正确性 | **通过**：真实 mpv 捕获与独立 float64 oracle 9,216,000 样本全在 1e-6 |
| 真实 GPU/视频并发/AES67/PTP/AO | **未测** |

## 9. 证据与复现

- 节点源：[af_lookahead_spike.c](../tools/MpvLookaheadSpike/native/af_lookahead_spike.c) / [af_lookahead_spike.h](../tools/MpvLookaheadSpike/native/af_lookahead_spike.h)
- mpv 接线 patch：[mpv-lookahead-spike.patch](../tools/MpvLookaheadSpike/native/mpv-lookahead-spike.patch)；应用脚本：[apply_mpv_spike.py](../tools/MpvLookaheadSpike/native/apply_mpv_spike.py)；构建脚本：[build-custom-mpv.ps1](../tools/MpvLookaheadSpike/native/build-custom-mpv.ps1)
- 场景脚本：[run-native-scenarios.ps1](../tools/MpvLookaheadSpike/run-native-scenarios.ps1)；PCM 对照：[verify_capture.py](../tools/MpvLookaheadSpike/native/verify_capture.py)
- 原始结果（每个场景 `events.csv / samples.csv / mpv.log / stderr.log`；PCM 场景还有 `native_capture.wav` 与 `native_compare.json`）：`tools/MpvLookaheadSpike/results-custom/`
- 上一轮 stock 结论：[aes67-mpv-lookahead-spike.md](aes67-mpv-lookahead-spike.md)；原始记录归档在 `C:\WorkSpace\Claw\artifacts\miruplay-aes67\mpv-lookahead-native-results.zip`。
