# MpvLookaheadSpike

mpv 播放控制探针，用于验证 AES67 GPU MIMO FIR 设计中最优先的 **mpv 长前瞻生命周期风险**。包含两部分：

1. **stock mpv 探针**：通过 JSON IPC 驱动官方 Windows mpv CLI，测 stock AO 大缓冲、时间线模型和控制命令阻塞；
2. **custom mpv 原生节点 spike**：`native/` 是叠加到 mpv v0.42.0 源码上的实验性上游 lookahead 节点，真实跑异步 FIR、30 s 前瞻、seek/flush generation 作废和 PCM 捕获对照。

两者都**不是** MiruPlay 产品集成；产品代码、AO 和 AES67 未修改。**本分支是暂缓产品化的研究存档**：当前 Vulkan worker 只验证固定 16×16；一般矩形 MIMO、taps 文件导入、输入/输出路由和常规 WASAPI/ASIO 输出适配尚未实现。详见[流式实测报告](../../docs/aes67-gpu-vulkan-mpv-streaming-test.md)。stock mpv 部分通过 JSON IPC 驱动官方 Windows mpv CLI，用 `ao=null` 的大缓冲模拟前瞻队列，用 `adelay=6500`（6.5 s，与 625001 taps 零相位 FIR 的中心看前量 `D=312500` @48 kHz 对齐）模拟一个向音频时间线引入固定超前量的滤波器。

## 运行

要求：Windows x64、.NET 10 SDK、ffmpeg、ffprobe，以及与测试环境同类的 mpv CLI。
本报告实测 mpv：`v0.42.0-38-gbcde6b93c`（2026-11-11，shinchiro mpv-winbuild-cmake）。

```powershell
# 1. 生成 12 秒（可完整缓冲）和 75 秒（不会立即触达解码 EOF）两个 16ch/48k AV 夹具
.\tools\MpvLookaheadSpike\make-fixtures.ps1 -OutDir R:\Temp\mpv-spike\media

# 2. 构建
dotnet build tools\MpvLookaheadSpike\MpvLookaheadSpike.csproj -c Release

# 3. 运行完整场景（约 90 秒），结果写入 results/
$exe = "tools\MpvLookaheadSpike\bin\Release\net10.0\MpvLookaheadSpike.exe"
& $exe run --mpv "R:\Temp\mpv-spike\cli\mpv.exe" --fixtures "R:\Temp\mpv-spike\media" --out "tools\MpvLookaheadSpike\results"

# 只跑一个场景
& $exe run --mpv "R:\Temp\mpv-spike\cli\mpv.exe" --fixtures "R:\Temp\mpv-spike\media" --out "R:\Temp\spike-one" --scenario pause_after_audio_eof_buf30

# 单次原始探针（毫秒缓冲）
& $exe probe --mpv "R:\Temp\mpv-spike\cli\mpv.exe" --file "R:\Temp\mpv-spike\media\mimo16_12s.mkv" --out "R:\Temp\probe12" --buffer 30000 --duration 26 --pause-at 2 --pause-for 2
```

`probe --buffer` 单位是毫秒（传给 mpv 时换算为秒）；`--af` 可传任意 mpv 音频滤镜串。`run` 使用 `results/<scenario>.{samples.csv,events.csv,mpv.log}` 保存原始证据，并汇总 `results/summary.csv`、`summary.json`。

## 场景与用途

| 场景 | 输入 | 目的 |
|---|---|---|
| `eof_drain_buf30` | 12 s + 30 s AO 缓冲 | 自然 EOF 是否等缓冲排空 |
| `pause_pre_eof_buf30` | 75 s + 30 s AO 缓冲，2 s 时暂停 | 解码 EOF 之前的正常暂停/恢复 |
| `pause_after_audio_eof_buf30` | 12 s + 30 s AO 缓冲，2 s 时暂停 | 音频链已到 EOF、但 AO 仍有 30 s 已缓冲 PCM 时暂停 |
| `seek_buf30` | 12 s + 30 s AO 缓冲，2 s 时精确 seek 到 4 s | seek 是否卡主线程、是否重锚、自然 EOF 是否正常 |
| `rapid_seek_buf30` | 12 s + 30 s AO 缓冲，2.00/2.15/2.30 s 连续 seek 到 4/10/8 s | 快速连续 seek 是否以最后一次目标为准、不残留旧位置 |
| `seek_while_paused_buf30` | 75 s + 30 s AO 缓冲，暂停中 seek 到 20 s | 暂停态 seek 与该队列是否保留 |
| `adelay_startup_6500ms` | 12 s，`--af=adelay=6500:all=1` | 天真地让滤波器把音频时间戳整体推后 6.5 s 时，mpv 的起播/A-V 时钟行为 |
| `adelay_natural_eof_6500ms` | 同上，跑完整 EOF | 节目结尾是否被多播 6.5 s |
| `prefill_startup_6500ms` | 12 s，预填后裁掉延迟静音并把 PTS 还原的 `lavfi` 模型 | 上游节点先预填、输出时保留原始时间线，mpv 是否能对齐起播 |
| `prefill_eof_6500ms` | 同上，跑完整 EOF | 预填模型是否仍按原 12 s 结束、无额外 6.5 s 尾 |
| `prefill_seek_6500ms` | 同上，2 s 时 seek 到 4 s | 预填模型 seek 后能否重新预填并保持目标时间线 |
| `prefill_pause_6500ms` | 同上，2 s 暂停 2 s | 预填模型 + 小 AO 队列的暂停/恢复 |
| `memory_buf200_default` / `memory_buf30` | 75 s，2.5 s 同条件对照 | 16ch float32 下 30 s AO 缓冲的进程内存成本 |

## 证据文件

- `*.samples.csv`：每约 0.2 s 的 `time-pos`、`audio-pts`、`pause`、`eof-reached`、`avsync`、帧号、进程 WorkingSet/Private/Peak 采样。控制命令阻塞时，属性采样本身会超时并出现空行。
- `*.events.csv`：IPC 控制命令的请求时间、确认时间和命令往返毫秒数。**命令往返时间就是 mpv 主循环是否被阻塞的直接证据。**
- `*.mpv.log`：mpv verbose 日志（含 `starting AO`、`audio EOF reached`、`draining`、`drain timeout`、`starting audio playback`、`delaying audio start`）。
- `summary.csv/.json`、`environment.txt`。

## 局限性

- 使用 stock mpv 的 `ao=null --ao-null-buffer=<sec>` 建模 AO 大队列，不是自写 AO/上游滤镜；无法直接导出或比对 PCM 内容，也不能直接证明“旧代次 GPU 输出被丢弃”。
- `ao=null` 仍是 mpv 真实的 AO 核心/时钟/暂停/seek/flush 路径，`ao_drain`、`ao_reset`、`audio_start_ao` 等缺陷是 mpv 核心逻辑而非 null 后端特有。
- `adelay` 只是对“滤波器把后续音频的时间戳向前推了 D”的时序建模，不是 FIR 卷积，也没有验证 CPU/GPU 计算耗时或反压下的 worker 行为。
- `ao-null-buffer` 上限是 100 s；它不等于应用可接受的产品配置，且下方报告显示 30 s AO 缓冲的进程内存开销远大于一条 30 s PCM 环。
- 未接入真实 WASAPI、AES67/PTP、视频硬解或 GPU 并发，不构成 Phase 2 通过。

完整结论：

- stock mpv 实测：[docs/aes67-mpv-lookahead-spike.md](../../docs/aes67-mpv-lookahead-spike.md)
- 原生 lookahead 节点 spike：[docs/aes67-mpv-native-lookahead-spike.md](../../docs/aes67-mpv-native-lookahead-spike.md)

## 原生 lookahead 节点 spike（custom mpv）

### 改了什么

- `native/af_lookahead_spike.c/.h`：新的 `mp_filter`，插在最终 DSP output chain 与 AO feeder 之间（`mp_pin_connect`，不改 AO 队列）。
- 输入：真实 48 kHz / 16ch float PCM；异步 worker 按 250 ms chunk 运行真实的 65 taps 零相位 windowed-sinc FIR（默认归一化低通 `fc=0.12`），每个 chunk 用 `MPV_LOOKAHEAD_DELAY_MS` 模拟 GPU 计算耗时。
- 节点自己持有最多 `H` 秒的已输入/已就绪 PCM，按原始节目 PTS 吐帧；reset（seek/flush）递增 generation，丢弃 pending/ready 队列，worker 在计算前后都检查 generation，旧结果不入 ready 队列。
- `native/mpv-lookahead-spike.patch` 展示对 mpv 的两处接线修改；`native/apply_mpv_spike.py` 可重复应用到干净 mpv 源树。
- 原 GUI/音频输出/解码链未改；这是实验性 GPL 源叠加，不进入 MiruPlay 主解决方案。

### 构建

环境：Windows x64；MSYS2 UCRT64 的 gcc 16.2、meson 1.12、ninja 1.13、pkgconf，以及
`mingw-w64-ucrt-x86_64-{ffmpeg,libplacebo,libass,shaderc,vulkan-loader}` 等（本机已有）。

```powershell
$src = "R:\Temp\mpv-spike\mpv-src"       # 从 mpv v0.42.0 源码包解压
$build = "R:\Temp\mpv-spike\build-custom"
.\tools\MpvLookaheadSpike\native\build-custom-mpv.ps1 -MpvSource $src -BuildDir $build
$env:PATH = "C:\Users\ModerRAS\scoop\apps\msys2\current\ucrt64\bin;C:\Users\ModerRAS\scoop\apps\msys2\current\usr\bin;$env:PATH"
```

`mpv.exe` 需要 UCRT64 运行库 DLL（PATH 已包含）。

### 节点环境变量

| 变量 | 默认 | 含义 |
|---|---:|---|
| `MPV_LOOKAHEAD_H` | 30 | 上游前瞻 horizon 秒（0.25–120） |
| `MPV_LOOKAHEAD_TAPS` | 65 | 奇数对称 FIR 抽头数（3–4097；D=(taps-1)/2） |
| `MPV_LOOKAHEAD_CHUNK_MS` | 250 | 每任务 chunk 时长 |
| `MPV_LOOKAHEAD_DELAY_MS` | 6 | 每任务模拟 GPU 耗时（0–2000 ms） |
| `MPV_LOOKAHEAD_TAIL` | 0 | 0=只输出原始 `[0,N)`；1=额外输出 D 个零相位尾响应样本 |

探针需同时设 `MPV_LOOKAHEAD_NATIVE=1`，让它给 mpv 加 `--audio-format=float --ao-null-format=float`，节点只接受 packed/planar float。

### 复现

```powershell
$mpv = "R:\Temp\mpv-spike\build-custom\mpv.exe"
.\tools\MpvLookaheadSpike\run-native-scenarios.ps1 -Mpv $mpv -Fixtures "R:\Temp\mpv-spike\media"
python tools\MpvLookaheadSpike\native\verify_capture.py `
  --fixture "R:\Temp\mpv-spike\media\mimo16_12s.mkv" `
  --wav tools\MpvLookaheadSpike\results-custom\native_capture.wav `
  --ffmpeg "C:\Users\ModerRAS\scoop\apps\ffmpeg\current\bin\ffmpeg.exe" `
  --json-out tools\MpvLookaheadSpike\results-custom\native_compare.json
```

节点诊断打印到 stderr（`[lookahead-spike] INIT/CONFIG/FIRST_OUTPUT/HORIZON/RESET/STALE_DISCARD/EOF_SENT/FINAL`），探针保存为 `.stderr.log`。

### 局限

- D 只有 32 样本（65 taps），不是 312500 样本；6.5 s 中心看前量的时间线行为由 stock `lavfi` 预填模型验证，本节点验证真实异步滤波、长 H 队列、generation/EOF/PTS。
- 计算在 CPU worker；GPU 延迟是用每 chunk sleep 模拟的，不占用 Vulkan 显存或视频引擎。
- 没有实现节点知道 mpv seek target 的 handshake；非关键帧 seek 的预滚对齐问题见报告。
- 未接 real AO、AES67/PTP、真实 WASAPI 或硬解并发。

## 全规模真实 Vulkan 流式节点（本轮）

真实 GPU 计算已替换上面的 65-tap/sleep worker：`native/af_lookahead_vk_spike.c/.h` 是上游 mp_filter，`tools/Aes67GpuStreamWorker` 是独立 .NET/Vulkan worker（命名管道协议，默认 16ch；AES67 测试用 `--channels 8`，内部仍跑完整 16×16 引擎）。完整报告：[docs/aes67-gpu-vulkan-mpv-streaming-test.md](../../docs/aes67-gpu-vulkan-mpv-streaming-test.md)。

- 规模：P=32768、Q=4、L=625001、16×16，总 **160,000,256 taps**，D=**312500 样本 (6.510417 s)**；H 半谱 1280 MiB、设备总分配 1490 MiB；worker 初始化 2.7–3.0 s。
- 输出切片：`MPV_LOOKAHEAD_OUT_MS=200` → 9600 样本/帧（匹配 0.2 s AO soft buffer）。原始环 H=30 s 时 16ch/128 MiB、8ch/64 MiB。
- 构建：
  ```powershell
  .\tools\MpvLookaheadSpike\native\build-vulkan-mpv.ps1 -MpvSource $src -BuildDir $build `
    -Aes67Worktree 'C:\WorkSpace\CSharp\MiruPlay-Windows\.agents\worktrees\dsh-daae0ad1-f3cc'
  ```
  带 `-Aes67Worktree` 时应用合并的 `ao_aes67.c` 并复制 `aes67_tx_ffi.dll` 到 mpv.exe 目录；不需要时可省略该参数。
- 最终矩阵：`run-vulkan-scenarios.ps1`（显式 `--buffer 200`，不要依赖探针默认 30 s）；dense 数值独立校对：`python native/verify_dense_samples.py`。
- **选择 Vulkan 显卡**：worker 默认取枚举到的第一块支持 compute 的物理设备；加 `--gpu-device <名称子串>`（不区分大小写）可指定设备，例如 `--gpu-device "Radeon"`。探针同名参数 `--gpu-device` 会透传给 worker；场景脚本用 `-GpuDevice "Radeon"`。`WORKER_READY device=...` 打印实际选中的设备；名称无匹配或无 compute 时初始化失败，不会静默回退。当前按设备名子串匹配（不是稳定 UUID/LUID）；多 GPU 产品化仍需处理同名、热插拔和持久化选择。
- 结果摘要：
  - 45 s dense + 真实 1920×1080/30fps H.264 软解（1343 帧）：0.564 s 起播、45.527 s 自然 EOF、2,160,000 样本、25 GPU 批；GPU 中位 92.4 ms/批、最大 98.6 ms；mpv WS 峰 441 MiB、worker Private 实测 1662.7 MiB。
  - 近 EOF 暂停：pause ack 5.3 ms、resume 0.4 ms；关键帧 seek ack 8.9 ms，旧代次在途 GPU 结果 `STALE_DISCARD` 后丢弃，`WORKER_RESET clear_ms=3`。
  - identity WAV 与 FFmpeg 解码源 576000×16 样本 maxAbs **4.47e-8**；dense WAV 5 个位置×16ch 与 NumPy float64 直接卷积 maxAbs **3.06e-8**。
  - 合并 `ao_aes67` 联调（8ch/7.1，PTP 锁定）：12 s dense 全规模 FIR 流经 pull AO 到 EOF；AO 目前最多 8ch，16ch 基线需扩 AO/FFI 或明确降级；未接接收端抓包。
- 往返 seek 补测：`run-vulkan-seek-tests.ps1` 跑播放中 `0→25→0→25 s`（三次重置，请求→新音频约 0.60–0.65 s）及暂停中 seek 到 25 s 后恢复（resume ack 后约 25 ms）；结果在 `results-vk-seek/`，`ao=null`，未测快速连续拖动和真实 AES67 旧 RTP flush。
- 仍有局限：worker 是独立进程（非内嵌）；视频是软解 1080p + vo=null（非硬解/D3D11VA 或实际 GPU 视频引擎争用）；16ch 的 AES67 接收端、out_time_ns 和 seek-target handshake 未完成。
