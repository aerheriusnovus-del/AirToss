(function (root) {
  'use strict';

  const zh = {
    "meta.title": "AirToss：把声音，抛给 HomePod",
    "meta.desc": "AirToss 是开源的 AirPlay 2 发送端，能把 Windows 和 Android 的声音发到 HomePod。支持 Windows 逐程序混音与路由、实时平滑延迟、跨设备接力与可选网页中枢，GPL-3.0 免费使用。",
    "a11y.skip": "跳到主要内容",
    "a11y.mainNav": "主导航",
    "a11y.mobileNav": "移动端导航",
    "a11y.langSwitch": "Switch to English",
    "a11y.menu": "打开导航菜单",
    "a11y.menuClose": "关闭导航菜单",
    "nav.cross": "跨平台",
    "nav.mixer": "逐应用",
    "nav.latency": "实时延迟",
    "nav.handoff": "播放接力",
    "nav.hub": "Web Hub",
    "nav.compare": "对比",
    "nav.download": "下载",
    "nav.downloadFull": "下载 AirToss",
    "hero.title": "把声音，<br>抛给 HomePod",
    "hero.lead": "开源 AirPlay 2 发送端，把 Windows 和 Android 的声音直接送到 HomePod。",
    "hero.meta": "Windows v2.0.0 和 Android v2.1.0 已发布，源码在 <a href=\"https://github.com/aerheriusnovus-del/AirToss\" target=\"_blank\" rel=\"noopener noreferrer\">GitHub</a>",
    "hero.ctaWin": "下载 Windows 版",
    "hero.ctaAndroid": "下载 Android APK",
    "hero.metaWin": "Windows v2.0.0",
    "hero.metaAndroid": "Android v2.1.0",
    "hero.github": "GitHub 仓库",
    "hero.caption": "Windows 桌面端与 Pixel 8 Pro 播放页实拍",
    "alt.winPlay": "Windows 版 AirToss 播放页真实截图，显示已发现的 HomePod mini、AirPlay 2 参数与 240 ms 目标延迟控制",
    "alt.androidPlay": "Android 手机上的 AirToss 2.1.0 播放页真实截图",
    "alt.androidPlayFull": "Android AirToss 播放页，展示目标延迟、预设与局域网 HomePod 列表",
    "alt.winMixer": "Windows 混音台真实截图，显示输出设备路由、程序音量与逐程序均衡器",
    "alt.androidEq": "Android 混音台详细均衡器真实截图，显示十段调节、预设和频率响应曲线",
    "alt.winLatencyCard": "Windows 播放页真实目标延迟控制卡片，显示 0 至 2000 ms 目标范围与四种场景预设",
    "alt.handoffDialog": "手机收到电脑接力请求时的真实确认弹窗，显示取消和授权并接力按钮",
    "alt.handoffLog": "Android 运行记录真实截图，显示手机采集启动后才通知原设备释放播放的完整日志",
    "alt.hubOverview": "Web Hub 总览页真实前端界面，显示 Windows 与 Android 发送端状态、在线数和音箱所有权",
    "alt.hubMixer": "Web Hub 混音器页真实前端界面，显示多个应用通道增益滑块和静音开关",
    "alt.winHubSettings": "Windows 桌面端中枢页真实截图，显示局域网互联和网页中枢开关默认关闭",
    "s2.title": "电脑和手机都能发",
    "s2.lead": "两端共用同一套 Rust 音频引擎，支持单台音箱或一组立体声对。",
    "s2.pickLabel": "选择声音来源",
    "s2.pickAria": "采集来源",
    "s2.src1Top": "Windows 系统声音",
    "s2.src1Sub": "WASAPI 回环采集",
    "s2.src2Top": "Windows 指定程序",
    "s2.src2Sub": "进程树采集与路由",
    "s2.src3Top": "Android 系统捕获",
    "s2.src3Sub": "MediaProjection 授权",
    "s2.src4Top": "Android Shizuku 内录",
    "s2.src4Sub": "REMOTE_SUBMIX 免弹窗",
    "s2.pipeEngine": "Rust 音频引擎",
    "s2.pipeEngineSub": "重采样与 EQ",
    "s2.pipeSinkSub": "单台或一组立体声对",
    "s2.svgAria": "采集到音箱的信号链路示意图",
    "s2.caption": "Android 2.1.0 播放页（Pixel 8 Pro）",
    "s2.f1": "Android 只装一个 APK。Shizuku 不可用或采集失败时，会回退到系统捕获。",
    "s2.f2": "手机端也有简易三段和十段 EQ、前级增益与频响预览，作用于整条 HomePod 音轨。",
    "s2.f3": "路由器开了组播隔离时，可以手动输入音箱的 IPv4 地址和 PIN 码连接。",
    "s3.title": "按应用分开路由和调音",
    "s3.lead": "Windows 端可以只采集某个程序的声音。比如音乐送去 HomePod，游戏和语音留在电脑扬声器。",
    "s3.benchTitle": "路由演示台",
    "s3.reset": "还原默认",
    "s3.optHomepod": "HomePod",
    "s3.optLocal": "电脑扬声器",
    "s3.mute": "静音",
    "s3.unmute": "取消静音",
    "s3.routeAria1": "Spotify 输出去向",
    "s3.routeAria2": "chrome 输出去向",
    "s3.routeAria3": "CS2 输出去向",
    "s3.routeAria4": "Discord 输出去向",
    "s3.volAria1": "Spotify 音量",
    "s3.volAria2": "chrome 音量",
    "s3.volAria3": "CS2 音量",
    "s3.volAria4": "Discord 音量",
    "s3.svgAria": "应用音频实时路由图",
    "s3.destHomepod": "HomePod",
    "s3.destLocal": "电脑扬声器",
    "s3.destLocalSub": "本机输出",
    "s3.svgHint": "改动左侧的路由、音量或静音即可看到连线变化",
    "s3.sumTemplate": "{n} 路正送往 HomePod，{m} 路留在本机或静音",
    "s3.winCaption": "Windows 混音台：输出路由与程序音量<span class=\"only-mobile-inline\">（左右滑动查看）</span>",
    "s3.scrollAria": "横向滑动查看 Windows 混音台完整截图",
    "s3.androidCaption": "Android 混音台：整条音轨的十段 EQ",
    "s4.title": "边播放边调延迟",
    "s4.lead": "会话内用 <abbr title=\"Waveform Similarity Overlap-Add\">WSOLA</abbr> 或有界重采样平滑调延迟；超出范围则标为非无缝重配置。",
    "s4.targetLabel": "目标延迟",
    "s4.legTarget": "目标",
    "s4.legEff": "模型估算有效延迟",
    "s4.legBand": "示例平滑区间",
    "s4.p1": "游戏 120",
    "s4.p2": "观影 180",
    "s4.p3": "听歌 240",
    "s4.p4": "稳妥 300",
    "s4.presetAria": "延迟预设",
    "s4.sliderAria": "调整目标延迟（模型演示范围 120 至 480 毫秒）",
    "s4.algoLabel": "平滑算法",
    "s4.algoAria": "平滑算法",
    "s4.algoResample": "有界重采样",
    "s4.estLabel": "模型当前估算",
    "s4.svgAria": "估算有效延迟过渡曲线模型图",
    "s4.bandLabel": "示例会话平滑区间 120 至 320 ms",
    "s4.axisTime": "时间（最近 8 秒模型窗口）",
    "s4.stateStable": "稳定播放",
    "s4.stateWsola": "WSOLA 平滑过渡中",
    "s4.stateResample": "有界重采样过渡中",
    "s4.stateReconfig": "受控重配置（非无缝）",
    "s4.stableNote": "当前在示例平滑区间内，队列深度稳定",
    "s4.wsolaNote": "通过拉伸音频帧长度平滑过渡，会话保持连接",
    "s4.resampleNote": "微调重采样比例，逐步靠近目标延迟",
    "s4.reconfigNote": "超出示例上限 320 ms，模型展示一次缓冲重建",
    "s4.settledReconfigNote": "已稳定在新目标，刚才的调整重配了缓冲",
    "s4.disclaimer": "这是用来解释原理的交互模型，曲线不是实测数据。真实平滑范围由当前会话和引擎能力决定。",
    "s4.f1": "实时延迟页列出队列补偿、时钟漂移、欠载和重传，最近一次调整报告可以直接复制。",
    "s4.f2": "网络变差时自适应策略会按欠载和 RTT 抖动调整缓冲；全屏游戏进出有驻留和冷却时间。",
    "s4.f3": "音箱侧的网络保护缓冲和本地延迟补偿分开管理，切换音箱侧配置可能会短暂重连。",
    "s4.f4": "可选的 Chrome / Edge 扩展按估算有效延迟给视频补延迟，硬件 DRM 视频无法处理。",
    "s4.stripCaption": "Windows 播放页的延迟滑块与四档预设",
    "s5.title": "先接住，再放手",
    "s5.lead": "手机和电脑可以把正在播的声音交给对方。接手方确认采到音、开始推流之后，原设备才退出。",
    "s5.svgAria": "跨设备接力时序示意图",
    "s5.speakerSub": "单台或一组立体声对",
    "s5.step1": "登记接力",
    "s5.step2": "采集启动",
    "s5.step3": "原端释放",
    "s5.stepsAria": "接力步骤",
    "s5.play": "演示接力过程",
    "s5.simFail": "模拟接手失败",
    "s5.reset": "重置",
    "s5.cap1": "接力请求弹窗（截图局部）",
    "s5.cap2": "接力测试日志：采集先于释放",
    "s6.title": "用浏览器管理播放与混音",
    "s6.lead": "Web Hub 由 Windows 端托管。躺床上用手机调音箱音量，或者开会时从另一台电脑改混音都行。",
    "s6.tabsAria": "Web Hub 真实界面视图",
    "s6.tab1": "总览",
    "s6.tab2": "混音器",
    "s6.tab3": "桌面端设置",
    "s6.docLink": "Web Hub 技术文档",
    "s6.caption": "Web Hub 界面（演示快照数据）与桌面端设置",
    "s6.secTitle": "端口与访问权限",
    "s6.s1": "两种模式默认都关闭。本机模式只监听 127.0.0.1:47910 HTTP；局域网模式强制 TCP 47911 HTTPS 和证书，且要求网络类型为“专用网络”，不会退回明文。",
    "s6.s2": "新浏览器要由电脑主机批准配对。配对码一次性有效，设备凭据可随时吊销，请求带 CSRF 校验并留有审计记录。",
    "s6.s3": "浏览器只接收控制与状态信息，音频始终由发送端直接发给音箱，Rust 引擎也不直接暴露给网页。",
    "s6.engTitle": "多标签页与并发控制",
    "s6.e1": "状态通过 SSE 实时推送，断线按游标续传。两台浏览器同时改同一项设置时按版本号处理冲突，可手动申请强制接管。",
    "s6.e2": "命令按幂等方式执行，同一发送端的任务排队处理，带租约和 fencing token，断开后立即释放占用。",
    "s6.e3": "每个完成配对的浏览器都是管理员。当前版本暂未开放网页端延迟调节和 Android EQ 远程控制。",
    "s7.title": "与同类工具对比",
    "s7.lead": "如果你需要的是屏幕镜像或多房间组合，别的工具可能更合适。AirToss 专注的是把音频送到 HomePod，并把控制权交给你。",
    "s7.tableAria": "与同类工具对比表",
    "s7.th0": "对比项",
    "s7.r1h": "授权与维护",
    "s7.r1c1": "GPL-3.0 免费开源，持续维护",
    "s7.r1c2": "付费授权；免费版 10 分钟中断",
    "s7.r1c3": "付费授权，含 7 天试用",
    "s7.r1c4": "2019-12-23 停售",
    "s7.r2h": "协议与定位",
    "s7.r2c1": "AirPlay 2 音频，单台或一组立体声",
    "s7.r2c2": "兼容 AirTunes / AirPlay 接收端",
    "s7.r2c3": "屏幕镜像与媒体投送",
    "s7.r2c4": "传统 AirPlay 音频工具",
    "s7.r3h": "发送端平台",
    "s7.r3c1": "Windows 与 Android",
    "s7.r3c3": "Windows 与 macOS",
    "s7.r3c4": "Windows（已停更）",
    "s7.r4h": "逐应用与延迟",
    "s7.r4c1": "进程级路由与 EQ；会话内平滑调延迟",
    "s7.r4c2": "系统级采集；切换预设延迟模式",
    "s7.r4c3": "未列出",
    "s7.r4c4": "未列出",
    "s7.r5h": "接力与网页中枢",
    "s7.r5c1": "双端接力与 Web Hub（先开始后释放）",
    "s7.r5c2": "有 iOS 遥控应用",
    "s7.r5c3": "未列出",
    "s7.r5c4": "未列出",
    "s7.footnote": "“未列出”指对方官方页面未提及该项能力或本次未核实。",
    "s7.srcTuneblade": "TuneBlade 官方 FAQ",
    "s7.srcAirfoil": "Rogue Amoeba 停售公告",
    "s7.srcAirparrot": "AirParrot 官网",
    "dl.title": "下载 AirToss",
    "dl.lead": "Windows v2.0.0 与 Android v2.1.0 正式版已上线。源码、构建脚本和第三方许可声明都在仓库里，GPL-3.0 可免费使用。",
    "dl.btnSetup": "下载 Windows 安装包",
    "dl.btnPortable": "下载便携包 zip",
    "dl.btnApk": "下载 Android APK",
    "dl.btnApkShort": "Android APK",
    "dl.allReleases": "全部 Release 资产",
    "dl.changelog": "更新日志",
    "dl.reqWinTitle": "Windows 桌面端 v2.0.0",
    "dl.reqWinBody": "Windows 10 2004（19041）及以上 / x64，WinUI 3 界面",
    "dl.reqAndroidTitle": "Android 发送端 v2.1.0",
    "dl.reqAndroidBody": "Android 10 及以上 / arm64-v8a，单个 APK 通用",
    "dl.reqNetTitle": "网络与音箱",
    "dl.reqNetBody": "同一局域网 IPv4 的 HomePod 或 HomePod mini（或一组立体声对）",
    "dl.hashSummary": "查看并复制 SHA-256 校验值",
    "dl.copy": "复制",
    "dl.copied": "已复制",
    "dl.signNote": "Windows 安装包没有购买商业代码签名，首次运行可能出现 SmartScreen 提示；Android APK 为调试签名的测试包。请核对上方哈希，不要关闭系统安全设置。",
    "toast.copied": "已复制 SHA-256 到剪贴板",
    "dl.faqTitle": "常见问题",
    "faq.q1": "支持哪些音箱？能多房间一起放吗？",
    "faq.a1": "面向一台 HomePod、HomePod mini，或一组立体声对。引擎目前最多连接两台音箱组成立体声，不支持三台及以上的多房间组合；其他 AirPlay 接收端不保证兼容。",
    "faq.q2": "Android 能采集所有应用的声音吗？",
    "faq.a2": "看目标应用。系统捕获受 Android 版本和应用采集策略限制；Shizuku 内录需要 Shizuku 运行并授权，失败会回退系统捕获，两种都绕不过 DRM 保护。Android 的目标延迟在下次连接时生效，也不支持逐程序路由。",
    "faq.q3": "从 v1.0.0 升级要注意什么？",
    "faq.a3": "首次启动会把配置迁移到 schema v3，并自动保存一份 .pre-migration.bak 备份。升级前建议退出托盘程序并记下自定义路由。Windows v2.0.0 与 Android v2.1.0 的版本号各自独立，搭配使用是正常现象。",
    "faq.q4": "需要把端口映射到公网吗？",
    "faq.a4": "不要映射，所有功能都只在可信的家庭局域网里设计。设备互控通道（TCP 47892）本身是明文 HTTP 加 Bearer 认证，更不能放到公共网络里。",
    "faq.q5": "浏览器同步扩展怎么装？",
    "faq.a5": "在 Chrome 或 Edge 打开 <code>chrome://extensions</code>（或 <code>edge://extensions</code>），开启开发者模式，加载项目里的 <code>BrowserExtension/</code> 目录，再刷新视频页。只用 AirPlay 听歌不用装；它也不支持硬件 DRM 视频。",
    "footer.tagline": "开源 AirPlay 2 音频发送端，把电脑与手机的声音送到 HomePod。",
    "footer.col1": "探索功能",
    "footer.col2": "下载与版本",
    "footer.col3": "源码与文档",
    "footer.repo": "GitHub 仓库",
    "footer.changelog": "更新日志",
    "footer.migration": "2.0 迁移指南",
    "footer.verify": "验证范围说明",
    "footer.licenseLink": "GPL-3.0 许可证",
    "footer.licenseNote": "AirToss 以 GPL-3.0-or-later 分发，不提供或转授上游商业许可。上游衍生自 AirFlash（基线 v0.2.11，采用 GPL 选项）。",
    "footer.trademark": "商标声明：AirPlay、HomePod、HomePod mini 是 Apple Inc. 的商标；Windows 是 Microsoft 的商标；Android 是 Google LLC 的商标。AirToss 是独立开源项目，与上述权利人无隶属或背书关系。"
};

  const en = {
    "meta.title": "AirToss: Toss your audio to HomePod",
    "meta.desc": "AirToss is an open-source AirPlay 2 sender that brings Windows and Android sound to HomePod, with per-app mixing, live latency control, cross-device handoff and an optional Web Hub. Free under GPL-3.0.",
    "a11y.skip": "Skip to main content",
    "a11y.mainNav": "Main navigation",
    "a11y.mobileNav": "Mobile navigation",
    "a11y.langSwitch": "切换到简体中文",
    "a11y.menu": "Open navigation menu",
    "a11y.menuClose": "Close navigation menu",
    "nav.cross": "Platforms",
    "nav.mixer": "Per-app audio",
    "nav.latency": "Live latency",
    "nav.handoff": "Handoff",
    "nav.hub": "Web Hub",
    "nav.compare": "Compare",
    "nav.download": "Download",
    "nav.downloadFull": "Download AirToss",
    "hero.title": "Toss your audio<br>to HomePod",
    "hero.lead": "Open-source AirPlay 2 streaming for Windows and Android, with per-app mixing, live latency and device handoff.",
    "hero.meta": "Windows v2.0.0 and Android v2.1.0 are out. Source on <a href=\"https://github.com/aerheriusnovus-del/AirToss\" target=\"_blank\" rel=\"noopener noreferrer\">GitHub</a>",
    "hero.ctaWin": "Download for Windows",
    "hero.ctaAndroid": "Android APK",
    "hero.metaWin": "Windows v2.0.0",
    "hero.metaAndroid": "Android v2.1.0",
    "hero.github": "GitHub repository",
    "hero.caption": "Windows desktop and Pixel 8 Pro playback screens",
    "alt.winPlay": "Real Windows AirToss playback screen showing a discovered HomePod mini, AirPlay 2 details and the 240 ms target latency control",
    "alt.androidPlay": "Real AirToss 2.1.0 playback screen on an Android phone",
    "alt.androidPlayFull": "Android AirToss playback page showing target latency presets and LAN HomePod list",
    "alt.winMixer": "Real Windows Studio Mixer screen showing per-app output routing, volume and EQ",
    "alt.androidEq": "Real Android detailed EQ screen showing ten-band sliders, presets and frequency response curve",
    "alt.winLatencyCard": "Real Windows target latency controls showing 0 to 2000 ms range and four scene presets",
    "alt.handoffDialog": "Real Android confirmation dialog asking to authorize an incoming playback handoff",
    "alt.handoffLog": "Real Android run log showing phone capture starting before the original PC is released",
    "alt.hubOverview": "Real Web Hub overview interface showing Windows and Android sender states and receiver ownership",
    "alt.hubMixer": "Real Web Hub mixer interface showing per-app gain sliders and mute toggles",
    "alt.winHubSettings": "Real Windows Hub settings page showing LAN and Web Hub toggles off by default",
    "s2.title": "Stream from Windows and Android",
    "s2.lead": "Both senders share the same Rust audio engine and target one HomePod or a single stereo pair.",
    "s2.pickLabel": "Choose a sound source",
    "s2.pickAria": "Capture source",
    "s2.src1Top": "Windows system audio",
    "s2.src1Sub": "WASAPI loopback capture",
    "s2.src2Top": "Windows app capture",
    "s2.src2Sub": "Process-tree capture and routing",
    "s2.src3Top": "Android system capture",
    "s2.src3Sub": "MediaProjection permission",
    "s2.src4Top": "Android Shizuku capture",
    "s2.src4Sub": "REMOTE_SUBMIX, no prompt",
    "s2.pipeEngine": "Rust audio engine",
    "s2.pipeEngineSub": "Resampling and EQ",
    "s2.pipeSinkSub": "Single unit or stereo pair",
    "s2.svgAria": "Signal path diagram from capture source to speaker",
    "s2.caption": "Android 2.1.0 playback screen (Pixel 8 Pro)",
    "s2.f1": "Android ships as one APK. If Shizuku is not running or capture fails, it falls back to system capture.",
    "s2.f2": "The phone also has simple bass, vocal and treble controls plus a ten-band EQ and preamp for the whole stream.",
    "s2.f3": "If your router blocks multicast, type the speaker IPv4 address and PIN in manually.",
    "s3.title": "Per-app routing and EQ on Windows",
    "s3.lead": "Capture one program instead of the whole desktop. Send music to HomePod while game and voice chat stay on your PC speakers.",
    "s3.benchTitle": "Routing bench",
    "s3.reset": "Reset",
    "s3.optHomepod": "HomePod",
    "s3.optLocal": "PC speakers",
    "s3.mute": "Mute",
    "s3.unmute": "Unmute",
    "s3.routeAria1": "Spotify output destination",
    "s3.routeAria2": "Chrome output destination",
    "s3.routeAria3": "CS2 output destination",
    "s3.routeAria4": "Discord output destination",
    "s3.volAria1": "Spotify volume",
    "s3.volAria2": "Chrome volume",
    "s3.volAria3": "CS2 volume",
    "s3.volAria4": "Discord volume",
    "s3.svgAria": "Live per-app audio routing diagram",
    "s3.destHomepod": "HomePod",
    "s3.destLocal": "PC speakers",
    "s3.destLocalSub": "Local output",
    "s3.svgHint": "Change a route, volume or mute on the left to update the lines",
    "s3.sumTemplate": "{n} streaming to HomePod, {m} local or muted",
    "s3.winCaption": "Windows mixer routing and EQ<span class=\"only-mobile-inline\"> (swipe for full view)</span>",
    "s3.scrollAria": "Scroll horizontally to inspect the full Windows mixer screenshot",
    "s3.androidCaption": "Android EQ works on the full stream",
    "s4.title": "Adjust latency while playing",
    "s4.lead": "Smooth <abbr title=\"Waveform Similarity Overlap-Add\">WSOLA</abbr> or resampled transitions within session limits. Beyond them, changes are labeled non-seamless.",
    "s4.targetLabel": "Target latency",
    "s4.legTarget": "Target",
    "s4.legEff": "Model estimate",
    "s4.legBand": "Example smooth band",
    "s4.p1": "Game 120",
    "s4.p2": "Movie 180",
    "s4.p3": "Music 240",
    "s4.p4": "Safe 300",
    "s4.presetAria": "Latency presets",
    "s4.sliderAria": "Adjust target latency in the model from 120 to 480 ms",
    "s4.algoLabel": "Algorithm",
    "s4.algoAria": "Smoothing algorithm",
    "s4.algoResample": "Bounded resampling",
    "s4.estLabel": "Model estimate",
    "s4.svgAria": "Estimated effective latency transition model chart",
    "s4.bandLabel": "Example smooth band 120 to 320 ms",
    "s4.axisTime": "Time (rolling 8-second model window)",
    "s4.stateStable": "Stable playback",
    "s4.stateWsola": "WSOLA transition",
    "s4.stateResample": "Resampling transition",
    "s4.stateReconfig": "Controlled reconfig (non-seamless)",
    "s4.stableNote": "Inside the example band, queue depth holds steady",
    "s4.wsolaNote": "Stretches audio frames to move without dropping the session",
    "s4.resampleNote": "Nudges the resampling ratio toward the new target",
    "s4.reconfigNote": "Past the 320 ms example ceiling, showing a buffer rebuild",
    "s4.settledReconfigNote": "Settled at the new target after rebuilding the buffer",
    "s4.disclaimer": "An interactive model of the mechanism, not measured acoustics. Real smooth limits depend on the current session and engine.",
    "s4.f1": "The live latency page shows queue compensation, clock drift, underruns and retransmissions, with a copyable report for the last change.",
    "s4.f2": "Adaptive policies react to underruns, retransmissions and RTT jitter. Fullscreen game rules add dwell and cooldown times.",
    "s4.f3": "Speaker-side jitter buffering and local compensation are separate settings; changing the speaker profile can briefly reconnect.",
    "s4.f4": "An optional Chrome or Edge extension delays video to match audio. Hardware DRM video is excluded.",
    "s4.stripCaption": "Windows latency slider and presets",
    "s5.title": "Catch it before you let go",
    "s5.lead": "Hand playback between your PC and phone. The original device lets go only after the other side confirms it is capturing and streaming.",
    "s5.svgAria": "Cross-device playback handoff sequence diagram",
    "s5.speakerSub": "One or stereo pair",
    "s5.step1": "Register",
    "s5.step2": "Start capture",
    "s5.step3": "Release PC",
    "s5.stepsAria": "Handoff steps",
    "s5.play": "Play handoff demo",
    "s5.simFail": "Simulate a failed handoff",
    "s5.reset": "Reset",
    "s5.cap1": "Handoff request dialog (detail crop)",
    "s5.cap2": "Handoff run log: capture before release",
    "s6.title": "Control playback from a browser",
    "s6.lead": "Web Hub is hosted by the Windows app. Turn down the HomePod from your phone in bed, or adjust the PC mixer from a laptop.",
    "s6.tabsAria": "Real Web Hub interface views",
    "s6.tab1": "Overview",
    "s6.tab2": "Mixer",
    "s6.tab3": "Host settings",
    "s6.docLink": "Web Hub documentation",
    "s6.caption": "Web Hub sample snapshot and host settings (Chinese UI)",
    "s6.secTitle": "Ports and permissions",
    "s6.s1": "Both modes are off by default. Loopback HTTP listens on 127.0.0.1:47910. LAN mode requires HTTPS on TCP 47911, a certificate and a Private network profile, with no plaintext fallback.",
    "s6.s2": "The Windows host has to approve every pairing. Codes are single-use, device credentials can be revoked, and requests carry CSRF tokens and audit records.",
    "s6.s3": "The browser exchanges control and status messages only. Audio goes straight from the sender to the speaker, and the Rust engine is never exposed to the page.",
    "s6.engTitle": "Multiple tabs and concurrency",
    "s6.e1": "State arrives over SSE with resume cursors. If two tabs edit the same setting, optimistic revisions catch the conflict and you can explicitly request a takeover.",
    "s6.e2": "Requests are idempotent and jobs run one at a time per sender, with leases and fencing tokens. Ownership is released as soon as a sender disconnects.",
    "s6.e3": "Every paired browser is an administrator. This version has no web latency control and no remote control for Android EQ.",
    "s7.title": "Compared with similar tools",
    "s7.lead": "If you need screen mirroring or multi-room groups, other tools fit better. AirToss is built for HomePod audio and hands-on control.",
    "s7.tableAria": "Comparison with similar tools",
    "s7.th0": "Aspect",
    "s7.r1h": "License and status",
    "s7.r1c1": "Free and open source (GPL-3.0)",
    "s7.r1c2": "Paid license; free tier stops proprietary receivers every 10 min",
    "s7.r1c3": "Paid license, 7-day trial",
    "s7.r1c4": "Discontinued on Dec 23, 2019",
    "s7.r2h": "Protocol and focus",
    "s7.r2c1": "AirPlay 2 audio for one unit or a stereo pair",
    "s7.r2c2": "AirTunes / AirPlay audio streaming",
    "s7.r2c3": "Screen mirroring and media casting",
    "s7.r2c4": "Classic AirPlay audio utility",
    "s7.r3h": "Sender platforms",
    "s7.r3c1": "Windows and Android",
    "s7.r3c3": "Windows and macOS",
    "s7.r3c4": "Windows (legacy)",
    "s7.r4h": "Per-app and latency",
    "s7.r4c1": "Process routing and EQ; smooth live latency",
    "s7.r4c2": "System-wide capture; preset latency modes",
    "s7.r4c3": "Not listed",
    "s7.r4c4": "Not listed",
    "s7.r5h": "Handoff and web control",
    "s7.r5c1": "Start-before-release handoff and Web Hub",
    "s7.r5c2": "iOS remote app listed in FAQ",
    "s7.r5c3": "Not listed",
    "s7.r5c4": "Not listed",
    "s7.footnote": "Not listed means the vendor pages do not mention it or we did not verify it here.",
    "s7.srcTuneblade": "TuneBlade official FAQ",
    "s7.srcAirfoil": "Rogue Amoeba retirement notice",
    "s7.srcAirparrot": "AirParrot website",
    "dl.title": "Download AirToss",
    "dl.lead": "Windows v2.0.0 and Android v2.1.0 stable releases. Source code, build scripts and third-party notices are all in the repository under GPL-3.0.",
    "dl.btnSetup": "Download for Windows",
    "dl.btnPortable": "Portable zip",
    "dl.btnApk": "Android APK",
    "dl.btnApkShort": "Android APK",
    "dl.allReleases": "All release assets",
    "dl.changelog": "Changelog",
    "dl.reqWinTitle": "Windows desktop v2.0.0",
    "dl.reqWinBody": "Windows 10 2004 (build 19041) or later / x64, WinUI 3",
    "dl.reqAndroidTitle": "Android sender v2.1.0",
    "dl.reqAndroidBody": "Android 10 and up / arm64-v8a, one universal APK",
    "dl.reqNetTitle": "Network and speaker",
    "dl.reqNetBody": "HomePod or HomePod mini (or one stereo pair) on the same local IPv4 network",
    "dl.hashSummary": "View and copy SHA-256 checksums",
    "dl.copy": "Copy",
    "dl.copied": "Copied",
    "dl.signNote": "The Windows installer is not commercially signed, so SmartScreen may warn on first run. The Android APK uses debug signing for test sideloading. Check the hashes above and leave system security turned on.",
    "toast.copied": "SHA-256 copied to clipboard",
    "dl.faqTitle": "FAQ",
    "faq.q1": "Which speakers are supported? Can I group more rooms?",
    "faq.a1": "One HomePod, HomePod mini or one stereo pair. The engine allows at most two speaker peers in a session, so groups of three or more are out. Other AirPlay receivers are not guaranteed to work.",
    "faq.q2": "Can Android capture every app?",
    "faq.a2": "It depends on the app. System capture follows Android version and app capture policies. Shizuku needs its service running and authorized, with system capture as fallback; neither gets past DRM. Target latency applies on the next connection, and Android has no per-app routing.",
    "faq.q3": "Anything to watch when upgrading from v1.0.0?",
    "faq.a3": "First launch migrates settings to schema v3 and writes a .pre-migration.bak backup. Quit the tray app and note custom routes beforehand. Windows v2.0.0 and Android v2.1.0 use separate version numbers, and that pairing is expected.",
    "faq.q4": "Should I forward ports to the internet?",
    "faq.a4": "No. Everything here is built for a trusted home network. Peer control on TCP 47892 uses plaintext HTTP with a Bearer token, so keep it off untrusted networks.",
    "faq.q5": "How do I install the browser sync extension?",
    "faq.a5": "Open <code>chrome://extensions</code> or <code>edge://extensions</code>, enable Developer mode, load <code>BrowserExtension/</code> from the repo and refresh your video tabs. You do not need it just to stream music, and it skips hardware DRM.",
    "footer.tagline": "Open-source AirPlay 2 audio from Windows and Android to HomePod.",
    "footer.col1": "Features",
    "footer.col2": "Releases",
    "footer.col3": "Source and docs",
    "footer.repo": "GitHub repository",
    "footer.changelog": "Changelog",
    "footer.migration": "2.0 migration guide",
    "footer.verify": "Verification scope",
    "footer.licenseLink": "GPL-3.0 license",
    "footer.licenseNote": "AirToss is distributed under GPL-3.0-or-later and does not offer or sublicense upstream commercial licenses. Derived from AirFlash (baseline v0.2.11) under its GPL option.",
    "footer.trademark": "Trademarks: AirPlay, HomePod and HomePod mini are trademarks of Apple Inc. Windows is a trademark of Microsoft. Android is a trademark of Google LLC. AirToss is an independent open-source project and is not affiliated with or endorsed by them."
};

  const sources = {
    "zh-CN": {
        "win-system": {
            "top": "Windows 系统声音",
            "sub": "WASAPI 回环",
            "pipe": "Windows 系统",
            "title": "Windows 系统声音（WASAPI 回环）",
            "desc": "采集电脑默认输出端的声音发给音箱，键盘音量键可以直接调 HomePod 音量。",
            "note": "支持播放中平滑调延迟（看当前会话是否允许）"
        },
        "win-app": {
            "top": "Windows 指定程序",
            "sub": "进程树采集",
            "pipe": "Windows 单程序",
            "title": "Windows 指定程序（进程树采集）",
            "desc": "只采集选中的程序和它启动的子进程，单独设音量、静音、去向和 EQ；程序开始发声时可以自动切换输出。",
            "note": "逐程序路由和实时平滑调延迟都在 Windows 端提供"
        },
        "and-system": {
            "top": "Android 系统捕获",
            "sub": "MediaProjection",
            "pipe": "Android 系统",
            "title": "Android 系统捕获（MediaProjection）",
            "desc": "用系统自带的屏幕与录音授权采集手机声音，不需要 Root，也不用装 Shizuku。",
            "note": "能否采到取决于 Android 版本和应用策略，延迟设置下次连接生效"
        },
        "and-shizuku": {
            "top": "Android Shizuku 内录",
            "sub": "REMOTE_SUBMIX",
            "pipe": "Shizuku 内录",
            "title": "Android Shizuku 内录（REMOTE_SUBMIX）",
            "desc": "Shizuku 服务运行且已授权时不用每次弹窗，还能自动静音手机扬声器；失败了会退回系统捕获。",
            "note": "均衡器作用于整条推流音轨"
        }
    },
    "en": {
        "win-system": {
            "top": "Windows system audio",
            "sub": "WASAPI loopback",
            "pipe": "Win system",
            "title": "Windows system audio (WASAPI loopback)",
            "desc": "Captures the default PC output and sends it to the speaker, with hardware volume keys controlling HomePod volume.",
            "note": "Smooth live latency changes when the current session allows them"
        },
        "win-app": {
            "top": "Windows app capture",
            "sub": "Process-tree capture",
            "pipe": "Win per-app",
            "title": "Windows app capture (process tree)",
            "desc": "Captures a chosen program and its child processes with separate volume, mute, route and EQ. Apps can switch output automatically when they start playing sound.",
            "note": "Per-app routing and live smooth latency are Windows features"
        },
        "and-system": {
            "top": "Android system capture",
            "sub": "MediaProjection",
            "pipe": "Android system",
            "title": "Android system capture (MediaProjection)",
            "desc": "Uses the built-in screen and audio recording permission prompt. No root and no Shizuku service required.",
            "note": "Depends on Android version and app policy. Latency changes apply on the next connection"
        },
        "and-shizuku": {
            "top": "Android Shizuku capture",
            "sub": "REMOTE_SUBMIX",
            "pipe": "Shizuku submix",
            "title": "Android Shizuku capture (REMOTE_SUBMIX)",
            "desc": "With Shizuku running and authorized, capture starts without repeated prompts and can mute the phone speaker. Falls back to system capture on failure.",
            "note": "Equalizer applies to the whole stream"
        }
    }
};

  const runtime = {
    'zh-CN': {
      winPlay: '正在推流', andReady: '准备接手', andLive: '采集已启动', andPlaying: '正在推流', winIdle: '尚未释放', winReleased: '已释放', winKeep: '保持播放', andFail: '接手未成功',
      progressAria: '接力演示进度',
      menuClose: '关闭导航菜单',
      copyFail: '自动复制失败，请手动选中哈希复制'
    },
    'en': {
      winPlay: 'Streaming', andReady: 'Preparing', andLive: 'Capture started', andPlaying: 'Streaming', winIdle: 'Not released', winReleased: 'Released', winKeep: 'Still playing', andFail: 'Handoff failed',
      progressAria: 'Handoff demo progress',
      menuClose: 'Close navigation menu',
      copyFail: 'Copy failed; select the hash manually'
    }
  };

  const handoffStates = {
    'zh-CN': [
      {
        status: '23:23:05 已登记接力：电脑仍在播放，手机先准备采集',
        desc: '接力一旦登记，原设备不会立即松手；若接下来任何一步失败，音乐会留在原设备继续响。'
      },
      {
        status: '23:23:06 手机采集已启动，正在通知电脑准备释放',
        desc: '接手方确认采集与推流启动后，原设备才收到释放指令。普通连接永远不会触发释放他端。'
      },
      {
        status: '23:23:07 电脑已释放播放，AirPlay 2 推流已建立，接力完成',
        desc: '日志记录了完整顺序：先采集、再释放、最后建立推流。点击上方任一步可随时回查。'
      }
    ],
    'en': [
      {
        status: '23:23:05 Handoff registered: PC keeps playing while phone prepares',
        desc: 'The original sender never lets go at registration. Any failure in the next steps leaves music playing where it was.'
      },
      {
        status: '23:23:06 Phone capture started, notifying PC to prepare release',
        desc: 'Release is requested only after capture and streaming start on the receiving device. Ordinary connects never release another sender.'
      },
      {
        status: '23:23:07 PC released and AirPlay 2 stream established. Handoff complete',
        desc: 'The log preserves the exact order: capture first, release second, stream established last. Pick any step above to inspect.'
      }
    ]
  };

  const handoffFail = {
    'zh-CN': {
      status: '接手失败（取消 / 超时 / 权限被拒）：原电脑未收到释放指令',
      desc: '权限拒绝、启动失败、超时或目标变化都会让原设备保持播放，自动重连也不会升级成强制抢占。'
    },
    'en': {
      status: 'Handoff failed (cancelled / timeout / denied): PC never received release',
      desc: 'Permission denial, startup failure, timeout or target changes leave the original sender playing. Auto-reconnect never escalates to a forced takeover.'
    }
  };

  function getInitialLang() {
    try {
      const params = new URLSearchParams(window.location.search);
      const q = params.get('lang');
      if (q === 'en' || q === 'zh-CN') return q;
      const saved = window.localStorage.getItem('airtoss-site-lang');
      if (saved === 'en' || saved === 'zh-CN') return saved;
    } catch (_) {}
    return 'zh-CN';
  }

  let currentLang = getInitialLang();

  function t(key) {
    const dict = currentLang === 'en' ? en : zh;
    return dict[key] != null ? dict[key] : (zh[key] != null ? zh[key] : key);
  }

  function applyLang(lang) {
    currentLang = lang === 'en' ? 'en' : 'zh-CN';
    document.documentElement.lang = currentLang;
    document.title = t('meta.title');
    const metaDesc = document.querySelector('meta[name="description"]');
    if (metaDesc) metaDesc.setAttribute('content', t('meta.desc'));
    const ogTitle = document.querySelector('meta[property="og:title"]');
    if (ogTitle) ogTitle.setAttribute('content', currentLang === 'en' ? 'AirToss: Toss your audio to HomePod' : 'AirToss：把声音，抛给 HomePod');
    const ogDesc = document.querySelector('meta[property="og:description"]');
    if (ogDesc) ogDesc.setAttribute('content', t('hero.lead'));
    const ogLocale = document.querySelector('meta[property="og:locale"]');
    if (ogLocale) ogLocale.setAttribute('content', currentLang === 'en' ? 'en_US' : 'zh_CN');

    document.querySelectorAll('[data-i18n]').forEach((el) => { el.textContent = t(el.getAttribute('data-i18n')); });
    document.querySelectorAll('[data-i18n-html]').forEach((el) => { el.innerHTML = t(el.getAttribute('data-i18n-html')); });
    document.querySelectorAll('[data-i18n-aria]').forEach((el) => { el.setAttribute('aria-label', t(el.getAttribute('data-i18n-aria'))); });
    document.querySelectorAll('[data-i18n-alt]').forEach((el) => { el.setAttribute('alt', t(el.getAttribute('data-i18n-alt'))); });

    const langBtn = document.getElementById('langToggle');
    if (langBtn) langBtn.textContent = currentLang === 'en' ? '中文' : 'EN';

    const menuBtn = document.getElementById('menuToggle');
    if (menuBtn) {
      const expanded = menuBtn.getAttribute('aria-expanded') === 'true';
      menuBtn.setAttribute('aria-label', expanded ? t('a11y.menuClose') : t('a11y.menu'));
    }

    try {
      window.localStorage.setItem('airtoss-site-lang', currentLang);
      const url = new URL(window.location.href);
      if (currentLang === 'en') url.searchParams.set('lang', 'en');
      else url.searchParams.delete('lang');
      window.history.replaceState(null, '', url.toString());
    } catch (_) {}

    document.dispatchEvent(new CustomEvent('airtoss:langchange', { detail: { lang: currentLang } }));
  }

  const api = {
    get lang() { return currentLang; },
    t,
    sources: () => sources[currentLang],
    runtime: () => runtime[currentLang],
    handoffStates: () => handoffStates[currentLang],
    handoffFail: () => handoffFail[currentLang],
    applyLang,
    init() { applyLang(currentLang); }
  };

  root.AirTossI18n = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = { zh, en, sources };
})(typeof window !== 'undefined' ? window : globalThis);
