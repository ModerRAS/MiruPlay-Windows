# AES67 GPU MIMO FIR：真实流式 Vulkan + mpv 节点实测

> 2026-12-21。对应设计：AES67-GPU-MIMO-FIR-DESIGN.md v0.1（设计原件未随本实验分支导入）。前序：[设计复核](aes67-gpu-mimo-design-review.md)、[stock mpv 探针](aes67-mpv-lookahead-spike.md)、[CPU 模拟 GPU 的原生节点](aes67-mpv-native-lookahead-spike.md)。
>
> 范围：用**真实 Vulkan 计算**跑基线 **16×16、625001 taps/路径、总 160,000,256 taps** 的流式 FIR，替换原生 mpv lookahead 节点的 sleep 模拟 worker；在自编 mpv 中接入 **合并分支里的 `ao_aes67` pull AO + `aes67_tx_ffi.dll`** 做联调。GPU worker 仍是独立 .NET 进程（经命名管道连接），不是最终产品内嵌实现。
>
> **暂存状态（2026-12-21）**：本分支只归档已完成的固定 16×16 研究原型，暂缓产品化，不进入产品构建。尚未实现一般 `输出×输入` 矩形 MIMO、系数文件导入、输入/输出路由，也未通过真实 WASAPI/ASIO 输出实测（WASAPI 会把 stock mpv 的 16ch 请求协商成 stereo，当前节点会启动失败）。后续先推进 Omniphony 的 Dolby Atmos / DTS:X 解码集成，再回来做 FIR。

## 0. 结论

- **全规模真实 Vulkan 流式节点已跑通**：AMD Radeon 780M，P=32768、Q=4、L=625001（K=20、D=312500=6.5104 s），H 半谱 **1280 MiB**、总设备分配 **1490 MiB**；worker 初始化 2.7–3.0 s。
- 真实 45 s 节目 + **1920×1080/30fps H.264 软解共 1343 帧**：mpv 音频 0.564 s 起播，45.527 s 自然 EOF；节点输出 **2,160,000 样本/声道**（241 个 200 ms 帧）；25 个 GPU 批次，GPU 中位 92.4 ms/批、最大 98.6 ms，完整批次（含管道/回拷）中位 185.5 ms、最大 245.1 ms。全程无断流。
- **30 s 前瞻队列真的填满**：2.53–3.20 s 达到 produced 30.72 s、ready 27.7–28.3 s、1 个 in-flight；之后持续补批直到 EOF。
- **暂停/恢复、近 EOF 暂停、EOF、关键帧 seek+旧代次作废、非关键帧 seek**全部实测；关键帧 seek 命令 8.9 ms，旧代次在途 GPU 结果被识别丢弃，新代次 3 ms 清空 FDL 历史后恢复。
- **普通往返 seek 已补测**：播放中 `0→25→0→25 s` 三次关键帧对齐跳转，以及暂停中 seek 到 25 s 后恢复。三次跳转各自递增 generation、丢弃旧结果，输出 PTS 回到目标（25.003/0.000/25.003 s），从请求到重新出第一帧新音频约 **0.60–0.65 s**；暂停期间只预热/排队、不出声，resume ack 后约 **25 ms** 观测到从 25 s 继续。仍**未测**快速连续拖动/扎堆 seek 和真实 `ao_aes67` 的 seek flush。
- **PCM 内容过数值校验**：identity 全长 576000×16 样本与 FFmpeg 解码源 PCM 的最大误差 **4.47e-8**；dense 输出在 5 个全时间线位置×16 通道与独立 NumPy float64 直接卷积一致，最大误差 **3.06e-8**。
- **已基于合并的 AES67 pulled AO 测试**：把分支 `feat/aes67-output`（`4adc308`）的 `ao_aes67.c` 加入同一自编 mpv，接上 `aes67_tx_ffi.dll`，在 192.168.63.94 上 **PTP 锁定成功**并启动 7.1→8ch 发送；12 s 全规模 dense FIR 正常播完。未接接收端抓包/解码，因此只证明 AO 启动、PTP 锁定、pull 提交和 EOF 生命周期。
- **两个产品化硬问题**：合并的 `ao_aes67` 目前最多 **8ch**，而 FIR 基线是 **16 输入/16 输出**（本次用 8ch→零填充到16ch、取前8输出的适配验证）；从首样本到首个零相位输出需要 **13P=8.875 s 输入**（D=6.51 s + Q 批/预热），缓存文件解码快掩盖了等待，真实实时源需要部分批启动。

## 1. 接法与规模

```text
真实 H.264 解码 + 16ch PCM (mpv)
   └─ mp_output_chain（现有 DSP/格式转换，输出 float PCM）
        └─ af_lookahead_vk_spike（新增 mp_filter，位于 AO 之前）
             ├─ 20–30 s 有界原始输入环 + 200 ms 输出切片
             ├─ generation：reset() 递增，pending/ready 清空，在途旧结果丢弃
             └─ 命名管道（本机）↔ Aes67GpuStreamWorker.exe（.NET 10）
                    └─ 真实 GpuFirEngine：H 1280MiB + X 128MiB + 工作/暂存 82MiB
   └─ ao_aes67（合并分支，pull AO，每块 480 帧 ao_read_data）或 ao=null（0.2 s）
```

**为什么是独立进程**：现有全规模 Vulkan 引擎在 C#/Vortice 中，先以子进程驱动真实 GPU 计算和命名管道闭环，验证流式节点契约与性能；生产版应把同等内核嵌入 mpv 进程或共享内存，省掉每批 10 MiB 上传窗口和 6 MiB 输出的管道拷贝。GPU worker 日志位于 `tools/MpvLookaheadSpike/results-vk/*.worker.err.log`，节点/管道/计时在 `*.stderr.log`，mpv 解码/音频日志在 `*.mpv.log`。

### 1.1 参数与分块

| 项 | 值 |
|---|---:|
| 矩阵/抽头 | 16×16，L=625001（K=ceil(L/P)=20 个 32768 分区），总 **160,000,256 taps** |
| P / Q | 32768 / 4（每次批次含 Q−1=3 个可交付块，重叠 1 块作为下一批 FDL 重叠） |
| D | (L−1)/2 = **312500 样本 = 6.510417 s**；Dq=9、Dr=17588 |
| 每批输出 | 3P=98304 样本 = **2.048 s**；AO 侧切成 200 ms（9600 样本）帧 |
| 每批输入窗口 | (Q+1)P=163840 样本 = 3.413 s，FDL 历史在 worker 的 X 槽中保持 |
| 首批输出 | 先预热 m0=0,3,6 三批（丢弃输出）；m0=9 批产出 z[0..3P)，需要原始输入到 **13P=425984 样本=8.875 s** |
| 引擎分配 | H **1280 MiB**、X **128 MiB**、总计 **1490 MiB**（含 Pcm in/out、Work、Taps staging） |
| Worker 初始化 | dense 2680–3068 ms（含在 GPU 上由 staging taps 生成 1.28 GiB H 频谱）；identity 约 2735–3190 ms |
| 节点原始环 | H=30 s 时 128 MiB（16ch）；8ch AES67 时 64 MiB |
| 节点切片 | `MPV_LOOKAHEAD_OUT_MS=200` → 9600 样本（与 0.2 s AO soft buffer 匹配） |

### 1.2 流式分块正确性

均匀分区 FDL 的因果输出 y 在 GPU 中保持；零相位输出 z[n]=y[n+D]。程序块 j 需要因果块 j+Dq 和 j+Dq+1，因此每批 m0=k(Q−1) 输出程序块 j∈[m0−Dq, m0−Dq+Q−1)。第一批起实际输出的是 k=3（m0=9），给出 j=0,1,2；之后 m0=12→j=3,4,5，依此类推。最后一批按 EOF 已知总样本裁剪，节点只在全部 N 样本交付后发 EOF。

## 2. 最终实测矩阵

最终场景的 `ao=null` 均显式使用 **`--buffer 200` → soft buffer 9600 samples（0.2 s）**，避免 stock AO 30 s 大队列的已知问题；探针默认 buffer 是 30000，先前一轮忘记传 `--buffer 200` 曾复现 AO 自身暂停阻塞，相关无效结果已删除，不计入下面数据。WAV 捕获场景用 `--ao=pcm --untimed=yes`，只用于样本内容，不用于计时。

| 场景（结果前缀） | 结果 | 关键证据 |
|---|---|---|
| `full12_h30_identity` | **PASS** 全长样本等值 | 12 s 节目；WAV 16ch/48k/float32 **36,864,000 B payload**，576000×16 样本。与 FFmpeg 解码源 PCM 比较：maxAbs **4.47e-8**、RMS **1.30e-8**、相对源 RMS **−124.58 dB**，首尾边界一致。节点 9 个 GPU 批，64 个输出帧，EOF 1.287 s（untimed）。 |
| `dense12_h30_capture` | **PASS** dense 输出校正 | 576000×16 全部有限；peak **0.05037**、RMS **0.015861**、每声道 RMS 0.00719–0.02419。独立 NumPy float64 对 n=0,1,65537,300000,575999 的 16ch 直接卷积：maxAbs **3.06e-8**、RMS 1.07e-8（见 §3）。 |
| `dense12_h30_near_eof_pause` | **PASS** 近 EOF 暂停+自然 EOF | pause@10 s：ack **5.3 ms**；resume：ack **0.4 ms**；mpv 0.480 s 起音、14.414 s EOF → 共14.42 s（12 s 内容+2 s 暂停+0.42 s 启动）。节点 9 批/64 帧/576000 样本；GPU 中位 83.1 ms、最大 88.4 ms。 |
| `dense45_1080_h30_full` | **PASS** 45 s 全程/真实1080p | mpv 音频 0.564 s 起播、45.527 s 自然 EOF；真实 1920×1080/30 H.264 **软件解码**，estimated_frame_number 最大 **1343**；节点 25 GPU 批（3 预热+22 输出）、241 帧、**2,160,000 样本**。GPU 中位 92.43 ms、最大 98.55 ms；总批次中位 185.51 ms、最大 245.07 ms。HORIZON：节点 wall 3.197 s 时 produced 30.720 s、ready 27.672 s、pending 1。mpv WS 最大 **441.3 MiB**、Private 429.2 MiB；worker Private **1662.7 MiB**（另占 GPU 1490 MiB）；worker 工作集仅152 MiB（显存不计入 Windows 工作集）。 |
| `dense45_1080_h30_pause` | **PASS** 1080p 播放中暂停 | 7.0 s 请求：ack **4.4 ms**；time-pos 冻结在 3.467 s 2.50 s；resume ack **0.3 ms** 后继续。HORIZON wall 2.529 s：produced 30.720 s、ready 28.272 s。mpv WS 最大 438.5 MiB、worker Private 1663.1 MiB。 |
| `dense45_1080_h30_seek` | **PASS** 关键帧 seek/旧代次作废 | 5.003 s 从约1.4 s seek 到25 s：ack **8.9 ms**；`RESET gen=1 pending_dropped=1 ready_dropped=9`；在途旧代次结果打印 `STALE_DISCARD job_gen=0 current_gen=1 job=13 k=12 out=98304`；`WORKER_RESET gen=1 clear_ms=3`；新代次重新预热并输出；probe 在5.267 s 已采样到 time-pos=25（seek 请求后约0.26 s），之后继续 25.17→25.93。 |
| `dense45_1080_h30_seek30` | **PASS（但暴露 PRE-ROLL 代价）** | 4.028 s seek 到30 s（文件关键帧在25 s）：ack 8.3 ms；reset 丢 pending1/ready4，旧在途 job=8 被丢弃，worker clear 3 ms。新代次首个输出 PTS=25.003 s（不是30 s）；mpv 显示目标30后，音频时钟到约5.05 s 才恢复（请求后 **~1.02 s**），相对于对齐关键帧的 seek 多约0.5–0.7 s，并先算了5 s旧位置。 |
| `aes67_7p1_dense12` | **PASS（仅发送端/PTP/生命周期）** | 接合并 `ao_aes67` + `aes67_tx_ffi.dll`，`--ao=aes67 --audio-channels=7.1`（8ch，节点/worker 8ch 适配）。0.015 s 起等待PTP，3.991 s AO soft buffer 9600 样本，4.345 s `AES67 transmitter started (PTP locked, 8 ch, 48 kHz, 1000 us ptime, PT 97)`，16.297 s EOF完成。节点 9 GPU批、64帧、576000样本；GPU中位78.6 ms、最大81.5 ms；worker Private 1656 MiB。 |

> 内存口径：引擎报告的是 Vulkan 设备分配 1490 MiB（H 1280 + X 128 + Work/Pcm/Taps 82）；不能把 Windows WorkingSet/Private 当作显存。整机还含 .NET worker 私有 ~1.66 GiB、mpv 系统/视频/原始环峰值 ~0.44 GiB、1080p 源文件读缓冲等，实际总占用约 2.2 GiB 级别，而非仅 1.3 GiB 显存。

## 3. 数值与内容验证的独立性

1. **identity 全链路（数据搬运/切片/零相位映射）**：worker 的 H 对角路径在 k=D 处为1，其余零；按定义零相位输出应等于输入 x[n]。实际 Vulkan 仍做完整 160M-tap 容量的 H 分配、全部 FFT/频域矩阵批处理与 host 切片。输出 WAV 与 FFmpeg 解出的源 16ch float32 **逐样本比对 9,216,000 个值**（576000 帧×16ch），包括第0帧、尾部、seek/EOF 边界，全部一致到 float32 FFT 舍入误差。
2. **dense 独立 oracle**：`native/verify_dense_samples.py` 不调用 Vulkan 或 C# 代码，按 `TapGenerators.DenseUnit` 的整数哈希在 NumPy float64 重建 256×625001 个系数并直接对 WAV 的5个位置×16输出求和。最大误差 3.06e-8；说明流式批边界（m0=9 首次输出、m0=12/… 后续块、末批 n=575999）没有错位。

## 4. 实现中踩到/修掉的坑（真实发现）

1. **每 30 s 才补批的早退会饿死队列**：节点在吐出一个结果帧后直接 `return`，会跳过本轮的 schedule；初始 30 s ready 队列在短测试足够，但 45 s 全程播到后 15 s 就没新批。修复为吐出切片后继续走 `after_delivery` 调度，并保留 IO 线程完成唤醒。最终 `dense45_1080_h30_full` 连续 22 个输出批验证无饥饿。
2. **自唤醒忙等把 mpv 核心线程拖慢到 1/6 实时**：ready 队列非空时在 process 末尾 `mp_filter_wakeup(f)` 会让滤波器 runner 在 AO 尚未要数据时自旋，样例最初出现 45 s 节目只走到17 s、IPC 3 s 才响应一次。改为只在 GPU I/O 线程实际收到结果时唤醒；修复后 45 s 播放 45.5 s 结束、IPC/暂停/seek 正常（见最终结果）。
3. **输出必须按 AO 节奏切片**：原生节点把整批 98304 样本（2.048 s）当一帧交给下游，和 0.2 s AO 节奏不匹配；改为默认 200 ms（9600样本）切片后 `ao=pcm`/时序都稳定。生产 AO 直接按 480 帧拉取更小。
4. **实时源启动等待是 8.875 s 输入，不是 6.51 s**：Q=4 整批让 z[0] 与 z[2P) 同批，必须等 m0=9 批所需输入块到 13P；而且 worker 还要 3 个预热批。文件解码/读盘远快于实时，因此本次首音只等 0.46–0.56 s；若真实源按实时供应，必须拆首/末批或先用小 Q 启动，否则用户会等满约 8.9 s 输入（比 D 多2.36 s）。
5. **非关键帧 seek 的 pre-roll 仍在**：25 s→30 s seek 的真实全规模例子中，节点先对25.003 s起的5 s做完整 FIR（约多1 s墙钟；实时源还会多耗5 s输入），装饰了不值得的工作。需要给节点传 seek target/epoch，reset 后跳过 pts 明显早于目标的输入，或等上游精确 seek。
6. **合并 AO 的 8ch 上限与 FIR 16ch 基线不一致**：`ao_aes67` 只到7.1（8ch）。本次为集成验证让 worker 支持 `--channels 8`：输入8ch零填充到16ch引擎、输出取前8ch；GPU H仍占1280 MiB/做满16×16。产品要么把 AO/FFI 扩到16ch（aes67-tx 支持多 flow/16ch），要么明确产品降级为16×8矩阵；否则接口对不上。
7. **进程外 worker 的拷贝成本**：每个2.048 s音频批，节点经命名管道发10 MiB输入窗口、worker回6 MiB结果并做 pinned copy，worker测得 GPU中位92 ms而整批交付中位185 ms，约一半时间花在非GPU路径；仍>10×实时，但产品内嵌/共享内存/更大Q能显著降低CPU开销与内存峰值。
8. **探针默认 buffer 是30 s**：`probe` 的 `--buffer` 默认30000 ms，忘记显式传 `--buffer 200` 会让测试变成 stock AO 30 s 大队列，从而出现近 EOF 暂停阻塞（不是新节点问题）。最终脚本已固定传200并断言 soft-buffer 9600 samples。这再次说明不能把大缓存塞进 AO。

## 5. AES67 pull AO 集成结果与边界

在 `feat/aes67-output`（最新提交 `4adc308 build(aes67): use published aes67-tx crate`）的 `native/mpv/ao_aes67.c` 和 FFI 基础上，将 AO 注册进我们的自编 mpv（`native/apply_ao_aes67.py`），把 `aes67_tx_ffi.dll` 放在 mpv.exe 同目录。实测：

- `--ao=aes67 --audio-channels=7.1` 成功枚举并协商 48 kHz float 8ch；`waiting up to 9000 ms for PTP lock on 192.168.63.94 ... 239.69.67.1:5068 (L24, 8 ch)` 后于 mpv 时间3.991 s 完成 SDP/SAP 初始化，4.345 s 输出 **`AES67 transmitter started (PTP locked, 8 ch, 48 kHz, 1000 us ptime, PT 97)`**；
- 完整 12 s dense 全规模 FIR 流经 `ao_aes67` 的 pull 路径到 EOF（16.297 s），节点侧无断流/无丢批输出（9 GPU批、64个200ms帧、576000样本），SDP 显示 channel labels `L,R,C,LFE,Ls,Rs,Lrs,Rrs`、PTP clock-domain 0、PTP 锁定成功；
- **没有运行/连接 OpenAES67 接收端或抓包核对 RTP**，所以不能据此声称收到了正确16ch/8ch音频或测量接收端延迟；16ch FIR 与 AO 的8ch限制仍需后续改造。本报告把 AES67 部分作为“合并 AO 接入与发送启动验证”，核心仍是 FIR。

### 5.1 普通往返 seek 与暂停中 seek（补充实测）

复现：`tools/MpvLookaheadSpike/run-vulkan-seek-tests.ps1`；原始证据位于 `tools/MpvLookaheadSpike/results-vk-seek/`（最终两组 `seek_roundtrip_play_0_25_0_25`、`seek_paused_to25_resume`）。仍为固定 48 kHz/16ch float、45 s dense 1080p H.264、`ao=null` 200 ms、`--buffer 200`、H=30 s；目标 25/0 s 关键帧对齐，结论不替代任意非关键帧精确 seek。

**播放中往返：** 启动后先播放 0 s 节目，然后在以下时刻发出 seek：

| 播放墙钟请求 | 目标 | mpv ack | 节点 reset/丢弃 | 新代次第一片 PTS | 观察到第一个新时间线音频 | 请求→新音频 |
|---:|---:|---:|---|---:|---:|---:|
| 4.844 s | 25 s | 8.8 ms | gen0→1，pending 1、ready 7；旧 gen0 在途 GPU 结果 `STALE_DISCARD`；worker clear 3 ms | 25.003 s | 5.445 s，time_pos=25.133、audio_pts≈25.079 | 0.601 s |
| 8.218 s | 0 s | 0.3 ms | gen1→2，ready 9；worker clear 2 ms | 0.000 s | 8.849 s，time_pos=0.133、audio_pts≈0.123 | 0.630 s |
| 11.607 s | 25 s | 0.1 ms | gen2→3，ready 15；worker clear 3 ms | 25.003 s | 12.256 s，time_pos=25.167、audio_pts≈25.125 | 0.649 s |

三次请求后都要重新预热，到第一个新时间线 PCM 样本约需 **0.60–0.65 s**（10 Hz 采样；期间没有旧时间线音频）。随后 PTS 按新时间线前进；第三段从 25 s 持续到约 30.73 s，直到探针结束。旧代次没有在 reset 后继续输出。本组验证的是 mpv/节点的实时时钟、队列、重新预热和代次，**不是** seek 后 WAV 与源 PCM 的逐样本对照。

**暂停中 seek：** 4.809 s 暂停（ack 9.2 ms）；5.512 s 在暂停状态 seek 到 25 s（ack 9.3 ms），节点 gen0→1、pending 1、ready 12，旧在途 GPU 结果 `STALE_DISCARD`，worker clear 3 ms，并生成 FIRST_OUTPUT pts=25.003（wall 475 ms）；暂停期间 time_pos=25、无新 audio_pts。8.018 s resume（ack 0.4 ms），8.044 s 首个新样本到达 time_pos=25.067、audio_pts≈25.005，随后继续到 25.80 s。即暂停期间可以完成 seek/预热但不漏播，恢复后约 25 ms（采样点）即从新位置出声。

边界：快速连续多次 seek（前一次尚未解完又改目标）、逐帧拖动、非关键帧 seek 的精确起点、`ao_aes67`/RTP 旧包 flush 均未由本组验证；产品仍需 seek-target/epoch handshake。目录下 `_exploratory-concurrent-dispatch/` 是早期用并发 IPC 发出的抢跑试验，命令到达顺序不反映用户操作顺序，不作为结论依据。

## 6. 仍未验证 / 产品化前必须做

- 本 spike 的 worker 是**独立 C# .NET 进程**；不是最终的单进程 mpv 内嵌，无设备丢失恢复、跨厂商驱动、多实例、GPU显存压力/序列化验证。
- 视频并发是 **H.264 1080p30 软件解码 + vo=null**；不是硬件解码/D3D11VA、不是实际 GPU video engine/着色器争用，也没有4K/HDR/高码率或 Windows 桌面合成负载。
- 16ch full baseline timing 用 `ao=null`（0.2 s）。真正16ch `ao_aes67`（多 flow 或16ch单flow）未实现/未验证；AES67 只验证了PTP lock、sender start、8ch pull 生命周期，无接收端PCM/延迟/jitter比对、无 seek/pause下的网络行为。
- 实时源/变速/暂停时音频时钟、`out_time_ns` 记账未量；普通关键帧对齐往返 seek 已测（0.60–0.65 s 恢复），但快速连续拖动/突发 seek 合并、seek target handshake、16ch AES67 输出在 seek 后清空旧 RTP 包未验证；CPU回退、HDR/多声道布局、跨平台均未做。
- 数值对比是本次合成 dense测试系数与12 s节目；不替代真实房间/扬声器逆滤波系数或高动态/强抵消测试集。

## 7. 复现

环境：MSYS2 UCRT64 gcc16/meson/ninja + .NET10，AMD Radeon 780M Vulkan1.4.367，自编 mpv 0.42.0（最小 CLI，加实验节点与可选AO），worker/tool 均在当前 worktree 未提交。

```powershell
# 1) 构建真实 Vulkan worker 与探针
dotnet build -c Release tools/Aes67GpuStreamWorker/Aes67GpuStreamWorker.csproj
dotnet build -c Release tools/MpvLookaheadSpike/MpvLookaheadSpike.csproj

# 2) 构建带 lookahead 节点（可选：带合并 ao_aes67 与 FFI）
$src = 'R:\Temp\mpv-spike\mpv-src'; $build = 'R:\Temp\mpv-spike\build-custom'
.\tools\MpvLookaheadSpike\native\build-vulkan-mpv.ps1 -MpvSource $src -BuildDir $build `
  -Aes67Worktree 'C:\WorkSpace\CSharp\MiruPlay-Windows\.agents\worktrees\dsh-daae0ad1-f3cc'

# 3) 最终场景（脚本显式 --buffer 200；含可选 AES67 test）
.\tools\MpvLookaheadSpike\run-vulkan-scenarios.ps1

# 3b) 普通往返 seek（0→25→0→25）与暂停中 seek 到 25 s
.\tools\MpvLookaheadSpike\run-vulkan-seek-tests.ps1

# 4) 独立 dense oracle 与 identity 对比（source12.f32 由 capture 在本地生成，不入库）
python tools\MpvLookaheadSpike\native\verify_dense_samples.py
```

需求夹具：现有 `mimo16_12s.mkv`，及用 `ffmpeg -f lavfi -i testsrc2=size=1920x1080:rate=30 -i mimo16_45s.mkv -map 0:v -map 1:a -c:v libx264 -preset ultrafast -crf 30 -pix_fmt yuv420p -c:a copy -shortest mimo16_1080p_45s.mkv` 生成的1080p版本。文本日志、sample/event CSV 与脚本在 [tools/MpvLookaheadSpike/results-vk](../tools/MpvLookaheadSpike/results-vk)；WAV/f32 等大体积抓取不入库。

## 8. 交付文件

- 实测报告（本文）：[docs/aes67-gpu-vulkan-mpv-streaming-test.md](aes67-gpu-vulkan-mpv-streaming-test.md)
- 原生 Vulkan lookahead 节点 C 源：`tools/MpvLookaheadSpike/native/af_lookahead_vk_spike.c/.h`
- GPU 流式 worker：`tools/Aes67GpuStreamWorker/Program.cs`（调用 `Aes67MimoReference/GpuFirEngine.cs`）
- 构建/接线脚本：`native/apply_vk_spike.py`、`native/apply_ao_aes67.py`、`native/build-vulkan-mpv.ps1`、`run-vulkan-scenarios.ps1`、`run-vulkan-seek-tests.ps1`（结果：`results-vk-seek/`）
- 数值校验：`native/verify_dense_samples.py`，结果见 `results-vk/full12_h30_identity.*`、`dense12_h30_capture.*`
- AES67 AO 联调：`results-vk/aes67_7p1_dense12.*`
