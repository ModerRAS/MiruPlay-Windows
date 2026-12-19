# MiruPlay × 芝杜音乐播放器：功能与 UI/UX 差异审计

> 审计日期：2026-12-19　｜　对象：MiruPlay Windows 当前 TV 音乐实现 + 既有桌面本地音乐模块；芝杜 Z9X 内置音乐播放器 7.2.25
> 证据：当前未提交代码、已交付实机演示成片、芝杜 APK 定向反编译、Claw 留存的真机抓帧。证据边界见文末。

> **交付后注（晚于本次审计）**：下面的“当前状态”和差距表保留为审计时的基线，不是最终交付范围。后续 MiruPlay Bridge 0.2.0 / TV 音乐界面已补上真实进度条（±5 秒预览后确认）、四种播放模式、账号喜欢、网易云应用内音量、计时歌词与翻译抽屉、完整队列抽屉（封面、当前曲高亮、分页）、日推/歌单/搜索的封面行与正在播放标记、歌单本地筛选，并修复窗口失焦后桥被销毁的问题。网易云仍是唯一音源与播放引擎；中文输入法、歌单编辑、评论、本地高保真库、音频输出/DSP/EQ、硬件 DAC 仍未实现，因此差距结论中“从单源遥控器到完整本地音乐播放器”的部分依然成立。最新行为与测试见 `integrations/netease-betterncm-miruplay/README.md`。

## 先给结论

**不是“少几个按钮”，而是产品完成度不在一个层级。** 芝杜已经是一台完整音乐中心：本地库、网络源、多级浏览、搜索、收藏与歌单、播放队列、歌词、DSP/EQ、音频输出和整套偏好设置都在同一个产品里。MiruPlay 现在是一套**视觉完成度不错、但能力很窄的单源遥控界面**：网易云负责真正的播放，我们主要只做了“看当前状态 + 日推/歌单/搜索里选歌 + 播放/暂停/切歌/跳队”。现有桌面本地音乐窗口也只是“选目录、列专辑、播专辑/单曲”的早期工具，不能补上这个差距。

同时，MiruPlay 并非一无是处：**播放真实性、权威状态、焦点可解释性、自动沉浸、物理键盘输入和克制的视觉系统是真实的优点**。正确的下一步不是把 MiruPlay 做成芝杜的仿制皮肤，也不是追 XLR/DAC 硬件菜单；而是先补成合格的日常音乐播放器，再决定本地高保真是否是第二条产品线。

| 观察量 | 芝杜音乐播放器 7.2.25 | MiruPlay 当前状态 |
| --- | --- | --- |
| 产品定位 | 内置本地音乐库 + 在线音乐/串流入口 + 音频处理与设置的一体化音乐播放器 | 同一台 PC 上网易云桌面客户端的 TV 语义控制与只读目录浏览器 |
| 已确认的原生界面规模 | 原生 audio/player/EQ 范围有 42 个 Activity 声明（2 个新音乐 UI、27 个播放器/媒体相关、13 个 EQ 相关；含设置、导入、提示等辅助页，不是 42 个独立功能） | TV 音乐界面 624 行，9 个视图状态（7 个内容页 + Loading/Error）；桥客户端 245 行 |
| 后端动作面 | 本地扫描/标签/封面、播放与队列、收藏/歌单、M3U 导入导出、歌词、音频输出/DSP、设置持久化等 | 10 个 RPC：5 个播控/入队，5 个读目录/队列；没有 seek、音量、模式写入、收藏或歌单编辑 |
| 强项 | 功能广度、资料库、专业音频控制、歌词/可视化、可配置性 | 现代深色大屏视觉、真实官方引擎、媒体键不依赖焦点、自动沉浸、加载/错误反馈、输入隐私边界 |
| 最大的短板 | 信息与菜单密集，部分图标没有文字；部分能力与界面入口依硬件、固件和接入服务变化 | 能力薄、内容少、Now Playing 没有“可继续操作”的深度；另发现一个窗口失焦会永久断开桥的控制生命周期缺陷 |

## 1. 功能差异总表

图例：**● 已确认实现**（代码/资源/实机证据）；**◐ 有但范围有限**；**— 当前没有或未暴露**。芝杜栏的“已确认”包含 APK 代码与资源确证；依赖具体机型接口、特定在线服务的部分不能视为 Z9X 上逐项实测可用。

| 能力域 | 芝杜音乐播放器 | MiruPlay 当前实现 | 差距判断 |
| --- | --- | --- | --- |
| **音源与入库** | ● 本地音乐扫描与播放；SMB/UPnP/WebDAV/FTP 等网络入口、网盘与在线音乐服务的集成。APK 还集成多个第三方音乐服务门户。 | ◐ TV 只连接**本机、已登录的网易云桌面版**，经 BetterNCM 桥取得日推、账号歌单、单曲搜索与播放控制。桌面本地库仅扫描 8 种扩展名和基础 CUE，不读内嵌标签/封面。 | 芝杜是“多源入库”；我们是“单源控制”。桌面本地功能目前只是雏形。 |
| **资料库与浏览** | ● 首页有持久搜索框、正在播放卡、本地内容卡；进入音乐库有 9 个文字导航：我的、专辑、艺术家、单曲、流派、年代、作曲家、播放列表、库；另有来源、专辑/艺术家/作曲家/流派/年代/收藏/最近播放等详情页。 | ◐ 音乐主页只有当前播放（有歌时）+ 每日推荐 + 我的歌单 + 搜索歌曲；歌单有封面网格，日推/歌单详情/搜索结果是文字行。桌面音乐库只有“源下拉框 + 专辑列表 + 曲目列表 + 播放所选/播放专辑”。 | 缺艺术家、专辑、流派、年代、最近播放、本地收藏等整个浏览层。 |
| **找歌与推荐** | ● 首页可直达搜索；原生搜索支持按内容类型分栏，代码中有单曲、艺术家、专辑、歌单、文件、作曲家、作品、播客、电台、声音等片段，实际标签随接入平台而变；有搜索历史。在线内容由各平台模块提供。 | ◐ 每日推荐 31 首、账号歌单（含收藏/创建，代码最多拉 12×100 条）、歌单内部分页、网易云单曲搜索。没有最近播放、常听/喜欢的聚合首页，没有专辑/艺人详情。 | 有最小发现入口，但没有“音乐资料库”的内容深度。 |
| **搜索与输入** | ● 常驻搜索入口和独立搜索页，有清除、历史与平台筛选。存在屏幕键盘/遥控交互，但具体文本输入法、语音可用性未在本次实机验证。 | ◐ 专用全屏搜索页 + 屏幕 QWERTY + 实体键盘直接输入，能输入英文、数字、空格；结果为单曲，30 条一页可加载更多。**当前代码不接受中文/IME、标点、大写或粘贴**。 | 英文演示可用，中文曲库的真实可用性仍不合格；也缺分类结果、历史和关联导航。 |
| **Now Playing 与基础播放** | ● 大封面/占位封面、标题、专辑/来源、格式/采样率/位深/码率徽章、实际输出链路（如 PCM 48 kHz）；进度、时间、上一首/播放暂停/下一首；支持进度条 seek；有收藏、队列、歌词、音效、流选择、评论/评分等可用性随来源变化的按钮。 | ◐ 大封面 + 模糊背景、状态、标题、艺人、专辑/来源、进度与时长、上一首/播放暂停/下一首/队列。真实播放/暂停和切歌由网易云执行；进度只读，不能拖拽或快进；没有收藏、标签、更多菜单。 | 我们的“主屏”只有传输控制和队列，缺一半以上的实际播放页工作。 |
| **播放顺序与行为** | ● 四态循环：列表循环 → 单曲循环 → 随机 → 顺序播放。另有 ReplayGain Off/Track/Album、专辑/文件夹/歌单顺序播放时的继续策略、开机自动播放、起播跳转播放页、后台媒体键响应等设置（ReplayGain 适用来源有限）。 | — 网易云的播放模式字段虽到达桥快照，但界面既不显示也不修改；没有随机、单曲/列表循环、ReplayGain、续播偏好等呈现。 | 用户无法从大屏知道或控制“下一首按什么规则来”。 |
| **播放队列** | ● 独立队列抽屉/窗口与分页标签：当前、已播放、即将播放；支持点击切歌；资源和布局明确有长按拖动排序、移除、清空、将队列添加至播放列表等入口（未逐项实机操作）。 | ◐ 可打开右侧抽屉，从当前索引前 3 首起读取一页最多 60 首，高亮当前曲，按 OK 在官方队列内跳播。没有更早/更多分页、当前/历史/待播分组、移除、重排、清空、保存队列。 | 有“看得见的队列”，尚未成为可管理的队列资产。 |
| **收藏、歌单与曲目操作** | ● 收藏/取消收藏；添加至歌单、创建播放列表、歌单详情；M3U 导入/导出、搜索 M3U/导入进度/冲突提示；本地库删除、编辑标签/流派、移除最近播放等；网易云模块还明确有喜欢、收藏到歌单、从歌单删除、下一首播放、追加队尾、查看专辑/艺人等语义。 | — TV 只有只读歌单与曲目列表；帮助文案直接写明“不提供点赞、收藏或歌单编辑”。桌面本地扫描结果只有内存缓存与临时播放，没有持久歌单、收藏、最近播放、排序编辑。 | 这是“消费内容”与“经营自己的音乐”之间最大的缺口。 |
| **歌词、曲目信息与视觉反馈** | ● 内置歌词显示、歌词搜索、本地优先、字号/焦点色、清缓存、译文/音译相关资源；歌曲信息/来源/技术信息、评论/评分在支持的来源出现；详情可显示频谱与 VU 表，支持多套频谱/VU 模式。 | ◐ 封面、背景模糊、标题/艺人/专辑、来源标签与进度状态。无歌词、无歌词搜索、无艺人/专辑入口、无评论/曲目信息、无任何实时音频可视化。 | 这是播放页“内容深度”和客厅氛围感的主要差距。 |
| **音质、音频输出与 DSP/EQ** | ● 原生音乐库设置可为播放管理输出与处理：HDMI/SPDIF/USB-DAC 解码与输出、DSD/PCM 选择、原始/固定采样率、DAC/DSD 模式等；独立 DSP/EQ 页面包含图形/参数均衡、FIR、压缩、响度、左右增益、延时、相位/高频等处理及保存/重置。很多接口/选项依硬件型号和固件，未逐项证明对 Z9X 全部可听生效。 | — TV 网易云音乐的音频完全由官方客户端与系统输出负责，MiruPlay 不接 DSP/EQ、不选输出设备、不做响度或均衡。桌面视频管线已有 mpv DSP/直通能力，但它没有接到 TV 网易云音乐；桌面本地音乐的 EQ/播放设置也未见暴露。 | 不应也没必要逐项复刻硬件 DAC 菜单；但“本地播放 + 可选音质控制”是芝杜的核心身份，我们是空白。 |
| **设置、个性化与维护** | ● 音乐设置分播放、显示、解码、扫描、Wi‑Fi 传歌、其它等；含歌词、背景/壁纸/主题、封面旋转、频谱/VU 样式、扫描格式与跳过短小文件、备份还原、重置库/清缓存。独立 VU/频谱/均衡页面适应不同遥控焦点。 | — 没有音乐专属设置页、主题/背景选项、歌词显示设置、启动后进入播放页、扫描过滤、备份/导入导出、缓存管理入口。 | 用户不能把播放器调成自己的习惯，也没有资料库迁移/恢复路径。 |

以上不是把 42 个 Activity 当 42 个功能打分。例如通知、导入确认、帮助与提示也占 Activity；上表只把有实际产品意义的功能域列为结论。睡眠定时器在本次芝杜审计中**未获证实**，因此不列为我们的缺口。

## 2. 逐层看：为什么我们会觉得“功能偏少”

### 2.1 芝杜卖的是完整的使用闭环

芝杜的首页本地结构本身就是闭环：**正在播放 → 最近/收藏/随心听 → 专辑/艺人/单曲/流派/年代/作曲家 → 文件夹/库/播放列表 → 设置与 CD**。播放页又接回：歌词、收藏、播放队列、均衡、频谱、曲目来源与更多操作。播放中随时可以改变队列、标记喜欢、查看歌词或改变输出；离开播放页后仍可从库或搜索开始另一个上下文。它不只是把歌“放出来”，而是覆盖“找、听、管、调”。

### 2.2 MiruPlay 当前是“一个引擎的正确仪表盘”

我们已经做成的是真实且重要的东西：

- **不是假按钮**：播放、暂停、上一首、下一首、日推整队点播、歌单/搜索上下文点播、队列内跳曲都实际送到网易云官方引擎；演示成片里真实进度前进、系统媒体键生效。播放队列与状态始终以网易云为准，不私造第二个队列。
- **协议最小且有原则**：只读目录与回环语义控制，不让 MiruPlay 接触账号密码或真实音频 URL；对“同机桌面客户端”的限制说明诚实。
- **TV 交互基础比早期原型强**：明确的焦点区域、返回恢复原位置、暂停/继续按权威状态下发、实体键盘输入、加载/错误/断连提示、自动淡出沉浸态，以及桌面视频开始前先请求音乐暂停的音频协调意识。

但它的边界同样清楚：**不能搜中文，不能拖进度，不能换播放模式，不能看歌词，不能喜欢/收藏，不能把歌加到另一个歌单，不能管理更远的队列，也不能浏览歌手和专辑。** 对只体验“日推选一首并切歌”的演示，这些不存在；对一个真正拿它听歌的人，这是第一分钟就会遇到的限制。当前网易云桥也仅面向验证过的桌面构建，不是通用音频中间件。

### 2.3 既有桌面本地库并没有补位

桌面本地音乐现状是“文件系统浏览”的起点：扫描扩展名固定为 FLAC/MP3/OGG/Opus/M4A/AAC/WAV 与 CUE，普通音频只从文件名得标题、艺人留空，没有标签读取器、嵌入封面、专辑艺人/流派/年代/作曲家索引、ReplayGain、播放队列管理或持久歌单；界面是 720×560 的常规 WPF 窗，只有源选择、两个 ListBox 与播放按钮。[^m6] 它没有 TV 大屏视觉，也没有芝杜式资料库，更没有与网易云 TV 音乐互通。即使把现有成品算上，结论仍是早期能力，而非隐藏着一套完整音乐中心。

## 3. UI/UX 设计对比

> 审计时的对照图和演示媒体不随功能分支提交；本节保留当时的 UI/UX 观察文字。

| 设计维度 | 芝杜原厂音乐播放器 | MiruPlay TV 当前实现 | 评价 |
| --- | --- | --- | --- |
| **气质与视觉母题** | 石墨黑低色调、白字、灰色半透明徽章；像一台“音频仪表”。封面占左侧大幅面积，右侧是歌名、格式徽章、输出链路；圆形白底主控和细线图标像专业播放器。 | 深黑底 #0B0B0D、分层表面 #17171B/#222228、单一冰蓝强调 #60CDFF；半透明蓝色焦点环 + 轻微放大。大字重标题、圆角卡片、模糊封面背景，偏现代 Fluent/10-foot 流媒体界面。 | 两者都统一、都不丑；芝杜更“器材”，我们更“内容平台”。我们的色板、层级和留白明显更当代。 |
| **Now Playing 信息架构** | 一屏同时装载：封面、歌名、5 枚格式/码率/位深徽章、采样链路图标与数值、时间线、频谱/VU、底部多工具。即使没有封面也有占位与完整技术信息。 | 左 400px 圆角封面，右 46px 标题/28px 艺人/21px 专辑来源，下面时间线、四个按钮与一行提示。看着干净，但标题区与进度之间空出很大距离，除队列外没有二级动作。无封面时仅剩音符和标题，空的问题更明显。 | 芝杜信息密度高但能回答“正在怎么播放”；我们留白高级但空旷，主屏像展示页多过工作台。 |
| **控件可发现性** | 频谱、VU、风格、均衡、队列、歌词多为图标；VU 与“词”有文字线索，部分图标需要记含义。主 PLay/Pause 圆形按钮仍是明确焦点。实测界面的技术徽章与链路读法也要一定音频知识。 | 文字按钮“上一首 / 暂停 / 下一首 / 播放队列”直白，中文名称与焦点外框明确；入口少所以不看说明书也容易懂。 | **这是我们的真实优势**：首次使用更友好。芝杜部分图标有学习成本，专业信息多。 |
| **浏览首页的密度与节奏** | 首页有常驻搜索条，正在播放卡为约 275×120dp，封面可带圆盘造型与旋转；下方内容卡/专辑/艺人/来源连续铺开，视觉资产丰富。 | 主页仅三块主体：当前曲行、每日推荐色条大卡、我的歌单/搜索两行。内容到屏高上部就结束，底部服务栏与迷你条孤立；只有歌单网格用了真实封面。 | 我们的“入口页”像设置菜单，不像可逛的音乐主页。信息密度低不是风格问题，是内容供给不足。 |
| **列表与表格** | 经典 TV 列表：左侧文字导航、右侧密集专辑/单曲，卡片/网格/列表可切换；封面、排序/筛选/来源多。受 Android TV 时代风格影响，皮肤和第三方门户之间不完全一致。 | 行高 76px，序号 18px、标题 21px、艺人/专辑 15px、时长 17px，整行焦点青色描边，长列表可读、对齐稳定；但所有歌单详情、日推、搜索结果都是同一套纯文字行，没有封面缩略图、正在播标记、行内菜单或分组。 | 我们的列表更清爽一致，芝杜更丰富；缺视觉锚点使长列表找歌慢，也弱化专辑/艺人辨识。 |
| **队列与层叠** | 队列是有标题、计数、标签页与工具按钮的独立抽屉，有用于整理的操作；底部/详情支持长按/菜单式扩展。 | 右侧 650px 深色抽屉有标题、序号、当前行蓝色高亮；打开时直接盖在 Now Playing 右侧，会遮住部分大标题内容，无独立切页/分组/整理按钮。 | 抽屉方向对，但只是“只读查看器”，没有达到芝杜队列的资产管理水平。 |
| **反馈、动效与氛围** | 有播放/暂停、频谱/VU 随音频变化、封面旋转/模糊背景、皮肤与歌词颜色等可调；焦点放大 1.05×；隐藏不可用控件并转移焦点。 | 自动淡出整层 chrome（约 14 秒无操作、700ms 淡出），任意方向键/媒体键 160ms 淡入；真实封面 backdrop blur 与阴影；焦点用固定外环而非仅变色；Loading/Error 状态清楚。但背景与布局静态，无实时音频可视化、歌词滚动等随时间变化的内容。 | 自动沉浸和唤醒是很好的原创记忆点；静态主屏长期停留缺“生命感”，但不能做假频谱冒充真实音频分析。 |
| **设置与个性化** | 类别完整：播放、显示、解码、扫描、Wi‑Fi 传歌、其它；可改歌词、封面旋转、频谱模式、壁纸/主题、ReplayGain、备份恢复。入口多也意味着学习成本，部分音质项对普通用户晦涩。 | TV 音乐没有独立设置页；能调的部分继承整个 TV 壳的主题/交互。桌面的 DSP 面板属于视频播放设置，不是音乐专属体验。 | 芝杜偏“极客可控”，我们缺基础偏好层；应优先给有用的听歌偏好，不照搬全部技术开关。 |

### 3.1 设计上应保留什么、借什么

**保留 MiruPlay 的：** 黑底+单蓝色强调、清晰中文文字标签、明显焦点环、自动沉浸、大封面与模糊背景、加载/错误/断连的诚实表达、物理键盘能力。[^m7] 这个方向适合 Windows 客厅大屏，比复制芝杜 Android TV 的旧式图标海更有辨识度。

**向芝杜借产品结构，而不是借皮：**

1. 播放页要成为可操作中心：有进度 seek、播放模式、喜欢、队列入口和可扩展的“更多”；技术信息可以克制，但基本状态（队列位置、播放模式、音质来源）要看得见。
2. 首页要像可逛的库：有封面、分组、最近/日常/收藏/歌单；不该只有一条日推和两条菜单。芝杜用“正在播放卡+多入口”填充首屏，我们用同样的信息架构但保持更疏朗。
3. 队列与收藏应形成闭环：能查看完整队列、整理、收藏或加入歌单；歌词应是 Now Playing 的第二层，而不是永远没有。
4. 芝杜的图标坞不要照搬：九个无言图标是专业产品长期训练的成本。我们可以用“主传输行 + 次动作栏（文字/图标+提示）”，默认只突出最常用动作，更多动作二次展开。

## 4. 代码审计发现的可靠性欠账（会影响功能评价）

以下来自静态源码，不是本次实机复现结果；但在补功能之前应排在最前。

1. **P0：窗口失焦会销毁网易云桥。** Deactivated 调用停止手柄轮询的清理路径，该路径顺手取消订阅并 Dispose 音乐桥；Activated 只重启手柄轮询，不重建桥。Dispose 后对象不能再 Start，重新检测也只会失败；音乐虽由网易云继续播放，但 MiruPlay 内状态、队列、播放控制和镜像都会在该进程内永久失联，必须重启程序。代码位置见脚注 [^m4]。
   这直接破坏“客厅大屏在后台时媒体键随时可用”的核心承诺，也可能在 UAC、切应用、其他窗口抢焦点时触发；应把桥生命周期从窗口激活/手柄轮询解耦，并加失焦/恢复回归测试。
2. **上一首/下一首可能“假成功”。** 桥按已有轨道快照启用按钮，不检查队列 CanGoNext/CanGoPrevious；插件等待队列变化超时后仍可能返回当前快照。到队首/队尾按下一首/上一首时，UI 可能像执行成功但曲目未变。应在桥返回明确结果或快照显示索引确实变化后再反馈。[^m5]
3. **播放上下文标签过于笼统。** 整队播放成功后，插件把上下文标题写成固定的“MiruPlay”，不是“每日推荐/某歌单”，若用户随后在网易云内切歌也不会自动纠正；Now Playing 里的来源信息因此只有演示价值，不能准确解释当前队列来自哪里。
4. **取消不完整。** 离开 Loading 会递增界面代次防止旧结果回画，但没有取消已发出的播放 RPC；在请求已经到达网易云的情况下，用户即使返回，歌仍可能后来起播。这类异步语义应纳入“控制真实、反馈诚实”的验收。

## 5. 建议路线：先合格，再形成自己的优势

### P0｜先建立可信度与“能日常用”的播放页

| 优先动作 | 具体内容 | 验收理由 |
| --- | --- | --- |
| **修桥生命周期** | 桥跟随 TV 壳而非焦点/手柄；失焦不断流，恢复后状态与焦点稳定；上一首/下一首以下游真实变化为准。 | 不先修，其他功能在失焦场景都会失效。 |
| **完整 Now Playing** | 可交互 seek（先验证桥能力，不画假进度条）、显示并切换循环/随机、显示队列位置、喜欢/取消、加入歌单/下一首/队尾、查看专辑/艺人、更多菜单；无能力时诚实禁用。 | 从“看着它放”变成“可以操控它听”。 |
| **完整队列** | 全量分页/当前-待播-历史 tab、在队列中跳播、下一首/队尾插入、移除、重排、清空、保存为歌单或加入已有歌单。先只读/跳播，写入逐项验证。 | 队列是长听的刚需，比再加一个内容入口更有价值。 |
| **真正可用的搜索** | 中文 IME/粘贴/输入法组合文本、结果类型（单曲/歌手/专辑/歌单）、历史、可进入关联对象；无中文输入就无法服务中文曲库。 | 当前英文关键词掩盖了最大的真实使用障碍。 |
| **歌词与核心元数据** | 播放页歌词（跟唱/翻译若官方数据支持）、歌词搜索/本地优先可选；显示封面、艺人、专辑并可进入详情。 | 高感知、强客厅场景，也是 Zidoo 播放页的核心内容层。 |
| **首页供给** | 最近播放、我的收藏/喜欢、常听或日推/推荐歌单、歌单卡、今日推荐主视觉；用真实数据填掉当前空白。 | 让用户打开音乐有“可以逛”的内容，而不是三个菜单按钮。 |

### P1｜从网易云控制器长成完整的 MiruPlay 音乐产品

- **本地音乐 TV 化或明确不做。** 若做：给现有扫描层补标签读取、内嵌封面、库索引、艺术家/专辑/流派/年代/作曲家、收藏/最近、持久歌单、排序/搜索和导入导出；给 TV 一套大屏本地库界面。若不做的产品决策也成立，但必须承认 MiruPlay 不是芝杜式本地播放器，不要用“已有扫描器”模糊结论。
- **音频处理走 mpv 本地路线，不劫持网易云引擎。** 若目标是 Windows 客厅 Hi-Fi，可将已有 mpv DSP/EQ/响度与输出设备等能力接到本地音乐播放，并标明适用来源与边界；不能把它伪装成网易云播放效果，也不建议做假频谱。若目标只是轻量大屏遥控，则将音频输出/DAC 类功能列入明确非目标。
- **音乐偏好与行为设置。** 歌词字号颜色/背景、封面旋转或静态、播放模式默认、启动后进入播放页、续播策略、扫描过滤、缓存管理、恢复/重设。先给普通用户看得懂的 8–12 项，不铺满极客开关。
- **播放上下文与恢复。** 首页可见最近播放/上次队列；重启或重连后不误显示旧进度；音频所有权冲突时明确暂停/继续结果，不只弹一个可能被视频开始覆盖的 toast。

### P2｜差异化，而不是功能堆叠

- 利用 MiruPlay 已经是桌面应用的优势：实体键盘直接输入（先补中文/IME）、焦点记忆、窗口形态适配、快捷操作和可读的中文标签；这些是我们能继续做深的优势。
- 若本地音频分析可用，再做真实频谱/VU 与可切换主题；若只有网易云元数据，优先做动态歌词、背景氛围与排版，不做假可视化。
- 明确不追：XLR/RCA/DAC/HDMI DSD 等依硬件存在的调音台全套、CD 抓轨、第三方流媒体门户拼盘、以海量图标营造“功能多”。它们不服务于 Windows TV 的核心体验，反而会导致范围失控。

## 6. 证据与口径

- **MiruPlay 当前实现**：[TvMusicScreen.cs](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs>)（主页/列表/搜索/Now Playing/队列/沉浸）、[NeteaseMusicBridge.cs](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/NeteaseMusicBridge.cs>)、[TvShellWindow.xaml.cs](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvShellWindow.xaml.cs>)、[BetterNCM 桥插件](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js>)、[TvTheme.xaml](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvTheme.xaml>)、桌面 [MusicLibraryWindow.cs](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/MusicLibraryWindow.cs>) 与 [MusicLibraryService.cs](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/MusicLibraryService.cs>)。当前 worktree 带未提交修改；已交付视频证明已经实机验收的那批真实播放与操作，代码审计覆盖后来新增的歌单页与边界。[^m1][^m2][^m3]
- **芝杜证据**：Claw 留存的 [zidoo_music.apk](<C:/WorkSpace/Claw/artifacts/aes67/player-passthrough-2026-11-25/apk/zidoo_music.apk>)（com.zidoo.audioplayer 7.2.25 / 7925）。本次用 JADX 1.5.6 核对 Manifest、本地化字符串、布局、MusicHomeActivity、PlayerActivity、DetailMainFragment、AudioSettingActivity、PlaySettingsFragment 等；辅助设置项由 DataCenter 复核。此前 Claw 的声音输出逆向报告主要用于确认某些音频属性的真实实现，不等同于 UX 实测。
- **真机截图**：[screen-audioplayer.png](<C:/WorkSpace/Claw/scratch/haltee-2026-11-24/evidence/screen-audioplayer.png>) 与同批 [music1.png](<C:/WorkSpace/Claw/scratch/aes67-e2e-2026-11-25/music1.png>)/[music3.png](<C:/WorkSpace/Claw/scratch/aes67-e2e-2026-11-25/music3.png>) 都是 Z9X 内置音乐播放真实抓帧，显示同一纯测试音 WAV、48 kHz/24 bit、真实封面缺失占位与播放进度。没有把第三方流媒体模块的页面质量计入芝杜原生优势。
- **未覆盖**：没有在本次重新操作芝杜真机逐页截图，没有逐项实测 EQ/输出对声音的影响，没有实测所有网络源或账号服务；Zidoo 设置项是否存在随固件/机型变化。MiruPlay 的失焦缺陷为静态代码确证，未在本轮动态复现；没有修改任何产品代码。

[^m1]: 视图枚举与布局：[TvMusicScreen.cs:17](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L17>)、[TvMusicScreen.cs:248](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L248>)（主页）、[:330](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L330>)（文字列表）、[:419](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L419>)（输入键）、[:504](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L504>)（Now Playing）、[:551](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L551>)（队列）。
[^m2]: 读/写 RPC 完整列表：[NeteaseMusicBridge.cs:202](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/NeteaseMusicBridge.cs#L202>)。快照含 Mode：[NeteaseMusicBridge.cs:29](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/NeteaseMusicBridge.cs#L29>)；TV 音乐屏没有消费 Mode。
[^m3]: 真实队列/上下文实现：[main.js:184](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L184>) 切歌、[:196](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L196>) 日推、[:200](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L200>) 搜索、[:202](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L202>) 整队轮转与起播、[:214](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L214>) 队列页。
[^m4]: 生命周期缺陷：[TvShellWindow.xaml.cs:126](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvShellWindow.xaml.cs#L126>) Deactivated 调用停止轮询，[:513](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvShellWindow.xaml.cs#L513>) 清理；[:519](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvShellWindow.xaml.cs#L519>) 内取消订阅并 Dispose 音乐桥；[NeteaseMusicBridge.cs:235](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/NeteaseMusicBridge.cs#L235>) Dispose 后不可再启动。还可见 [:846](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvShellWindow.xaml.cs#L846>) Retry 仍调用同一对象。
[^m5]: 切歌超时返回快照：[main.js:184](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L184>)–[:189](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/integrations/netease-betterncm-miruplay/main.js#L189>)；UI 未按 CanGoNext/CanGoPrevious 禁用按钮：[TvMusicScreen.cs:535](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L535>)–[:539](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L539>)。
[^m6]: 桌面本地扫描限制：[MusicLibraryService.cs:11](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/MusicLibraryService.cs#L11>) 扩展名/缓存，[:58](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Services/MusicLibraryService.cs#L58>) 扫描；[MusicLibraryWindow.cs:22](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/MusicLibraryWindow.cs#L22>) 窗体和控件。
[^m7]: 视觉参数：[TvTheme.xaml:6](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvTheme.xaml#L6>)（色板），[:108](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvTheme.xaml#L108>)（焦点/缩放），[TvMusicScreen.cs:512](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L512>)（封面与背景），[:545](<C:/WorkSpace/CSharp/MiruPlay-Windows/.agents/worktrees/dsh-c24d417e-7bdb/src/MiruPlay.Windows/Tv/TvMusicScreen.cs#L545>)（沉浸）。
