# RIFE 真插帧增强包

本文说明 MiruPlay Windows 的 RIFE（Real-Time Intermediate Flow Estimation）真帧插帧增强包：可选、由应用内安装器下载或导入本地归档安装、失败自动回退。用户文档见设置页；本文面向维护与发布。

## 1. 范围与开关

- 开关是已有的 `FrameInterpolationMode` 字符串，值域 `off | mpv | rife`：`mpv` 是内置帧混合平滑，`rife` 才调用本增强包做真帧插帧。
- RIFE 只在进程内 libmpv 播放路径生效；Windows 默认播放器降级路径没有画质增强。
- 设置下一次播放生效；播放中不改 filter 链。
- 只支持 SDR：HDR 直通、HDR 内容（PQ/HLG/BT.2020）都会跳过 RIFE 并在状态里给出原因；与 PEQ/DSP 无直接耦合，但同机 CPU/GPU 负载需要留余量。
- `Animation4K`/缩放预设可同时开启（SDR 时），它们走不同的 mpv 选项/着色器，不互斥。

### 设置子项（`AppSettings.RifeEnhancement`）

| 字段 | 默认 | 取值 | 说明 |
|---|---|---|---|
| Factor | 2 | 2 / 3 / 4 | 帧率倍数；输出帧率 = 输入帧率 × Factor，超过显示器刷新率时会掉帧 |
| Model | 4.6 | 4.6 / 4.25-lite | RIFE ncnn 模型（4.6 = 插件 model 23，4.25-lite = 70） |
| GpuThread | 2 | 1–4 | ncnn Vulkan 线程数（实测 >2 无收益） |
| ProcessingHeight | auto | auto / 1080 / 720 / 576 / 540 / 480 / 360 | RIFE 前把源缩到该高度；auto 用自检推荐值（780M 推荐 480） |

## 2. 运行时组成

增强包只有一种运行目录：`%LOCALAPPDATA%/MiruPlay/enhance/rife`。主安装包与便携包不内置增强包；在桌面端设置页点击「下载并安装」从 pinned GitHub Release 归档安装，或点击「导入扩展包…」选择本地下载的归档（`.7z`/`.zip`）。两条路径使用同一套校验、原子安装与自检流程。

```text
%LOCALAPPDATA%/MiruPlay/enhance/rife/
  manifest.json                清单：version + files[]（path/sha256）
  VSScript.dll, VSPipe.exe     VapourSynth R73 + Python 3.14（Python DLL/zip、Lib/site-packages、vs-coreplugins 等）
  vs-plugins/
    librife_windows_x86-64.dll RIFE ncnn Vulkan 插件（MIT，r9_mod_v33）
    models/rife-v4.6_ensembleFalse/
    models/rife-v4.25-lite_ensembleFalse/
  selftest/selftest_480p.vpy    VSPipe 自检脚本
  licenses/                     VS LGPL-2.1、Python PSF-2.0、librife MIT、ncnn BSD-3、RIFE MIT
```

下载器与本地导入都使用仓库内固定清单 `tools/enhance/rife-enhance-manifest.json`（嵌入 app）：包含 GitHub Release asset URL（`enhance-rife-2026.11` / `rife-2026.11.7z`）、归档 SHA-256/大小、逐文件 SHA-256、模型/许可证元数据；7z 归档由 Windows 自带 tar/bsdtar 解包并逐文件校验。当前示例版本 `2026.11`（asset `rife-2026.11.7z`，7z 归档）。发布流水线按 `tools/enhance/README.md` 重建/上传该 asset，Release 说明同时给出设置页导入方式；应用不随包分发增强包。

## 3. 安装、自检与回退

- 安装（下载或本地导入）：按嵌入清单校验归档 SHA-256 + 大小（只接受 pinned 归档，拒绝任意/损坏文件）→ 解包到 staging（拒绝绝对路径/..）→ 逐文件 SHA-256 校验（拒绝清单外或缺失文件）→ 原子替换（失败回滚且不破坏已有安装）→ 磁盘余量检查（解包大小 ×1.2 + 128 MB）。桌面端本地导入使用标准文件选择对话框，不接受与嵌入清单不匹配的版本。
- 自检：子进程运行 `VSPipe.exe -p -c y4m selftest-480p.vpy NUL`（合成 480p 24fps 24 帧，RIFE 2×）。解析 `Output 48 frames in X seconds (Y fps)` 与 GPU 名；要求 Y ≥ 30 fps（保守；780M 实测 67–72）。推荐处理高度：取满足 `Y × (480/h)² × 0.9 ≥ 48×1.1` 的最大高度。结果缓存在 `%LOCALAPPDATA%/MiruPlay/enhance/rife-state.json`，按包版本 + 自检结果失效。
- 播放计划：`ResolvePlaybackRequest(settings, pipeline)` 决定是否启用；不可用时返回原因（未安装 / 未自检 / HDR 直通 / 路径不支持……）。可用时生成 `state/active-<hash>.vpy`：
  - `core.std.LoadPlugin(path="<rife dll>")`；
  - 读 `video_in` 的 `_Matrix` 选择 601/709/2020 矩阵；
  - 按 ProcessingHeight 预缩放 → RGBS → `core.rife.RIFE(model, factor_num, gpu_thread, sc=True)` → 回源格式；
  - libmpv 初始化前把 `VSSCRIPT_PATH` 指向包内 `VSScript.dll`，并把增强包目录前置到进程 PATH，供它加载同目录的便携 Python 等依赖；libmpv 初始化后执行 `vf add @rife:vapoursynth=file=<vpy>`。
- 运行期回退：监控 mpv 日志（`could not init VS`、`Script evaluation failed`、`Disabling filter vapoursynth` 等）与运行状态（frame-drop-count 增量 ≥8/2s 或 |avsync|>0.2s，或检测到 HDR 内容）→ 执行 `vf remove @rife` 并按需设置 mpv 内置插帧选项，状态 `RifeState=failed` + 原因，播放不中断。
- 路径限制：RIFE 插件/模型加载不支持非 ASCII 路径；若用户目录不是纯 ASCII，服务会把 `rife/` 镜像到 ASCII 缓存（`%LOCALAPPDATA%/MiruPlay/enhance/rife-ascii/<version>`，不可用时依次尝试 ProgramData/Public/TEMP）并在 vpy 中加载镜像路径。

## 4. 状态与 API

`MpvQualityEnhancementStatus` 增加 `RifeState`、`RifeDegradedReasonKey`、`RifeFactor`、`RifeProcessingHeight`；播放状态接口 `/api/playback/status` 的 `quality` 字段会带出。设置接口：

- `GET/PUT /api/settings/playback`：`frameInterpolationMode` 增加 `rife`；新增 `rifeEnhancement{factor,model,gpuThread,processingHeight}` 与只读 `rifeEnhancementStatus`、各选项列表；
- `GET /api/enhance/rife/status`：安装/自检/可用性/原因；
- `POST /api/enhance/rife/install`：下载并安装（阻塞直到完成，前端按钮加载态）；
- `POST /api/enhance/rife/selftest`：重跑自检并返回结果；
- `POST /api/enhance/rife/uninstall`：卸载已安装的增强包。

本机归档导入目前只在桌面端设置页提供（桌面 UI 文件选择器直接调用 `InstallFromArchiveAsync`，使用与下载相同的校验、自检与状态通知）；Web API 的 `install` 仍从 pinned GitHub Release 下载。

## 5. 性能与建议（实测 AMD Radeon 780M / Ryzen 7 7840HS / 60Hz）

| RIFE 处理分辨率 | 原始吞吐（输出 fps） | 24→48 需求 | 结论 |
|---|---|---|---|
| 480p | 77.7 | 48 | 实时，推荐 |
| 576p | ~60（mpv 端到端 0 掉帧） | 48 | 实时，接近上限 |
| 720p | 34.0 | 48 | 不实时（掉帧/失步） |
| 1080p | 13.4 | 48 | 不实时 |

- 1080p 源建议 `ProcessingHeight=auto`（该机会选 480）或手动 480/576，由 mpv gpu-next 放大，端到端 0 掉帧。
- 24fps×3/×4 在 60Hz 显示器上会被显示刷新率限制，建议只用于高刷/低帧率源。
- 首帧会多 1–2s 初始化（Python/模型/Vulkan），属于预期。

## 6. 验证状态（运行时 v0.42.0-38-gbcde6b93c）

- 单元/接口测试：设置归一化、清单结构、vpy 生成、服务安装/校验/回滚/卸载、缺包与 HDR 降级、Web 设置 PUT/GET、i18n 五语言。
- AMD 780M（2026-11-18）：真实增强包归档安装 → VSPipe 自检（480p 67–72 fps）→ libmpv 播放 480p RIFE 2×（估计 48fps、0 掉帧）→ 卸载；坏归档/缺文件拒绝；HDR 直通/内容回退普通播放。证据见交付目录 `artifacts/miruplay-video-fx/rife-spike/evidence-enhance/`。
- NVIDIA GeForce RTX 5070 Ti / Windows 11（2026-12-17，FLP01，v0.1.9 时的内置增强包；与当前安装包同布局）：VSPipe 自检 480p 309.03 fps、识别 GPU、推荐 1080。桌面内嵌 libmpv 与电视模式均实际出画：默认 2× / 4.6 / gpuThread=2 / auto（1080）时 `estimated-vf-fps=47.999616`、`frame-drop-count=0`、状态 `applied`；3× / gpuThread=4 / 1080 时 `estimated-vf-fps=71.999424`、全程 20s `frame-drop-count=0` 且未降级；暂停在非源帧时刻可见真实的中间插值帧。测试片为 720p24 合成 H.264、无音轨。
- 修复（2026-12-17）：干净机器上 VSPipe 自检能通过，但应用内 libmpv 加载 VapourSynth 失败（`Failed to load VapourSynth VSScript library ... (0x7e)`，最终内嵌播放不可用并回退系统播放器，电视模式则显示降级错误）。原因是 VSScript.dll 同目录的便携 Python 依赖不在宿主进程的 DLL 搜索路径；现在有 RIFE 播放计划时会先把增强包目录加入进程 PATH。另修正了 libmpv 原生日志事件结构体字段顺序，出错时能显示真实的 mpv 错误文本。
- 未实测：Intel 显卡、vs-mlrt DirectML 后端、真实 HDR 显示链路、4K/高刷/长时间播放、真实片源主观画质。

## 7. 许可证

增强包包含 VapourSynth（LGPL-2.1，动态链接，独立 DLL）、Python（PSF-2.0）、RIFE ncnn 插件（MIT）、ncnn（BSD-3-Clause）、RIFE 模型（MIT）。完整文本随包 `licenses/` 分发，并在仓库 `licenses/` 与 `THIRD-PARTY-NOTICES.md` 登记。
