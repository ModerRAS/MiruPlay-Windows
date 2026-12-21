# MiruPlay Windows

MiruPlay 的原生 Windows 客户端，使用 .NET 10 和 WPF。目标是与 Android TV 版保持功能和视觉语义一致，同时采用正常的 Windows 键鼠、窗口和播放器集成。

## 当前可用

- 管理 Local、HTTP(S) WebDAV 和 Windows SMB/UNC MLIP v1-v4 媒体源；远程凭据由 CurrentUser DPAPI 保护
- 校验协议版本、必需表、capability 和不安全路径
- 按 Anime/Drama 模式隔离媒体源，并提供海报墙、搜索、作品详情和剧集列表
- 桌面端「新番」页与电视模式同源：时间表支持 Bangumi 周历（上周/本周/下周、今天高亮）与可选 AirRadar 数据源，季番按播出季与更新星期整理本地媒体库
- 使用内置 libmpv 或 Windows 默认播放器播放本地视频
- 可选画质增强：缩放质量预设（低/中/高）、Anime4K SDR 动画着色器（A/A+A/B/C）与插帧方式（off/mpv 内置帧混合，非 MEMC；RIFE 真帧插帧通过可选增强包启用）；HDR 片源自动跳过 Anime4K
- 显示模式支持自动（默认，不改变现有画质）、HDR 直通、映射到 SDR；Windows 需开启系统 HDR，HDR 直通参数需实机验证
- 音频码流直通（关闭/自动/强制 + TrueHD/E-AC3/AC-3/DTS/DTS-HD）可把 Atmos 原样送入 HDMI/AVR；需要独占 WASAPI，失败自动回退 PCM，并与 PEQ/DSP/响度平衡互斥
- 内置 libmpv 已支持 Dolby Vision Profile 7 FEL 播放器侧解码与合成（Windows 输出 HDR10，不输出 DV 信号）；设置页展示运行时 FEL 支持与 libmpv/libplacebo 版本
- 可选画质增强：缩放预设、Anime4K、mpv 内置平滑插帧，以及 RIFE 真帧插帧增强包（SDR 限定，失败自动回退）：增强包单独发布，可在桌面端设置页下载安装，或导入本地增强包归档并校验安装
- 通过内置 libmpv 枚举内封与 MLIP 外挂字幕，按语言偏好自动选择，并可在 WPF 或 WebUI 中手动切换/关闭
- 通过内置 libmpv 读取播放位置，并以 `%LOCALAPPDATA%\MiruPlay\state.db` 作为唯一续播状态源
- 通过官方 .NET gRPC 客户端连接 CloudDrive2，验证登录或 API Token 成功后才写入 DPAPI 凭据
- 提供默认端口 `9978` 的原生 WebUI 与 WebControl API，支持媒体库/详情/播放/字幕、来源 CRUD/测试/扫描、Anime/Drama 模式、CloudDrive2/RSS、Bangumi/TMDB、播放设置和令牌轮换，并使用 DPAPI 保护 WebControl、媒体源、Bangumi、TMDB 与 CloudDrive 凭据
- 将客户端设置保存在 `%LOCALAPPDATA%\MiruPlay\settings.json`

## 近期更新（0.2.0）

- **跟随 Windows Xbox 模式自动切换电视模式**：常规桌面模式下运行 MiruPlay 时，切入 Xbox 模式（Win+F11）会自动隐藏桌面窗口并进入电视大屏模式；退出 Xbox 模式时，仅当此次电视模式由 Xbox 模式自动拉起才自动回到桌面。启动时已处于 Xbox 模式则直接以电视模式启动。显式 `--tv`、设置中的「启动时进入电视模式」或手动进入电视模式保持原有退出行为。
- 检测仅使用 `gamingexperience.h` 的只读查询与状态变化通知（调用前检查 API 集可用性），不需要 MSIX 清单、扩展或 LAF；旧系统或 API 不可用时保持原有桌面启动行为。状态通知在系统线程触发，经 WPF Dispatcher 切回 UI 线程后在同一进程内切换窗口，不新建进程。
- 在 Xbox PC 应用的 My Library 中可手动添加 `MiruPlay.exe`（无需注册 API；未打包 Win32 应用没有自助入库接口），详见 `docs/tv-mode.md`。

## 近期修复（0.1.9）

(本条为 0.1.9 历史记录；安装包现已统一为单一目录，RIFE 改为可选扩展包，见下方「发布版本与 RIFE 增强包」。)

- **TV 模式 RIFE 状态与自动自检**：此前 TV 切到 RIFE 只会提示「RIFE 增强包未安装或自检未通过」，即使 full 版已内置增强包（Ready 需要一次自检记录，而 TV 没有自检入口）。现在切换时按真实状态分支：已就绪 → 直接启用；内置/已下载但尚未自检 → 自动异步执行一次自检（不抢焦点，成功则保持启用并提示 GPU/帧率，失败则回退原插帧方式并给出具体原因）；自检失败 → 显示具体原因；lite / 未安装 → 明确提示使用 full 版或在桌面端下载增强包。
- **TV 设置新增「RIFE 状态」行**：显示「已内置 / 已下载 · 自检通过 / 未自检 / 自检失败」；打开设置后会在后台静默检查状态并按需自动补做自检；重复点击不会并发启动多次自检（自检去重）。
- 同步 5 种界面语言文案；已在 FLP01（4K / 225% 缩放，full 版）实机验证：状态显示「已内置 · 自检通过」，启用 RIFE 不再误报未安装。

## 近期修复（0.1.8）

- **在线源播放修复（libmpv 代理）**：TV / 桌面通过内置 libmpv 播放 ANi RSS 在线源时不再报 `mpv media load ended before file-loaded (error code -13)`。原因是直链 301 跳转到 Cloudflare Workers 域名、本机直连不可达，而 libmpv 不经过系统代理；现在播放前按「App 出站代理（RSS/CloudDrive）→ Windows 系统代理（默认开启，可在「设置 → 播放 → 播放时使用系统代理」关闭）」顺序解析代理并作为 `http-proxy` 传给 libmpv，loopback 与本地文件不代理。加载失败时异常会附带 mpv 原生日志尾部（URL 只保留 `scheme://host`）。已用系统代理在 TV 模式实测播放 ANi RSS 在线源成功。
- **文档**：明确 lite / full 两个用户可见 edition 与内置 RIFE 的关系，并说明 `enhance-rife-*` release 只是 CI 构建输入 / 应用内安装源，不是给用户单独安装的发行版（0.1.8 历史记录；当前分发方式见 docs/distribution.md）。

## 近期修复（0.1.7）

- **TV 手柄摇杆极值崩溃修复**：手柄摇杆推到 `short.MinValue`（-32768）等极值时，方向判定与右摇杆快进/快退不再因 `Math.Abs`/取反溢出抛 `OverflowException` 导致进程崩溃；方向判定改为全程 int 运算，SDL Y 轴（+Y 向下）反向为 XInput 向上时安全取反并钳制回 short 范围。
- **4K / 高缩放 TV 媒体库海报墙自适应**：6×3 海报墙改为按可用视口高度动态计算海报尺寸（扣除标题/副标题与行边距，高度 140–219 DIP 钳制）；4K + 225% 缩放（有效 DIP 1707×960）时每行高度不足不再被固定 296 DIP 卡片盖住番名，1080p 仍保持 219×146。

## 新番时间表与季番（TV / 桌面）

桌面端侧边栏「新番」与 TV 模式的「新番」页都提供「时间表 / 季番」两个模式（默认「时间表」），并共用同一组数据服务（Bangumi 周历、AirRadar 数据源与本地播出季分组）。

- **内置 Bangumi 日历**：未配置数据源时显示上周/本周/下周的 Bangumi 周历，今天高亮；条目按 Bangumi subject id 匹配媒体库，匹配到的可进入作品详情。TV 端用左右键切换并横向滚动；桌面端用上一周/下一周与「本周」按钮切换，按星期换行排列海报卡片。
- **AirRadar 数据源（可选）**：配置兼容 AirRadar 的时间表 API 后，「时间表」优先显示数据源发布的整季周表（如 `2026-fall`，含 `seasonStart`/`seasonEnd`），按周一到周日分组；播出时刻以数据源的 JST 周几 + `HH:mm` 为准换算到设备本地时区，跨零点会落到正确的本地周几；`time` 为空或 `timeKnown=false` 的条目仍按数据源周几分组并标注「时间未知」；`disputed`、`confidence` 等可选字段会被解析保留。
- **媒体库匹配**：按 Bangumi subject id 匹配；未匹配的卡片显示「未在媒体库」。匹配到的条目在 TV 端按确定进入详情，在桌面端点击进入桌面详情页，返回时回到「新番」页并保留当前视图；桌面端点击未匹配条目会在页面顶部提示「未在媒体库中」。
- **桌面端季番**：用「播出季」下拉框选择年份 + 1/4/7/9 月季桶（新到旧排序，无日期的作品归入「未识别播出日期」），季内按更新星期（周一至周日、未知最后）分组；选择会在媒体库刷新后保留。
- **缓存与回退**：响应按数据源地址缓存 1 小时（`%LOCALAPPDATA%\MiruPlay\cache`），1 小时内不重复请求；请求超时（10 秒）、网络失败或 404 `no_schedule_data` 时回退到上次缓存并提示「时间表数据源暂不可用，显示缓存数据」，没有缓存则回退内置 Bangumi 日历并提示。数据源地址变化后会自动重新加载。
- **桌面端状态**：时间表顶部有刷新按钮；首次加载显示进度条，离线缓存、AirRadar 回退内置日历、加载失败（带「重试」）都在页面内提示。
- **设置路径**：桌面端「设置 → 新番时间表数据源」填写地址，可用「测试连接」验证；WebUI「设置 → 回放 → 时间表数据源 URL」同样可配置（WebControl API 使用 `GET/PUT /api/settings/playback` 的 `scheduleDataSourceUrl` 字段）。TV 端「设置 → 媒体源 → 时间表数据源」只读显示「已配置 / 未配置」，修改需回到桌面端或 WebUI。
- **地址格式**：可填 base URL（如 `https://schedule.example.com`）或完整的 `/api/schedule/latest`，保存时自动去掉接口后缀和末尾 `/`；只接受 http/https，且不允许 query、fragment 或 URL 内嵌凭据。地址只保存在本机设置（`settings.json`）中，仓库不内置任何默认地址。

数据格式与发布策略见 AirRadar 仓库的 README（`schemaVersion` 1；客户端固定请求 `/api/schedule/latest`）。

## 发布版本与 RIFE 增强包

Windows 只有一个桌面安装包和一个安装目录：安装包与便携包都不带 edition 后缀，默认安装到 `%LOCALAPPDATA%\Programs\MiruPlay`（沿用原 AppId），不再有 lite / full 两套安装目录或独立 AppId。应用 + libmpv + SDL3 + 基础 Anime4K Fast 等轻量资产直接可用，画质增强默认全关。

RIFE 真帧插帧作为可选增强包单独发布，不随主安装包或便携包分发：

- GitHub Release `enhance-rife-<version>` 提供 `rife-<version>.7z`（pinned portable VapourSynth R73 + RIFE ncnn 插件/模型 + licenses；版本、URL、SHA-256 与逐文件哈希见 `tools/enhance/rife-enhance-manifest.json`）。下载该归档后，在桌面端「设置 → 画质增强 → RIFE 帧插值（增强包）」点击「导入扩展包…」选择该文件；应用校验归档与逐文件哈希后安装到 `%LOCALAPPDATA%\MiruPlay\enhance\rife` 并运行 VSPipe 自检。
- 也可以直接点击同一个设置区的「下载并安装」，由应用从 pinned GitHub Release 归档下载、校验并安装。两种方式安装的是同一个增强包，卸载或失败回退行为一致。
- 曾安装过旧 `MiruPlay Full` 的用户可手动卸载旧版；用户设置、凭据、播放进度仍保存在 `%LOCALAPPDATA%\MiruPlay`，不受影响。导入旧 full 版的 RIFE 包请使用上面的独立归档。

应用产物：`MiruPlay-<ver>-win-x64-portable.zip` / `-setup.exe` / `-symbols.zip`、`release-manifest.json`、`windows-update.json`（含安装器时）与 `SHA256SUMS.txt`。详见 [docs/distribution.md](docs/distribution.md)。

## 开发

需要 Windows 10/11 和 .NET 10 SDK。

```powershell
dotnet build MiruPlay.Windows.slnx
dotnet test MiruPlay.Windows.slnx
dotnet run --project src/MiruPlay.Windows
```

播放优先使用发布包内的 `runtime/libmpv/libmpv-2.dll`。如果内置运行时不可用，本地文件才会交给 Windows 默认视频应用；WebDAV 播放会明确提示内置播放器不可用。开发机可运行 `tools/Get-LibMpvRuntime.ps1` 从仓库内已校验的归档部署包含 `ao=aes67` 的自定义 libmpv 运行时（可选 AES67 网络输出默认关闭，需在设置中指定本机 IPv4 并配置 PTP Grandmaster；输出延迟需按真实接收端校准，画质增强还需 `tools/Get-Anime4KShaders.ps1` 获取固定版本 Anime4K 着色器）；电视模式手柄的 SDL3 后端运行 `tools/Get-Sdl3Runtime.ps1` 获取固定版本的 SDL3（缺失时自动回退 XInput，发布脚本会强制校验/补齐）。`tools/Test-WebDavPlayback.mjs` 可对运行中的客户端执行临时 WebDAV MLIP 导入、鉴权播放、停止、删除和本地库恢复 smoke；`tools/Test-SmbPlayback.mjs` 使用现有 Windows 网络映射执行等价的真实 SMB smoke。

WebControl 默认监听 `9978`。在浏览器打开设置页显示的地址，输入访问令牌即可使用内嵌 WebUI；也可首次使用 `?token=<访问令牌>`，页面会立即移除 URL 参数并将令牌保存在浏览器本地。令牌通过当前 Windows 用户的 DPAPI 加密保存在 `%LOCALAPPDATA%\MiruPlay\web-control-token.bin`。

## 发布包

Windows x64 发布由同一个自包含目录生成便携 ZIP、每用户 Inno Setup 安装包、符号包、发布清单和 `SHA256SUMS.txt`。本地生成并验证：

```powershell
.\tools\Publish-Release.ps1 -Version 0.2.0
.\tools\Test-ReleaseArtifacts.ps1 -ReleaseDirectory .\artifacts\release
```

安装包默认写入 `%LOCALAPPDATA%\Programs\MiruPlay`，卸载时保留 `%LOCALAPPDATA%\MiruPlay` 内的设置、DPAPI 凭据和播放进度。签名策略、CI 发布条件和完整产物说明见 [docs/distribution.md](docs/distribution.md)。

## 项目结构

```text
src/MiruPlay.Windows/          WPF 应用、MLIP 读取和播放集成
tests/MiruPlay.Windows.Tests/ 协议与行为测试
tools/                        Windows UI、发布与产物验证脚本
installer/                    Inno Setup 每用户安装包定义
docs/                         功能兼容与发布说明
```

功能一致性进度见 [docs/compatibility.md](docs/compatibility.md)。
Playback uses the bundled in-process `runtime/libmpv/libmpv-2.dll` and its
private runtime DLLs. The runtime is a custom build with the optional `ao=aes67`
network output. AES67 is off by default and requires a local NIC IPv4 address
and a PTP grandmaster; its output-delay estimate must be calibrated against the
real receiver. If the native runtime is unavailable, ordinary local files can
still use the Windows system player with degraded controls; WebDAV playback
reports that the embedded player is unavailable. Enabling AES67 never falls back
to a local player or audio device.
