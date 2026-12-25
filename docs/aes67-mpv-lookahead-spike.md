# AES67 GPU MIMO FIR Phase 2：mpv 前瞻管线 spike 实测报告

> 2026-12-21 · 针对 AES67 GPU MIMO FIR 与预读管线设计 v0.1（设计原件未随本实验分支导入）的 **#1 软件风险**：mpv 能否在真实播放控制下稳定持有数十秒语音前瞻。
> 范围：**stock mpv CLI + JSON IPC + ao=null + lavfi 时序模型**。不是产品集成；没有把自写滤镜/AO 编译进 mpv，没有接 GPU 引擎、AES67/PTP 或真实声卡。探针与原始证据：[tools/MpvLookaheadSpike](../tools/MpvLookaheadSpike/README.md)。

## 1. 裁决

**设计自己列的 Phase 2 门槛没有通过；但本轮找到了一条可继续验证的集成契约，而不是判方案死刑。**

本轮在 Windows x64、mpv `v0.42.0-38-gbcde6b93c` 上执行了 14 个可重复场景（约 143 秒）：**9 PASS、3 FAIL、2 INFO**。

三个关键结论：

1. **不能把 mpv 自己的大 AO 缓冲当成几十秒 lookahead ring。** 平时暂停、seek、自然 EOF 都正常，但一旦音频链先到达 EOF、而 AO 队列还有已缓冲 PCM，暂停会走 `ao_drain → ao_reset`：实测 2 s 处的暂停请求 **10.298 s 后才确认**，主循环时间/视频帧冻结，随后队列被清空，恢复后 AO 不再重启。30 s AO 缓冲还把 16ch float32 的 mpv 私有内存从约 47.6 MiB 拉到 410.6 MiB。
2. **滤波器/节点不能简单把音频时间戳整体向后推 D。** 用 `adelay=6500` 建模后，mpv 把首帧音频当成“迟到 6.457 s”：日志反复报 `delaying audio start`，视频从 0 秒继续走而音频 6.454 s 才起播；自然 EOF 时 12 s 节目拖到 **18.43 s**。
3. **可行的时序契约是：上游节点先预填，再以原始节目时间戳吐出第一帧。** 用 `lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]` 建模“预填 D 后丢掉启动静音、保持原 PTS”的节点，stock mpv 的起播（0.021 s 开始音频，属性对齐）、自然 EOF（12.02 s）、seek 后重预填（ack 0.1 ms，10.02 s 结束）和暂停/恢复（0.2/0.3 ms）都通过。**但这只是廉价的同步滤镜时序模型，不是 GPU 前瞻节点。**

因此下一步不是直接接 AES67，也不是直接否定上游 lookahead，而是：**把真实的异步 GPU 节点按上述契约做进自编 mpv，并补测真实预填耗时、背压、generation 丢弃和内容正确性。**

## 2. 测试方法

- 设备/环境：Windows x64 本机；mpv CLI `v0.42.0-38-gbcde6b93c`（2026-11-11，shinchiro mpv-winbuild-cmake）；.NET 10 探针。
- 夹具：`mimo16_12s.mkv`（12 s）与 `mimo16_75s.mkv`（75 s），H.264 320×180@30 + **16 声道 48 kHz PCM**（S16LE 源，mpv 输出 float32）。
- 公共参数：`--vo=null --ao=null --ao-null-outburst=1024 --ao-null-latency=0 --ao-null-untimed=no --ao-null-format=float --audio-channels=16 --audio-samplerate=48000 --audio-format=float --video-sync=audio --no-config --load-scripts=no`。
- IPC：探针启动 mpv，经命名管道发送 JSON IPC；每约 0.2 s 读 `time-pos`、`audio-pts`、`pause`、`eof-reached`、`avsync`、`estimated-frame-number`、进程内存等；控制命令异步发送，记录请求/确认的墙钟与往返毫秒。主循环一旦阻塞，属性查询本身会超时，这本身也是证据。
- `--buffer=30000` 表示 `ao-null-buffer=30` 秒；`--af` 是 mpv 自带滤镜链。没有对 PCM 内容做回放比对，`ao=null` 不提供音频内容。
- 对照：`ao-null-buffer=30` 在本机日志显示 `device buffer: 1439744 samples`、`using soft-buffer of 1439744 samples`（各约 29.995 s），因此它模拟的是“把 30 s 队列放进 mpv AO”，不是“上游 lookahead + 小 AO 队列”。

## 3. 可重复场景结果

完整数字见 [results/summary.csv](../tools/MpvLookaheadSpike/results/summary.csv)，原始逐样本/事件/日志在同目录。

| 场景 | 结果 | 关键实测 |
|---|---|---|
| `eof_drain_buf30`：12 s + 30 s AO 缓冲，无暂停 | PASS | 自然退出，墙钟 12.23 s，共 357 帧；缓冲能在 EOF 排空 |
| `pause_pre_eof_buf30`：75 s + 30 s 缓冲，2 s 暂停 2 s | PASS | 暂停确认 7.1 ms、恢复 0.3 ms；此时解码未到 EOF |
| `pause_after_audio_eof_buf30`：12 s + 30 s 缓冲，2 s 暂停 2 s | **FAIL** | 暂停确认 **10297.5 ms**；`audio EOF reached` 在 0.05 s，`drain timeout` 在 12.29 s；`time-pos`/帧停在约 1.97 s/59 帧；最终 24.23 s 退出 |
| `seek_buf30`：12 s + 30 s 缓冲，2 s seek 到 4 s | PASS | seek 确认 4.1 ms；从 4 s 重锚，8 s 后自然结束，墙钟 10.21 s |
| `rapid_seek_buf30`：2.00/2.15/2.30 s 连续 seek 到 4/10/8 s | PASS | 3 次确认最大 0.5 ms；最后一次目标 8 s 生效，终态 11.90 s，6.43 s 退出 |
| `seek_while_paused_buf30`：75 s + 30 s 缓冲，暂停中 seek 20 s | PASS | 暂停确认 0.3 ms、seek 0.1 ms；恢复后到 21.83 s；队列未导致阻塞 |
| `adelay_startup_6500ms`：12 s，`af=adelay=6500:all=1` | **FAIL** | `delaying audio start 6.457333`；音频 6.454 s 才起播，视频时间已从 0 走到 6.45 s；`audio_pts=0` 期间播放了 204 帧 |
| `adelay_natural_eof_6500ms`：同上跑完整 EOF | **FAIL** | 12 s 节目自然退出墙钟 **18.43 s**，多出约 6.43 s；`audio EOF reached` 在 18.14 s |
| `prefill_startup_6500ms`：预填后还原 PTS 的 lavfi 模型 | PASS | 无 `delaying audio start`；音频 0.021 s 开始；`audio_pts/time-pos` 对齐，6.8 s 内 204 帧 |
| `prefill_eof_6500ms`：同上自然 EOF | PASS | 墙钟 12.02 s，无额外 6.5 s 尾；属性对齐 |
| `prefill_seek_6500ms`：同上，2 s seek 到 4 s | PASS | seek 确认 0.1 ms；重新预填，10.02 s 自然结束；属性对齐 |
| `prefill_pause_6500ms`：同上，2 s 暂停 2 s | PASS | 暂停确认 0.2 ms、恢复 0.3 ms；14.02 s 自然结束 |
| `memory_buf200_default`：75 s，默认 0.2 s 缓冲 | INFO | 采样峰值 WorkingSet 66.4 MiB，Private 47.6 MiB |
| `memory_buf30`：75 s，30 s AO 缓冲 | INFO | 采样峰值 WorkingSet **265.1 MiB**，Private **410.6 MiB**（约 +198.7 / +363.0 MiB） |

内存行只改变缓冲参数，夹具、时长、输出、进程相同；它说明 stock mpv 的大 AO 缓冲开销远大于一条 30 s PCM 本身（16×48000×4×30 = 92.16 MB = 87.9 MiB）。其中包含 AO soft buffer、driver accounting 与相关队列，不能直接当作“每条 ring 的字节数”。

## 4. 发现 1：大 AO 队列在音频 EOF 后暂停会阻塞、清空队列

现象（12 s 夹具、30 s AO 缓冲）：

- 0.064 s 日志 `audio EOF reached`：整个节目已经进入 mpv 输出链/AO 队列，尽管 `time-pos` 还在 0 附近。
- 2.0 s 发送暂停：直到 **12.295 s** 才出现 `drain timeout → Set property: pause=true`，命令往返 **10.298 s**。这 10 秒里主循环不再推进 `time-pos`（停在约 1.97 s）与视频帧（59）。
- 14.30 s 恢复后只有视频从 1.97 s 继续走到结尾；日志没有新的 `starting AO`，队列没有重播。12 s 节目总共占墙钟 **24.23 s**（10.3 s 冻结 + 2 s 暂停 + 正常播放/开销）。

根因（mpv 0.42 源码，本地平铺源码版本 `0.42.0-UNKNOWN`，与测试 build 同一 0.42 系列）：

- `player/playloop.c:165-177`：`set_pause_state()` 检测到 `audio_status == STATUS_EOF` 时，把 `eof=true` 传给 `ao_set_paused()`。
- `audio/out/buffer.c:393-396`：
  `// If we are going to pause on eof and ao is still playing, be sure to drain the ao first for gapless.` 然后直接 `ao_drain(ao)`；这一段在 UI 暂停属性生效**之前**同步执行。
- `audio/out/buffer.c:475-506`：`ao_drain()` 等 `delay + ~250 ms`；超时写 `drain timeout` 跳出，随后第 506 行**无条件 `ao_reset(ao)`**，清空队列并停止 AO。
- 暂停之后 cplayer 已是 EOF 状态，没有新输入把 AO 重新启动；恢复只恢复视频时钟，机会上剩余音频已丢。

触发条件与影响：

- 不是“所有暂停都坏”：75 s 夹具在 2 s 时尚未 EOF，暂停/恢复 7.1/0.3 ms 正常。
- 是“**音频链已到 EOF 且 AO 仍在播放/队列未空**”时坏。短文件/整轨音乐可被 lookahead 缓冲全部装下；长片则在结尾最后几十秒进入该窗口。
- **适用范围要说准**：本失败是在 `ao=null`（push AO，带 driver `write`，且 mpv AO soft/device buffer 存了整段 30 s/12 s 数据）上直接测到的。它不是对设计中 pull 模式 `ao_aes67` 的直接判决：pull AO 的 `ao_read_data` 在欠载时会把 `p->playing` 置 false，且若 ready ring 真在上游、EOF 只在 ring 排空后交给 AO，触发窗口会不同。是否仍会走进 10 s 阻塞必须用真实 pull AO/节点测。这里能确定的结论是：**不能用 stock mpv 自己的大 AO 缓冲充当 30–60 s ready ring**。

## 5. 发现 2：天真 lookahead 滤波器会改变 A/V 与 EOF 时间线

`--af=adelay=6500:all=1` 把节目整体沿时间轴推后 6.5 s（相当于把 625001-tap 对称 FIR 的中心 D=312500 样本当成因果延迟来交时间戳）。stock mpv 没有通用“音频滤镜延迟 D，应从节目时间戳扣除”的补偿：

- 0.025 s 日志 `delaying audio start 6.457333 vs. 0.000000`，以后每秒重复；视频照常从 0 s 前进，`estimated-frame-number` 到 204。
- 6.454 s 才 `starting audio playback`；自然 EOF 从 12 s 延到 18.43 s。
- seek 到 4 s 后再起播也重新触发 6.5 s 启动延迟；播放尾音延续在视频 EOF 之后。

源码对应 `player/audio.c:851-882`（`audio_start_ao`：首个音频时间戳晚于 video clock 就循环“delaying audio start”），以及 `audio.c:653-665`（`written/playing_audio_pts = pts - ao_get_delay`）。这套账本只接受真实的设备/队列延迟；它不会知道某个滤镜把 PTS 往后挪了，更不会把视频时钟回拨。

设计文本“预读抵消 FIR 稳态延迟后，`out_time_ns` 不再重复加 D”只覆盖了 AO 的记账，**没有覆盖 mpv / 上游滤波器把 D 吃掉或当成迟到音频的路径**。

## 6. 发现 3：预填后还原 PTS 的时序契约可以通过 stock mpv

为了区分“所有音频 lookahead 都不可行”和“只是时间戳契约不对”，增加了一个纯时序模型：

`--af=lavfi=[adelay=6500:all=1,atrim=start=6.5,asetpts=PTS-6.5/TB]`

- `adelay=6500` 先让前 6.5 s 输出静音；`atrim=start=6.5` 丢掉这段启动静音；`asetpts=PTS-6.5/TB` 把剩下节目的 PTS 还原到原时间线。
- 对 mpv 来说，第一个实际输出帧是节目 t=0、PTS=0；首帧到达前滤波器必须已消费 6.5 s 预填输入。这模拟“**先预填 D，再按原节目时间戳吐帧**”的 lookahead 节点，而不是把节目 PTS 整体平移。
- 实测 stock mpv 接受该契约：起播无 `delaying audio start`，首音频 0.021 s 开始，`audio_pts` 与 `time-pos` 对齐；自然 EOF 12.02 s；2 s 时 seek 到 4 s 会重新预填并在 10.02 s 结束；暂停/恢复 0.2/0.3 ms。

**这个模型证明的是时间线形状可以被 mpv 接受，不是 GPU 节点已可用。** 它没有卷积、没有零相位 pre/post-ringing、没有真实 6.5 s 计算墙钟延迟、没有异步 GPU、背压、generation 作废或内容一致性；`ao=null` 也无法检查 PCM 是否真的正确。

## 7. 对设计和实施顺序的修订建议

1. **把“ready ring 在哪”定为架构约束**：ready ring 必须是上游 lookahead 节点/自有控制器里的有界队列，不能依赖 stock mpv 的 AO device/soft buffer。AO 侧只保留小块 PTP 提交队列；不要用 `--ao-null-buffer=30` 或同等的 AO 大软缓冲做产品实现。
2. **时序契约写成明确接口**：节点在就绪前不输出首帧；首个输出帧携带原始节目 PTS（起播为 0，seek 为目标位置）；seek/flush 后丢弃旧代次并重新预填到目标水位；EOF 要明确是“丢弃 D 预读/尾部，按原节目长度结束”还是“输出完整零相位尾响应，时长 +D”。本轮验证的是前者；完整尾部需要另行决定产品语义并测试。
3. **上线前必须验证真实异步节点**：先把本轮 `MpvLookaheadSpike` 的 soak 场景接进自编 mpv 的真实滤镜/AO seam；至少注入 6.5 s 真实预填耗时、GPU worker 反压、pause/seek/EOF 发生在预填结束前后、连续 seek 旧 generation 回写。验收除了时间线，还要按样本号比对 PCM（含尾部与静音规则），并测真实 `out_time_ns`/AES67 重锚。
4. **不要用 stock mpv 的 AO 软/设备缓冲承载 ready ring；若走 push AO 或让 EOF 提前到 cplayer，必须改 mpv core**：`set_pause_state`/`ao_set_paused` 不能对用户暂停同步 `ao_drain` 整个前瞻队列；`audio_status == STATUS_EOF` 不能在队列还满时触发丢队列。拉模式 `ao_aes67` 若有上游 ready ring，需专门验证 `audio_status == STATUS_EOF` 时 `p->playing` 已为 false 或 `ao_drain` 为空，否则同样可能被阻塞。另需单独处理 16ch/30–60 s 的内存预算：本机 stock AO 30 s 缓冲实测新增约 363 MiB 私有内存，远高于一条 30 s PCM 的 87.9 MiB。
5. **保持 Phase 1 内核与 Phase 2 解耦**：本轮不改变 Vulkan 内核数值/吞吐结论，也不改变“先通过 mpv seam 再做 AES67/PTP”的门槛。Phase 2 现在只是从“未知”变为“找到契约 + 找到两个具体 mpv 陷阱”，尚未通过。

## 8. 仍未验证

- 没有修改/编译自编 libmpv，也没有修改运行时 MiruPlay 的 AES67 路径（仓库当前没有 `ao_aes67` 源码）。
- 没有真实 GPU 异步任务接进 mpv；没有测试 GPU 任务比播放快/慢、预填未完成时暂停/seek、任务返回时旧 generation 已在 ASIO/AO 队列外被丢弃。
- 没有真实声卡/loopback，因此 A/V 对齐来自 mpv 属性与日志；未用音频内容验证待相位 FIR、PCM 顺序、声道映射。
- 未测试视频硬件解码/渲染并发、GPU 设备丢失、驱动差异、跨厂商、WASAPI 独占/共享、ASIO、AES67/PTP 或网络抖动。

## 9. 复现与证据

- 工具说明：[tools/MpvLookaheadSpike/README.md](../tools/MpvLookaheadSpike/README.md)
- 全部结果摘要：[results/summary.csv](../tools/MpvLookaheadSpike/results/summary.csv) / [summary.json](../tools/MpvLookaheadSpike/results/summary.json)
- 核心证据：
  - 暂停阻塞：[pause_after_audio_eof_buf30.events.csv](../tools/MpvLookaheadSpike/results/pause_after_audio_eof_buf30.events.csv)、[samples.csv](../tools/MpvLookaheadSpike/results/pause_after_audio_eof_buf30.samples.csv)、[mpv.log](../tools/MpvLookaheadSpike/results/pause_after_audio_eof_buf30.mpv.log)
  - 正常早段暂停对照：[pause_pre_eof_buf30.events.csv](../tools/MpvLookaheadSpike/results/pause_pre_eof_buf30.events.csv)、[mpv.log](../tools/MpvLookaheadSpike/results/pause_pre_eof_buf30.mpv.log)
  - 天真 lookahead 时间线：[adelay_startup_6500ms.mpv.log](../tools/MpvLookaheadSpike/results/adelay_startup_6500ms.mpv.log)、[adelay_natural_eof_6500ms.mpv.log](../tools/MpvLookaheadSpike/results/adelay_natural_eof_6500ms.mpv.log)
  - 预填契约对照：[prefill_seek_6500ms.events.csv](../tools/MpvLookaheadSpike/results/prefill_seek_6500ms.events.csv)、[prefill_seek_6500ms.mpv.log](../tools/MpvLookaheadSpike/results/prefill_seek_6500ms.mpv.log)
- 代码：[Program.cs](../tools/MpvLookaheadSpike/Program.cs)、[ScenarioRunner.cs](../tools/MpvLookaheadSpike/ScenarioRunner.cs)、[MpvIpcSession.cs](../tools/MpvLookaheadSpike/MpvIpcSession.cs)、[make-fixtures.ps1](../tools/MpvLookaheadSpike/make-fixtures.ps1)
- 测试夹具为运行时生成（约 137 MB），未入库；生成脚本在工具目录。
