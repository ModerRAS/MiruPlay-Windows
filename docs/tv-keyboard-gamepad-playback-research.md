# 播放器键盘与手柄快捷操作：公开资料对照与 MiruPlay 设计建议

调研日期：2026-12-19。目的：核对主流播放器怎样同时兼顾“看片时一眼就会的直达键”和“唤出 OSD 后能导航菜单”，为 MiruPlay TV 的键盘/手柄/遥控路径提供依据。以下外部行为均来自公开官方源码、官方帮助/论坛帖；**不代表 MiruPlay 已经实现，也未经实体手柄/电视实测**。

## 1. 对照总表

| 产品/输入 | 主播放面持有输入时 | OSD/菜单可见或控件持有输入时 | 证据与限定 |
| --- | --- | --- | --- |
| **mpv 键盘** | 默认 `RIGHT/LEFT seek ±5s`、`UP/DOWN ±60s`；`Shift+方向 = ±1s/±5s exact`；`PGUP/PGDN` 章节；媒体 `REWIND/FORWARD ±60s`；Space/p 暂停 | 默认键位没有“OSC 出现后方向键改焦点导航”；OSC 是显示层，命令照常执行 | [固定提交的官方 input.conf](https://github.com/mpv-player/mpv/blob/af46702b0501c33c3affee36bd0b2ea871528b83/etc/input.conf)。默认 `j/J` 切字幕，`l/L` A-B loop，`k` 未绑定，不要误写为 YouTube J/K/L。 |
| **VLC 3.0 键盘** | 官方常用键：Shift+左右后退/前进（全局热键）；Space 播放暂停，+/− 加速减速，= 正常速度，n/p 上/下一项，f 全屏，Esc 退全屏 | 裸左右在源码里是 NAV；源码有 extra-short/short/medium/long jump 键配置。菜单获焦谁消费未核实 | [VLC 3.0 官方 Hotkeys](https://docs.videolan.me/vlc-user/desktop/3.0/en/basic/hotkeys.html)、[3.0.x libvlc-module.c](https://github.com/videolan/vlc/blob/3.0.x/src/libvlc-module.c)。四档确切秒数和 Windows 重绑界面未核实。 |
| **YouTube 网页键盘** | `j/l` 在播放器里 ±10s；`k` 暂停/播放；媒体键；`f` 全屏、`m` 静音；Shift+N/P 下一/上一个 | 同一键按焦点分层：Space 在按钮获焦时激活按钮、在进度条选中时暂停；左右仅在**进度条选中**时 ±5s，上下在进度条上调音量 ±5%；数字1–9跳百分比。须先点视频再快捷键；`Shift+?` 打开快捷键表，按钮有 tooltip | [YouTube 官方帮助](https://support.google.com/youtube/answer/7631406?hl=en)。页面含界面实验/恢复旧版提示；电视遥控键位、重复行为、能否自定义未核实。 |
| **Kodi 手柄（官方 master 默认表）** | `<FullscreenVideo>`：Dpad 左/右 `StepBack/Forward` 分档 seek（默认前/后阶梯 10/30/60/180/300/600秒）；Dpad 上/下章节优先否则大跳；左摇杆左右模拟 seek；LT/RT、LB/RB 是 AnalogRewind/FastForward **播速加速，不是 seek**；A Pause、X/Guide OSD、Y 全屏、Start Info、左摇杆键字幕 | 独立 `<VideoOSD>`：B Close，Dpad 回到全局 Up/Down/Left/Right 焦点导航，A Select；X ContextMenu；Y FullScreen；LT/RT、LB/RB 变滚动；右摇杆音量。全局兜底还导致 Back→Home、右摇杆键截图/关机等副作用 | [joystick.xml](https://raw.githubusercontent.com/xbmc/xbmc/master/system/keymaps/joystick.xml)、[keyboard.xml](https://raw.githubusercontent.com/xbmc/xbmc/master/system/keymaps/keyboard.xml)、[SeekHandler.cpp](https://raw.githubusercontent.com/xbmc/xbmc/master/xbmc/SeekHandler.cpp)。master源码**不是 release tag、未实机**；wiki HOW-TO较旧，只当官方解释。 |
| **Plex for Xbox（经典 5.x）** | 2015–2018 官方旧映射：OSD 隐藏时 Dpad ←后10s/→前30s/↑+10min/↓−10min，X立即播放，A唤OSD或确认；OSD显示方向键焦点导航，LB/RB曾用于倍速 | 2020 重写后 [#78](https://forums.plex.tv/t/plex-for-xbox/85265/78)：扳机改章节/切歌、LB/RB改 source/season 标签；[#94](https://forums.plex.tv/t/plex-for-xbox/85265/94) 肩键翻页；[#87](https://forums.plex.tv/t/plex-for-xbox/85265/87) 上一集/下一集与频道键在OSD可见时仍生效；[#159](https://forums.plex.tv/t/plex-for-xbox/85265/159) Back 先收上下文Skip按钮 | [旧官方映射](https://support.plex.tv/articles/206940077-xbox-one-controller-mapping/)与[现役维护帖 #177 v2.149.0/5.94.1](https://forums.plex.tv/t/plex-for-xbox/85265/177)有代差；精确现役键位/步长不可靠，只能借鉴分层原则。Y/Start/摇杆官方未说明。 |
| **Plex HTPC（键盘，非 Xbox）** | 官方 Input Maps 列动作：`seek_backward`/`seek_forward` 各10s，`step_backward`/`step_forward` 到章节停靠点（无章节±10min），`skip_previous`/`skip_next`、`play_pause`、`back`、`cycle_subtitles/audio`；可 JSON 自定义 | 该支持页未给默认键位，未找到 Plex for Windows 默认表 | [Plex HTPC Input Maps](https://support.plex.tv/articles/plex-htpc-input-maps/)。可借鉴动作命名：短seek与大章节跳分开。 |

补充：Plex 官方公开的播放反馈证据仍有效：轻量 seek 后 OSD 约2秒（[#92](https://forums.plex.tv/t/plex-for-xbox/85265/92)）；seek不落片尾最后5秒（[#89](https://forums.plex.tv/t/plex-for-xbox/85265/89)）；章节开始2秒内回退去上一章（[#92](https://forums.plex.tv/t/plex-for-xbox/85265/92)）；速度在设置里七档（[官方 Speed Controls](https://support.plex.tv/articles/video-playback-speed-controls/)），不是现役手柄循环键。Kodi 的 750ms seek delay 是其合并连点/爬升阶梯的做法，**不能当作通用好体验**；单次点按等750ms才动在 MiruPlay 上不合理。

## 2. 研究后的产品判断

### 2.1 该抄的是“输入上下文”，不是某家全套键表

- 主流不统一：mpv 的上下是分钟 seek，YouTube 的上下在进度条上却是音量；mpv 的 J/K/L 与 YouTube 完全不同；Kodi 扳机是倍速，旧 Plex 扳机后来是章节跳。**不能拼一张“谁都有”的万能表**，必须写 MiruPlay 自己的最终口径并在按需帮助里展示。
- 稳定共识是分层：**主播放画面持有输入时**，常用方向/专用键应直达传输；**控件/菜单可见并持有焦点时**，方向/确认/返回归焦点导航；模态层先吃掉自己的键。OSD 自动显现只是视觉提示，不应偷偷让裸方向键失灵；用户主动唤出焦点层或打开抽屉才切换导航，最清楚。
- 返回键优先级继续用 MiruPlay 现有原则：抽屉→隐藏焦点层/OSD→再显式退出播放。不学 Kodi 的 B 直接 Stop、Back 落 Home 或全屏切换的副作用。
- 长按/重复：首按立即生效，连续/长按只合并到最新目标，不积压几十个 seek；可随连续次数升级步长，但不要先等迟滞窗口才动，也不要在轻量 seek 上弹出大段提示。
- 可发现性：不在常驻 HUD 写字墙；提供按需快捷键表（如 `Shift+?` 或帮助键/设置页），悬停桌面按钮保留 tooltip；TV 两侧分键盘/手柄两张简明键图，说明当前画面/焦点层。不要做无人知道的隐藏键。

### 2.2 对 MiruPlay 当前实现的核查

- MiruPlay TV **已经有**直达键：键盘 `J/L`→SeekBack/Forward（±10s），`K/P/MediaPlayPause`→播放暂停，`C`字幕、`B`音轨（注意桌面 B 常是返回/Back，TV 中这是内部键需用户可知）、`I`信息、`- / +`降/升倍速，媒体键上下一集；手柄 `LT/RT`→SeekBack/Forward、右摇杆左右→seek、`A`确认、`Start`播放暂停、`X`菜单、`Y`信息、`LB/RB`上一集/下一集、`B`返回（长按退TV）。
- 但在这轮演示里我们只输入了方向键/Enter/Esc，没演示这些键，造成“前进后退只能选按钮”的印象；现实代码中仍有真正的缺口：`TvPlayerScreen.HandleAction` 对裸方向键在 OSD 隐藏或未进入焦点模式时**一律只唤出 OSD 并聚焦主键**，所以键盘左右/手柄 Dpad左右无法直接 seek；只有 J/L、Shift+左右、扳机和右摇杆能绕过。这与 mpv、Kodi、Plex旧表“隐藏即直达”的核心便利不一致。

### 2.3 用户确认并已实施的明确契约（2026-12-19）

> 实施补充：按用户确认，直接态和焦点态采用下表；抽屉打开时最终选择更严格的边界——`SeekBack/SeekForward` 动作全部暂时不穿透（包括 `J/L`、Shift+方向、手柄扳机/摇杆），关闭抽屉后恢复。`↑/↓` 在直接态仍只唤出焦点层，不改成大跳。以下保留提案原文以对照决定。

| 上下文 | 键盘/遥控键 | 手柄（当前 XInput 布局） | 行为 |
| --- | --- | --- | --- |
| **直接播放态**：OSD 隐藏，或只有自动显示的环境 OSD/短暂数值反馈、没有焦点环 | 裸 `←/→` = ±10s；`J/L`、`Shift+←/→` 同样直达；连续按立即重复/合并 | Dpad 左/右、左摇杆左右沿用方向动作→同样 ±10s；右摇杆左右与 LT/RT 继续直达 seek | 首次按下立即 seek；短数值 toast（`-10 秒`/`+10 秒`），仅环境 OSD，不进入焦点模式；长按可沿用现有节流并考虑升级步长，首按不等待 |
| 同一直接态 | `↑/↓` 唤出环境 OSD 并进入焦点模式，落主播放键；`K/P/MediaPlayPause`、Space（无按钮焦点时）播放暂停；媒体上/下一集；C字幕、I信息等继续 | Dpad 上/下、左摇杆上下→进入焦点层落主键；A/Start 播放暂停；LB/RB 上/下一集；X菜单、Y信息 | 给“想点按钮/选项”的用户明确入口；不把上下偷偷做成±60s/章节跳，因为 MiruPlay 当前没有可靠章节跳模型，混用会难预测 |
| **焦点导航态**：用户已唤出焦点环，或抽屉打开 | 四向移动焦点；Enter/Space确认；Esc返回上一层；`J/L` 等专用直达键仍可直接 seek（抽屉打开时是否也生效需明确；建议保留媒体直达、不让 Dpad 泄露为 seek） | Dpad/左摇杆移动、A确认、B逐层关闭；LT/RT/右摇杆仍可直达 seek（或抽屉打开时暂时停用，避免在设置菜单背景中意外跳片） | 焦点可见时，左右键不能又移动焦点又seek；OSD可见并不自动等于焦点模式。返回先关抽屉→再隐藏焦点环/OSD→最后才退出播放 |
| **错误/结束/启动** | 继承当前：错误时 Enter重试、Esc退出；不抢文本输入 | 同左，B返回/退出，A重试 | 不让快捷键绕过错误状态 |

**特别选项：**若希望更像 Kodi/Plex 主机，↑/↓在直接态也可设为大幅 seek（例如 ±60s，或未来章节），另用 `X/View` 或长按/其它键唤 OSD。但不建议同时让 ↑/↓既唤焦点又大跳。对 MiruPlay 现有结构，首版推荐上表：**只有左/右和专用传输键直达，上/下安全唤回主播放焦点**；手柄扳机/右摇杆继续做直达seek，不照搬 Kodi 扳机倍速或 Plex 旧扳机章节。

## 3. 已完成的演示与验证

- 已按确认改动落地：[TvPlayerInteraction.cs](../src/MiruPlay.Windows/Tv/TvPlayerInteraction.cs) 的 `RouteDirection` 明确直接态/焦点态，[TvPlayerScreen.cs](../src/MiruPlay.Windows/Tv/TvPlayerScreen.cs) 使用同一路由分派；[TvPlayerInteractionTests.cs](../tests/MiruPlay.Windows.Tests/TvPlayerInteractionTests.cs) 覆盖直接态 OSD 隐/显、焦点态、异常状态、参数校验；既有抽屉/焦点测试继续通过。
- 新成片 `artifacts/tv-playback-ux-demo/tv-playback-ux-demo.mp4` 为 30.90 秒、1920×1080、30 fps、无后期慢放/无字幕的实时键盘实录：OSD 隐藏时按 `→` 立刻出现 `+10 秒` 与环境 OSD（仍是青色填充主键、无焦点环）；`←` 在环境 OSD 可见时仍直达；`Shift+→` 是不移动焦点环的专用键；`↑` 才唤出焦点环，之后 `→` 只移环到 +10 按钮、`Enter` 才跳转；焦点可见时再按 `Shift+→` 仍直达而环不动；`Back` 收层；`Space` 在隐藏时暂停/继续；末尾再次隐藏态 `←` 直达，`Back` 回首页。
- 实拍未演示 `J/L` 字母键：本机中文 IME 会拦截合成字母输入，成片只使用可稳定实录的方向/Shift+方向/Enter/Space/Back；`J/L` 的键映射、共享 SeekBack/Forward 路由与抽屉抑制由代码与测试覆盖。
- 验证：TV 聚焦 **196/196**、全量 **841/841（0 skipped）**（与上游 OSD owner 修复合并后）、Release 0 警告 0 错误；成片927帧解码0错误，最高平均亮度102.335/255无亮帧。
- **仍未实机验证手柄**：Dpad/左摇杆走同一方向动作路由，LT/RT/右摇杆走同一 SeekBack/Forward 动作；现有 XInput 服务和单测不等于实体手柄体验。成片没有伪称手柄实录。

## 4. 仍未核实

- Microsoft Xbox 官方现役媒体遥控/手柄键表、Jellyfin 官方手柄键位、MPC-BE 一手默认键盘表；Plex for Xbox 5.94.1 逐键现役映射、Y/Start/摇杆、自动隐藏秒数与暂停动画；VLC 菜单焦点时按键截获；YouTube 电视版遥控键位。未核实内容不写成事实。
