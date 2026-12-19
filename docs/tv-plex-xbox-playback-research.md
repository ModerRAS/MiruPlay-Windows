# Plex for Xbox 播放界面操作逻辑：公开资料调研

调研日期：2026-12-19。由子代理 `plex-xbox-research` 检索公开网页资料；没有 Xbox 实机、没有登录测试。以下把证据与推论分开。

## 版本前提

公开可见的 Plex for Xbox 仍沿经典 5.x 客户端线：[官方发布帖最新 v2.149.0 / client v5.94.1（2026-03-08）](https://forums.plex.tv/t/plex-for-xbox/85265/177)，2026-11 还有用户报告 [Xbox Series S 上的 5.94.1](https://forums.plex.tv/t/946338/2)。它不是 Plex 2025–2026 的 “New Plex Experience”；[Settings: Xbox](https://support.plex.tv/articles/115002845013-settings-xbox/) 的 “Preview the new Plex experience” 是否仍服务、默认用哪套界面，未实机核实。**不要用 Android TV / Apple TV / Roku / 新移动端的界面反推 Xbox。**

## 公开资料能确认的行为

### 1. 播放 HUD

- HUD 是控件的叠加层，有明确的显示/隐藏状态。官方更新记录多次处理 OSD/player controls 的隐藏态；[#92](https://forums.plex.tv/t/plex-for-xbox/85265/92) 提到轻量 seek 后 OSD 只显示约 2 秒。
- [官方 #117](https://forums.plex.tv/t/plex-for-xbox/85265/117)、[#82](https://forums.plex.tv/t/plex-for-xbox/85265/82)、[#47](https://forums.plex.tv/t/plex-for-xbox/85265/47)、[#58](https://forums.plex.tv/t/plex-for-xbox/85265/58)：标题、已播/剩余/结束时间、进度条；后续有章节标题/时间（[#81](https://forums.plex.tv/t/plex-for-xbox/85265/81)）与章节缩略图（[#95](https://forums.plex.tv/t/plex-for-xbox/85265/95)）。
- [官方 #37](https://forums.plex.tv/t/plex-for-xbox/85265/37)、[#143](https://forums.plex.tv/t/plex-for-xbox/85265/143)：拖动 seek 预览可用时显示缩略图。
- 缓冲反馈：简化指示器、延后出现，避免一卡顿就闪（[官方 #85](https://forums.plex.tv/t/plex-for-xbox/85265/85)）。掉帧等播放统计放在单独的 playback info/stats overlay（[官方 #97](https://forums.plex.tv/t/plex-for-xbox/85265/97)），不混进普通 HUD。
- 官方未给出足够可靠的正常播放自动隐藏秒数、淡入淡出曲线或暂停中央动画；不应编造。

### 2. 输入分层：隐藏态执行传输，可见态走焦点

[Xbox One Controller Mapping](https://support.plex.tv/articles/206940077-xbox-one-controller-mapping/) 给出的旧版规则是：

| 层 | 公开文档里的方向/按钮含义 |
| --- | --- |
| OSD 隐藏 | ←后退 10 秒、→前进 30 秒、↑向前 10 分钟、↓向后 10 分钟；X 立即播放/恢复。 |
| OSD 显示 | 方向键移动焦点、A 选择/唤出 OSD、B 停止或返回；View 回主页。旧文档列 LB/RB 为快退/快进倍率。 |

**这份映射页面较旧，不能当作 5.94.1 现役逐键表。**2020 重写说明：[#78](https://forums.plex.tv/t/plex-for-xbox/85265/78) 将扳机键改为章节跳过/音乐切歌、LB/RB 改为快速切 source/season 标签；[#94](https://forums.plex.tv/t/plex-for-xbox/85265/94) 肩键用于翻页。旧版预览用户反馈还称 Media Remote 的 FF 键改成 Skip，方向键承担跳过（[新 Xbox app 预览 #120](https://forums.plex.tv/t/new-xbox-one-app-preview/620488/120)）。能据此保留的设计逻辑是**隐藏态控制播放、可见态方向键控制焦点，不同层不抢同一输入**；精确键位不要照抄旧表。

[官方 #87](https://forums.plex.tv/t/plex-for-xbox/85265/87) 还记录 OSD 可见时 Skip Previous/Next 与频道键仍可生效，说明媒体直达键不必被 OSD 全部吞掉。步长是否可配置没有 Xbox 官方依据，不把其它平台的用户说法当作 Xbox 事实。

### 3. 选项与播放设置

- 字幕字号/颜色/位置、字幕延迟、音轨/字幕、章节与剧集信息、播放速度等放在播放设置/播放内菜单：[#78](https://forums.plex.tv/t/plex-for-xbox/85265/78)、[#90](https://forums.plex.tv/t/plex-for-xbox/85265/90)、[#105](https://forums.plex.tv/t/plex-for-xbox/85265/105)。
- 上下文禁用：字幕已烧录进画面时隐藏字幕延迟项（[#130](https://forums.plex.tv/t/plex-for-xbox/85265/130)）。
- [Video Playback Speed Controls](https://support.plex.tv/articles/video-playback-speed-controls/) 明确 Xbox v5.80+ 支持播放速度；在 playback settings 里选 0.5x、0.75x、1x、1.25x、1.5x、1.75x、2x，同一播放会话/队列保持，需 Plex Pass。它是设置项，不是旧文档里的肩键循环。

### 4. 上下文跳过、返回优先级、Post Play

- Skip Intro 是 2020 重写版新增（[官方 #76](https://forums.plex.tv/t/plex-for-xbox/85265/76)）；还有 Skip Ads、Skip Credits。
- [官方 #149](https://forums.plex.tv/t/plex-for-xbox/85265/149)（2023-07）：触发最后一个 Skip Credits 标记时进入 Post Play；[Credits Detection](https://support.plex.tv/articles/credits-detection/) 说明 Skip Credits 可跳到片尾结束处。
- [官方 #159](https://forums.plex.tv/t/plex-for-xbox/85265/159)（2023-11）：当 Skip Intro / Skip Ads / Skip Credits 按钮显示时，按 Back 先收起该上下文按钮，而不是退出播放。
- [Settings: Xbox](https://support.plex.tv/articles/115002845013-settings-xbox/)：Post Play 的 up-next 可自动倒计时播放也可关闭。倒计时秒数、布局与初始焦点未核实。重叠层不继承旧 OSD 是官方历史修复点（旧版 [#36](https://forums.plex.tv/t/plex-for-xbox/85265/36)）。

### 5. Seek 边界与焦点恢复的官方修复

- seek 不落进最后 5 秒（[#89](https://forums.plex.tv/t/plex-for-xbox/85265/89)）；当前播放处于章节开始后 2 秒内，回退理解为上一章（[#92](https://forums.plex.tv/t/plex-for-xbox/85265/92)）。这些是 Plex 产品取舍，不是通用规范。
- 旧版可聚焦进度条精调；新版 5.x 是否保留无可靠现行资料，标为不确定。
- 自动播下一集返回后焦点落对剧集（[#96](https://forums.plex.tv/t/plex-for-xbox/85265/96)）、关屏保/Post Play 重播后恢复焦点（旧版 [#17](https://forums.plex.tv/t/plex-for-xbox/85265/17)、[#18](https://forums.plex.tv/t/plex-for-xbox/85265/18)）。关闭播放设置后精确落回哪个按钮未核实。

## 对 MiruPlay Windows TV 的启发（建议，不等于已实施）

1. **返回键按层处理。** 先关最顶层的选择抽屉/播放设置或可 dismissing 的上下文提示，再隐藏 OSD，最后才退出播放。Plex 的 #159 是强证据：临时上下文层不应因 Back 直接终止会话。MiruPlay 已实现抽屉→原焦点→隐藏→离开的主干；后续若加 Skip Intro/Credits 按钮，应并入同一最上层优先级，而不是另抢全局 Back。
2. **上下文按钮非模态。** Skip Intro/Ads/Credits 只在片源确有可跳区间时出现，不常驻、不把唯一焦点从主播放键抢走；片尾可把继续下一集做成独立 Post Play 状态，退出时整层清理，不让旧 OSD 残留。MiruPlay 当前没有据此新增该功能，这是候选后续项。
3. **粗调与精调可以并存，但不必照抄旧的不对称。** Plex 旧映射 ←10s/→30s 且上下大跨度；MiruPlay 这轮用对称±10秒更可预测。后续若做时间轴精调，可显示章节/预览缩略图，并保留可配置步长，不复制 Plex 的最后5秒或2秒章节特例除非产品单独决定。
4. **选项只在用户打开后出现，按其当前上下文剪裁。** 速度七档等已是抽屉；无效项可隐藏（如烧录字幕无 offset）。关闭把焦点还给打开它的控件。当前 MiruPlay 默认聚焦真实当前项、✓ 与焦点分开、Back 恢复调用控件，方向与 Plex 良好实践一致。
5. **反馈短、非关键信息后置。** Plex 的轻量 seek OSD约2秒、缓冲延后、技术统计独立叠层都支持：正常 HUD 只留走向/状态/少量数值，解码参数之类信息收进用户主动打开的信息抽屉；不把说明文字铺在播放画面。MiruPlay 已按此把最终成片改为纯界面实时实录，去掉了说明字幕/文字卡与暂停文字牌。

**不照搬：** 旧 Xbox 键位、把不同平台行为当 Xbox 证据、在无依据时写死自动隐藏秒数/暂停动画/精确 Post Play 倒计时。
