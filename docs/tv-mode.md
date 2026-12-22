# MiruPlay Windows 电视模式（TV Mode）

> 目标：在大屏 + 遥控器场景下，用 10-foot UI 完成「继续观看 / 浏览库 / 选集播放 / 调字幕音轨倍速 / 返回 / 搜索 / 设置 / 退出」的完整闭环。
> 依据：`artifacts/miruplay-tv-mode/design.md`（本仓库外的工作区交付物）。布局照 Plex TV，功能与数据流照 Android TV 版。

## 入口与退出

| 入口 | 说明 |
|---|---|
| `MiruPlay.exe --tv` | 直接以电视模式启动（桌面窗口保持隐藏，退出电视模式后显示） |
| `MiruPlay.exe --tv --tv-demo` | 同上，并在底部中央显示当前按键的大号角标（演示/验键用） |
| 设置 → 电视模式 → 进入电视模式 | 桌面模式运行时切到电视模式，桌面窗口隐藏 |
| 设置 → 「启动时进入电视模式」 | 写入 `AppSettings.TvModeEnabled`，下次启动进入电视模式 |
| Windows Xbox 模式 | 启动时 Xbox 模式已激活，或运行中切入 Xbox 模式（Win+F11）时自动进入电视模式，窗口与回退到桌面由 `XboxModeMonitor` 跟随；仅本次由 Xbox 模式自动拉起时，退出 Xbox 模式会一并回到桌面，显式 `--tv`、设置或手动进入的电视模式不被关闭 |

退出：长按 Back（默认 2 秒，可在设置里调 1000–4000ms）→ 进度条走完后回到桌面模式；或在左侧导航选中「退出」按 OK。
单按 Back = 逐级返回（关抽屉 → 隐藏 OSD → 退出播放 → 返回上一屏）。

Xbox 模式检测走只读 Win32 API `api-ms-win-gaming-experience-l1-1-0`（`gamingexperience.h`）：先 `RegisterGamingFullScreenExperienceChangeNotification` 注册，再 `IsGamingFullScreenExperienceActive` 查询；系统通知线程回调经 Dispatcher 回到 UI 线程后才切换界面。查询/订阅不要求 MSIX 清单扩展或 LAF 授权；API 集不存在、功能不支持或注册失败时保持桌面/现有启动行为。离开 Xbox 模式时按「是否由 Xbox 自动进入」决定是否退出电视模式。

## 代码结构（`src/MiruPlay.Windows/Tv/`）

| 文件 | 职责 |
|---|---|
| `TvShellWindow.xaml(.cs)` | 无边框全屏壳：左侧导航（收起 72px / 焦点进入展开 200px）、屏幕路由、按键分发、长按退出、Toast、底部提示条、演示角标 |
| `TvInput.cs` | `TvInputAction` 归一化、`TvKeyMap` 预设（通用键盘 / MCE RC6 / Fire TV + 并集兜底）、`TvInputService`（350ms/90ms 连发、Back 长按 2s、KeyUp 清理） |
| `TvNavigator.cs` | 屏幕栈（Home 根，Back=pop）、焦点记忆（每屏一个 zone/index 字符串） |
| `TvFocus.cs` | 显式焦点模型：TvZone（水平/垂直/网格）+ TvScreenBase（方向移动、边界回调、焦点恢复），不依赖 WPF 空间导航，行为可单测 |
| `TvAppContext.cs` | 只读复用已配置 MLIP 来源（`MediaSourceRegistry.LoadCatalog`）、进度合并、首页行数据、搜索过滤；不新增/扫描/删除来源 |
| `TvTheme.xaml` + `TvCards.cs` | 10-foot 样式与海报/文本/剧集卡片（焦点环 + 1.06–1.08 缩放动画） |
| `Screens`（TvHomeScreen / TvLibraryScreen / TvDetailScreen / TvSearchScreen / TvSettingsScreen） | 首页（Hero + Continue/Recently added/Categories/All rows）、6×3 海报墙（边缘整页翻）、全幅 Backdrop 详情、屏幕键盘搜索、分组设置 |
| `TvPlayerScreen.cs` + `TvOsdWindow.xaml(.cs)` + `TvMpvHost.cs` | 播放页：libmpv 仍用 `--wid` 嵌入 `TvMpvHost` 子窗口；chrome 全部画在分层 OSD 窗口；OSD 状态机、抽屉、Back 分级、自动下一集 |
| `TvOsdModels.cs` | OSD 状态快照（时间码/缓冲/transport/chips/drawer/focus/status/error） |

## 播放页重建：分层 OSD 窗口

原桌面播放页把 chrome 塞进 `Popup`，因为 mpv 是原生 `HwndHost` 子窗口，WPF 无法直接叠加（airspace）。电视模式的实现：

1. **视频层不变**：`MpvPlayerLauncher` → `LibMpvPlaybackSession`，`--wid=<TvMpvHost.NativeHandle>`，`osc=no`、`input-default-bindings=no`、`input-vo-keyboard=no`。
2. **OSD 层**：`TvOsdWindow` 为 `AllowsTransparency + WindowStyle=None + Topmost + ShowActivated=false` 的无边框透明窗口，在 `SourceInitialized` 追加 `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_LAYERED`，因此**不抢焦点、鼠标穿透**，只负责绘制。构造函数必须传入 `TvShellWindow` 作为 `Owner`：无主的分层窗口不会加入虚拟桌面管理，切换桌面后仍会留在新桌面；成为壳窗口的从属窗口后，Windows 会随壳窗口一起 cloak / 恢复 OSD（`SyncGeometry` 的 `SWP_SHOWWINDOW` 也不会把它重新唤到别的桌面）。
3. **几何同步**：`SyncGeometry(host)` 读电视壳窗口的 `GetWindowRect`，按 DPI 换算成 DIP 后设置 OSD 窗口的 Left/Top/Width/Height，并用 `SetWindowPos(HWND_TOPMOST, SWP_NOACTIVATE)` 保证置顶；壳窗口 Resize/DPI 变化时重同步。
4. **输入仍在壳窗口**：遥控器按键由 `TvShellWindow.PreviewKeyDown` / `PreviewKeyUp` 接收；若焦点意外落到 mpv 子窗口，`TvMpvHost.WndProc` 会把 WM_KEYDOWN/WM_KEYUP 转给 `TvInputService`，保证全屏播放时按键不丢。
5. **OSD 状态机**：任意键呼出，3 秒无操作自动隐藏（暂停/抽屉打开/焦点在 OSD 内时不隐藏）；Back 逐级：关抽屉 → 隐藏 OSD → 退出播放；Menu 打开抽屉（字幕/音轨/倍速/信息）；方向键进入焦点模式后左右选按钮、上下换行；播放结束按设置自动下一集或返回详情。
6. **从「从头播放」语义**：`LibMpvPlaybackSession.StartAsync(..., forceStartPosition: true)` 显式写 `start=0`，避免 `startPositionMs=0` 被当成「未指定」而续播断点；「继续播放」显式传进度。桌面播放页默认参数不变，零回归。

## 单集多版本（播放源）选择

TV 详情页按季/集号把文件聚合成逻辑集卡片，交互与 Android TV 的 `EpisodeVersionDialog` 对齐：

- 单集有多个版本时，选中该集卡片按 OK 不直接播放默认版本，而是弹出**该集专属**的版本选择层（标题「第 N 集 · 选择播放版本」）。每一项显示文件名、所在目录（区分同文件名不同来源目录）、时长与已看进度；默认聚焦最近观看的版本（无观看记录时聚焦默认版本）。
  - WebDAV/RSS 等远端媒体路径是百分号编码的播放 URL：界面上的单集标题、版本文件名与所在目录在显示前只解码一次并去掉 query/fragment（`MediaDisplayText`），播放仍使用原始 `MediaPath`，不会改动实际请求 URL；本地与 UNC 路径保持字面文件名不变。
  - 同一显示规则覆盖电视播放页 OSD 顶部第二行（`TvPresentation.EpisodeLine`：`第 N 集 · 标题`）、播放信息抽屉的文件名，以及桌面播放页标题/版本抽屉；`Title` 本身带百分号编码时也只解码一次，编码的 `MediaPath` 保持原样供 libmpv 使用。
- 只有 1 个版本时直接播放；顶部「继续播放」保持 Android TV 行为，直接继续最近观看的版本，不额外弹窗；「从头播放」走默认版本。
- 选择层为模态：Back 关闭并把焦点还给打开它的剧集卡片，方向键不会从边缘跳到左侧导航栏。
- 所选版本进入 `TvPlayerScreen` 的 `MpvPlaybackQueue`；自动下一集和手动上一集/下一集按 `nearestTo` 规则优先选同一目录/命名的版本（与 Android `NextPlaybackSourceResolver` 一致），不会在下一集跳回默认版本。
- 剧集卡片的进度环/当前高亮取该逻辑集最近观看的版本，任一版本看完即显示已看。旧版顶部「版本」聚合入口（列出整部作品所有版本）已移除，改为单集内选择。
- 实际播放版本写入 `state.db` 的 `episode_played_version`（按逻辑集 ProgressKey 记录 MediaPath；WebDAV 代理路径也回传原始版本路径）。`PlaybackProgressProjection` 只在匹配的版本上投影共享进度，桌面与电视的「继续播放」和剧集卡片因此都会回到最近实际看过的版本；没有记录时保持默认版本，旧进度无需迁移。
- 总集数统计一律按逻辑集计算：`LibrarySeries.EpisodeCount` 按 `(Season, Number)` 分组去重，同一集的多个版本/文件只算 1 集；已完成集数按逻辑集内任一版本已看完计算。桌面库摘要、详情页、WebControl 与 TV 卡片/详情共用该口径。

## 样式约定（ControlTemplate 内的 TextBlock）

电视主题字典由 `TvTheme.Apply` 合并到窗口资源，**ControlTemplate 内的元素不会应用窗口级隐式 `TextBlock` 样式**（模板视觉树的隐式样式查找只到 Application/主题资源）。因此模板里的每个 `TextBlock` 都必须显式写 `Foreground`，不能依赖隐式样式，否则会继承 `Button.Foreground` 默认黑色，在深色背景上不可见（媒体库/首页海报标题曾因此全黑）。新增模板时请按此约定检查，并用 `grep '<TextBlock'` 逐条确认。

## 焦点

进入屏幕后不按额外键即显示焦点环：屏幕挂树时立即设置逻辑焦点，`TvScreenBase.ApplyFocus` 在 `Focus()` 失败时按 Loaded/Input 优先级重试，Shell 在屏幕布局完成后再补一次 `RefocusActive()`；子屏 Back 返回走同一套 `RestoreFocus` 路径。

## 新番（单入口双视图）

> 桌面端同步：`Controls/NewSeasonPage` 复用同一组服务（`TvBangumiCalendarService` / `AirRadarScheduleService` / `TvReleaseSeason`），以桌面 Fluent 布局在侧边栏提供「新番」入口：周切换为上一周/下一周/本周按钮并保留区间文字，季番用「播出季」下拉框选择季节，时间表卡片按星期换行排列；回到桌面详情返回时保留当前页签与所选季节。

侧边栏只有一项「新番」，顶部两个 mode tab（←→ 切换）：
- **时间表**（默认）：Bangumi 公开日历（`https://api.bgm.tv/calendar`）的上周/本周/下周视图，按周一起算、每天一行海报；未来开播日期晚于当周周末的作品过滤；今天高亮；点击按 Bangumi id 匹配本地库，命中进详情，否则 toast「未在媒体库中」。内存 + `%LOCALAPPDATA%/MiruPlay/cache/bangumi-calendar.json` 缓存 1 小时，离线用过期缓存并提示，OK 重试；网络走现有 `OutboundHttpProxy` 代理配置。
- **季番**：本地库 `AirDate` 两级分组：季（Android 语义 1/4/7/9 月桶，年降序→季月降序）→ 更新星期（周一…周日，未知最后）。`TvReleaseSeason` 只做新番分组、不改桌面 `LibraryOrganization` 的排序（桌面新番页同样复用此分组）；同日按标题升序，无日期归「未识别播出日期」。海报解码在后台线程完成，避免 S: 图库阻塞 UI。

两视图复用 `TvPosterCardStyle`：标题/副标题宽度绑定 PosterWidth（长标题省略号、不压邻卡）、卡片固定宽度、日期与标题留 5px 间距；时间表小卡标题字号 15、单/双行固定高度；缺图显示底色占位；横向行末尾留 padding。

已知限制：Bangumi 官方日历/条目数据不提供放送具体时间（只有星期/日期），因此时间表只到「周几 + 日期」粒度，未接入任何第三方时间后端。

## 手柄输入

电视模式支持 XInput（Xbox 系）与 SDL3（DualSense/DualShock/Switch Pro/8BitDo 等 HID 手柄）两种后端，SDL3 优先、XInput 兜底；映射/设置/支持矩阵见 [tv-gamepad.md](tv-gamepad.md)。`--tv-pad-demo` 可在无实体手柄时演示。

## 输入映射（默认并集，可在设置切换预设）

| 动作 | 通用键盘 | MCE RC6 | 其他 |
|---|---|---|---|
| 方向 / OK | ↑↓←→ / Enter、Space | 方向 / OK | Fire TV 方向环 |
| Back | Esc / Backspace | BrowserBack / Esc | 蓝牙遥控返回 |
| Home / Menu | Home / M | BrowserHome / M | — |
| 播放暂停 | MediaPlayPause / P / K | MediaPlayPause | — |
| 快退/快进 | Shift+←/→、J/L | —（播放页内 ←→ 调 OSD） | — |
| 上一/下一集 | MediaPrevious/Next | 上一曲/下一曲 | — |
| 音量 | VolumeUp/Down/Mute | 同左 | 默认交给系统/功放 |

## 已知限制（本版如实记录）

1. **启动加载耗时**：电视模式直接复用用户已配置的 MLIP 来源（本机为 `S:\动漫`，CloudDrive2 的 CloudFS 云盘）。实测读取 `library.db` + 抽取海报 artwork pack 到本地缓存约 **19.3 秒**（339 部 / 8183 集）。原因在 CloudFS 上读取 MLIP 数据库与 artwork pack，而不是扫描或元数据请求（电视模式**从不触发扫描**）。后续可做本地 catalog 快照 + 后台刷新（本次未做）。
2. **手机遥控页 /remote**：未实现（P1 未完成），搜索中文仍依赖实体键盘或后续手机输入；屏幕键盘只覆盖 ASCII。
3. **收藏**：详情页「收藏」按钮目前只切换本机显示状态，未写 Bangumi 收藏（需要令牌与在线的 Bangumi 写接口）。
4. **焦点音效**：设置项保留，但本版未播放音效（P2）。
5. **遥控器诊断页**：未实现独立页面；`--tv-demo` 角标 + 设置里的按键诊断提示用于验键（P2）。
6. **多显示器/4K**：当前固定主屏全屏（`SystemParameters.PrimaryScreenWidth/Height`），未做显示器选择与 4K 缩放档位。
7. **音乐库**：电视模式未映射音乐（Android 的音乐页为二期）。
8. **桌面播放页**：保持原有 Popup chrome 不变（零回归），电视播放页是独立实现；`PlaybackSessionController` 抽取只落在电视侧（TvPlayerScreen），未反哺桌面页。

## 验证

- 单元/冒烟测试：`tests/MiruPlay.Windows.Tests/Tv*Tests.cs`（TvNavigator / TvKeyMap / TvInputService / TvZone / TvPresentation / TvSettingsStore / TvShellSmoke / TvDetailVersionChoice / TvEpisodeVersions），以及 `LibMpvPlaybackSessionTests` 中「从头播放 vs 续播」三条用例、`MpvPlaybackCoreTests` 中版本队列与相邻集保持所选版本的用例。
- 手工/证据：`artifacts/miruplay-tv-mode/demo/` 截图 + `tv-mode-demo.mp4`（72.5s，真实 MLIP 视频 + 大号按键角标）。
- 全量：`dotnet test`、`dotnet build -c Release`、`node tools/i18n/build.js --check`。
