# AirToss

[English](README.md) | [简体中文](README.zh-CN.md)

AirToss 是一个面向 Windows 和 Android 的开源 AirPlay 2 音频发送端，重点提供灵活的音频采集、混音、HomePod 播放和可信局域网控制。

AirToss 2.0 由 Windows 桌面发送端、轻量 Android 发送端、可选的浏览器控制中枢，以及用于音画同步的浏览器扩展组成。

## 核心功能

### Windows 桌面端

- 通过 AirPlay 2 将电脑音频推送到 HomePod、HomePod mini 或一组立体声音箱。
- 采集默认输出或指定程序进程树，支持逐程序路由、音量、静音和 EQ 控制。
- 当前会话能力允许时，通过本地弹性缓冲在播放中平滑调整延迟；提供 WSOLA 和有界重采样。无法平滑完成的修改会明确标记为非无缝受控重配置。
- 查看目标延迟、本地队列补偿、估算有效延迟、过渡进度、时钟漂移、欠载、重传和最近调整报告。
- 提供智能延迟策略、网络保护缓冲、游戏低延迟滞回、输出淡入淡出、应用自动化路由和快捷输出切换。
- 简体中文与 English 可实时切换，并内置常见音频、发现和配置问题的诊断功能。

### Android

- 通过 JNI 打包的共享 Rust AirPlay 引擎，将手机音频发送到 HomePod。
- 支持 MediaProjection＋AudioPlaybackCapture 系统授权采集，也支持在系统兼容且已授权时使用 Shizuku `REMOTE_SUBMIX` 采集。
- 使用单一 APK，未授权或 Shizuku 采集失败时可回退系统捕获，不再拆分标准版和 Shizuku 版安装包。
- 对整条 HomePod 音轨提供三段简易调节、十段详细 EQ、前级增益、预设和频率响应预览。
- 支持发现 AirPlay 接收端、手动添加 IPv4 地址、音量控制、运行指标查看和诊断记录分享。
- 可与局域网内另一台 AirToss 设备配对并接力播放；只有接手方确认采集和推流已经开始后，才释放原设备。

Android 定位为轻量发送端，不提供 Windows 式逐程序路由，也不提供播放中的实时平滑延迟。其目标延迟设置在下一次连接时生效。

### 网页中枢（Web Hub）

网页中枢是由 Windows 应用托管的可选浏览器控制面：

- 查看发送端、音箱、播放所有权、任务和近期活动。
- 连接或断开发送端、调节音量、控制 Windows 逐程序混音器，并显式申请强制接管。
- 提供主机审批配对、可吊销设备凭据、CSRF 防护、幂等请求、乐观并发、租约、fencing token 和 SSE 实时事件。
- 支持本机 Loopback HTTP 和可信局域网 HTTPS，两种模式均默认关闭。
- 只传输控制与状态信息，不让音频经过浏览器，也不把 Rust 引擎直接暴露给浏览器。

**每个完成配对的浏览器都是管理员。**请只配对你完全信任的浏览器和设备。

### 浏览器同步扩展

可选的 Chrome／Edge MV3 扩展跟随宿主提供的估算有效延迟时间线，平滑改变视频延迟，并在音频过渡期间提高轮询频率。B 站 WebGL Hook 仅在同步需要时启用，关闭后能够还原。硬件 DRM 视频仍不受支持。

## 平台功能矩阵

| 能力 | Windows v2.0.0 | Android v2.1.0 | 网页中枢 |
| --- | --- | --- | --- |
| AirPlay 2 音频发送 | 支持 | 支持 | 不支持；仅控制面 |
| 单个 HomePod 或一组立体声对 | 支持 | 支持 | 显示并控制支持的发送端 |
| 系统音频采集 | WASAPI 回环 | MediaProjection 或 Shizuku | 不支持 |
| 逐程序采集与路由 | 支持 | 不支持 | 不支持 |
| 逐程序音量与静音 | 支持 | 不支持 | 支持 Windows 发送端 |
| EQ 处理 | 支持 | 支持作用于整条音轨的三段简易与十段详细 EQ | 暂未开放 Android EQ 远程控制 |
| 播放中实时平滑延迟 | 在会话能力范围内支持 | 不支持 | 暂未提供延迟控制命令 |
| 目标延迟设置 | 实时过渡或受控重配置 | 下次连接生效 | 暂未开放 |
| 智能／游戏延迟 | 支持 | 不支持 | 不支持 |
| 局域网互控与播放接力 | 支持 | 支持 | 通过现有发送端适配器和所有权规则 |
| 浏览器管理 | 托管网页中枢 | 可通过已配对的 Windows 对端接入 | 支持 |
| 浏览器音画同步 | 通过可选扩展 | 不支持 | 不支持 |

## 使用要求

- 一台 HomePod、HomePod mini 或兼容的立体声对，并能通过本地 IPv4 网络与发送端通信。
- Windows 桌面环境，用于运行 Windows 发送端和网页中枢宿主。
- Android 10 及以上、`arm64-v8a` 设备，用于安装 Android APK。
- 自动发现要求网络未启用 AP／客户端隔离；支持的对端和接收端可尝试手动 IPv4 配置。
- 使用可选解压扩展时，需要 Google Chrome 或 Microsoft Edge。

不保证其他 AirPlay 接收端，以及超过单一立体声对的多房间组合能够正常工作。

## 安装

### Windows

1. 从 [GitHub Releases](https://github.com/aerheriusnovus-del/AirToss/releases) 下载 AirToss **v2.0.0** Windows 安装包或便携包。
2. 安装前使用发布的 `SHA256SUMS.txt` 校验下载文件。
3. 运行安装器或便携包并启动 AirToss。
4. 仅在需要使用局域网功能时，允许专用网络访问。
5. 选择已发现的 HomePod，或填写相应接收端信息；按提示完成 PIN 配对，选择音频来源并连接。

Windows 包目前未使用商业代码签名，可能出现 SmartScreen 或未知发布者提示。不要全局关闭系统安全功能，请只从项目仓库下载并核验发布哈希。

从 v1.0.0 升级时，配置会迁移到 schema v3，并在首次迁移前创建备份。详见[迁移到 AirToss 2.0](docs/migration-2.0.md)。

### Android

1. 从发布资产下载 `AirToss-Android-2.1.0-arm64.apk`，并核对 SHA-256。
2. 在 Android 10 及以上 ARM64 设备上安装。系统可能显示未知来源或调试签名提示。
3. 选择采集方式：
   - **系统捕获**：根据提示授权屏幕共享和录音权限。能否采集取决于 Android 版本及目标应用的播放采集策略。
   - **Shizuku 内录**：保持 Shizuku 运行并授权 AirToss。Shizuku 不可用或采集失败时，应用可显示提示并回退系统捕获。
4. 选择发现的 HomePod，或手动输入 IPv4 地址与端口；按需完成 PIN 配对后开始播放。

当前 APK 面向侧载与测试，使用调试签名。旧测试包的包名或签名不同，可能无法直接覆盖升级。卸载前请先阅读 [Android 迁移说明](docs/migration-2.0.md#android)。

### 网页中枢（可选）

网页中枢默认关闭。

- **本机模式**：在 `127.0.0.1:47910` 提供 HTTP，仅允许 Windows 主机回环访问。
- **局域网模式**：在 TCP `47911` 提供 HTTPS，要求含私钥的有效证书、物理网络处于“专用网络（Private）”以及范围正确的防火墙规则，不允许回退明文。

启用后，从浏览器发起配对，并在 Windows 主机上批准。所有已配对浏览器均拥有完整管理权限。不要将服务暴露到公共网络，也不要配置公网端口映射。

### 浏览器扩展（可选）

1. 打开 `chrome://extensions` 或 `edge://extensions`。
2. 开启开发者模式，将项目的 `BrowserExtension/` 目录作为解压扩展加载。
3. 安装或更新后，重新加载已经打开的视频标签页。
4. 按迁移指南确认扩展 ID 与宿主白名单一致。

仅使用 AirPlay 音频发送时，不需要安装此扩展。

## 局域网与安全边界

- 不使用局域网功能时，请保持其关闭。
- Windows／Android 对端互控使用 TCP `47892` 和 UDP `47893`。其 HTTP 控制通道为**明文＋Bearer 认证**，仅面向可信家庭局域网。
- 网页中枢 LAN 是独立服务，强制使用 TCP `47911` HTTPS。
- 不要将任何 AirToss 端口映射到公网，也不要为其开放公共网络入站。
- Android 凭据使用 Android Keystore 保护；网页中枢 PFX 密码可使用 CurrentUser DPAPI 保护；文档所述服务端设备令牌仅保存散列。
- 不要在 Issue 或诊断附件中提交 HomePod PIN、HAP 私钥、`controller_secret`、Bearer Token、配对码、PFX 密码或 DPAPI 保护数据。

## 已知边界

- 估算有效延迟是软件估算，不等于声学实测。
- Windows 平滑延迟仅在当前会话支持范围内有效。采集端点、采样率、引擎能力或音箱缓冲变化可能需要非无缝受控重配置。
- 切换音箱侧网络保护缓冲可能短暂重连。本地附加补偿不能代替音箱侧抗抖动缓冲。
- Android 系统捕获不能采集所有应用或受保护内容；Shizuku 也不能消除 DRM 和应用安全限制。
- Android EQ 作用于整条 HomePod 音轨，不是逐程序处理。
- 网页中枢当前没有延迟控制命令，也未开放 Android EQ 远程控制。
- 在 AP 隔离、组播受限、VPN 路由或其他受限网络中，自动发现可能失败。
- 浏览器扩展不能同步硬件 DRM 视频；高延迟、高刷新率下的 WebGL 表现仍需真实浏览器验证。
- Windows 包和 Android 测试 APK 目前均未采用商业生产签名身份。

自动化覆盖、人工检查与未完成的真机验证之间的区别，请参阅[验证状态](docs/verification-2.0.md)。

## 文档索引

- [English README](README.md)
- [AirToss 2.0 更新日志](CHANGELOG.md)
- [迁移与升级指南](docs/migration-2.0.md)
- [验证范围与已知缺口](docs/verification-2.0.md)
- [Android 与局域网中枢细节](docs/android-and-hub.md)
- [网页中枢细节](docs/web-hub.md)
- [贡献指南](CONTRIBUTING.md)
- [安全策略](SECURITY.md)
- [上游关系说明](docs/UPSTREAM.md)

## 构建与贡献

AirToss 包含 Rust 音频引擎、.NET Windows 组件、C++ 原生音频组件、Android／JNI 应用和浏览器扩展测试。仓库提供相应平台构建脚本与 CI 工作流。提交改动前请阅读[贡献指南](CONTRIBUTING.md)，不要提交本机凭据、签名密钥、设备配对信息或生成的秘密。

报告问题时，请提供应用版本、提交号、操作系统与设备、采集方式、音箱型号、网络拓扑，以及脱敏后的复现步骤。

## 许可证与上游

AirToss 以 **GPL-3.0-or-later** 分发。它是 AirFlash 的衍生作品，并选择上游双许可中的 GPL 选项。AirToss 不提供、不出售，也不转授 AirFlash 商业许可；只有上游版权持有人可以签发该许可。

详见 [Licenses/LICENSE](Licenses/LICENSE)、第三方声明和[上游关系说明](docs/UPSTREAM.md)。
