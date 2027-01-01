# AirToss Android 2.0.1 真机验证记录

验证时间：2026-12-30 22:48 – 2026-12-31 00:05（Asia/Shanghai）。开发机：Windows 11，开发树 `A:\airtossdevelop`；Windows AirToss V2 运行于 `dist\AirToss.exe`（本次未改动、未重新部署）。

## 1. 设备与环境

| 项目 | 值 |
| --- | --- |
| 手机 | Google Pixel 8 Pro（husky），Android 17 / API 37，构建 `CP4A.261205.008.B2`，安全补丁 2026-12-05，arm64-v8a |
| 屏幕 | 1344×2992 @ 480 dpi = 448×997 dp；截图均为该尺寸 |
| Shizuku | 13.6.0.r1086（`moe.shizuku.privileged.api`），`shizuku_server` 运行中，AirToss Shizuku 已授权 |
| 手机网络 | WLAN 192.168.1.157（SSID GYSG），FlClash VPN TUN 198.18.0.1 同时开启（`com.follow.clash`） |
| Windows | WLAN 192.168.1.126，FlClash TUN 198.18.0.1；AirToss LAN 中枢监听 0.0.0.0:47892 / UDP 47893 |
| HomePod | Ahn's HomePod Mini，192.168.1.96:7000（AirPlay 2，AudioAccessory5,1） |
| 配对数据 | 测试期间两端双向配对（Android↔Windows）。配对码与 Bearer Token 未写入本文件或日志；截图中的手机配对码已用色块遮盖 |

## 2. 交付物

| 文件 | 大小 | SHA-256 |
| --- | --- | --- |
| `dist-android/AirToss-Android-2.0.1-standard-arm64.apk`（`com.airtoss.android.standard`） | 57,774,133 B | `9c1de0d3d536a81e0ff5eb586baae2fe93265c83f0d12392373108f815612dcf` |
| `dist-android/AirToss-Android-2.0.1-shizuku-arm64.apk`（`com.airtoss.android`） | 57,883,760 B | `2a0b7d986ddbfbe9c13c25c25e1a7b1675cb364453dc5df753cb9906be095716` |

- 版本：`versionName=2.0.1`，`versionCode=201`，minSdk 29，targetSdk 35，仅 arm64-v8a；调试签名证书 SHA-256 `238adbc4…d7e638`（两套 APK 相同）。
- 2.0.0 的调试签名是旧密钥（`fbb33c8c…2f2cb2`），与 2.0.1 不同：Pixel 上旧 2.0.0 Shizuku 版已卸载后全新安装 2.0.1；标准版与 Shizuku 版 2.0.1 可并存。旧 2.0.0 APK 已从 `dist-android` 删除，发布目录与 Pixel 均只保留 2.0.1。
- 最终构建命令：`powershell -NoProfile -ExecutionPolicy Bypass -File Build-Android.ps1`（交叉编译 Rust JNI，跑两套 flavor 的 JUnit，写入 dist-android 与 .sha256）。结果为 **BUILD SUCCESSFUL**；Rust 重编/校验通过；两套 flavor 各 26 个 JUnit 测试全部通过（LanControlProtocol 2、LanDiscoveryRules 7、LanPairDiagnostics 7、LanPeerClientPair 8、HomePodTxtParser 1、EqPreset 1）。
- 最终 APK 已在 Pixel 上安装并核对版本 2.0.1；SHA-256 与 .sha256 文件一致。

## 3. 问题根因与修复

### 3.1 中枢配对失败（P0）

- **根因**：Windows 防火墙把手机到 TCP 47892 的 SYN 丢弃。pktmon 抓到手机 SYN 到达 Windows Wi-Fi 网卡但无 SYN-ACK；旧的两条 `AirToss` 规则是首次弹窗生成的 Query-User 规则，未匹配当前 `dist\AirToss.exe`。不是配对码、Android HTTP 或保存逻辑问题。
- **修复**：新增最小范围规则 `AirToss Hub TCP 47892` / `AirToss Hub UDP 47893`（固定 `A:\airtossdevelop\dist\AirToss.exe`、仅 TCP 47892 / UDP 47893、仅私有网段 192.168.0.0/16,10.0.0.0/8,172.16.0.0/12、Private+Public）。脚本 `Ensure-LanFirewall.ps1` 可幂等创建/更新；`-RemoveLegacy` 已清理 2 条旧 Query-User 规则，未关闭防火墙、未改其他程序规则。
- **验证**：手机 `GET /ping` 返回 200 与 `protocol:1`；Android 输入 Windows 地址与配对码后显示「已成功配对 AHN-JIAOLONG-15」，Windows `lan_paired_clients` 增加到 1，Android 立即读到 Windows 的播放状态/音量/延迟；Android 远端「断开对方」使 Windows 停止播放。反向 Windows→Android 通过 Windows 命名管道命令 `lan-pair-peer` 配对成功，手机显示「已授权 1 台」，Windows 保存的 Pixel 对端在线、可读取状态。

### 3.2 自动发现（FlClash VPN 下）

- 旧实现只向 255.255.255.255 / 组播发送，VPN 默认网络会吞掉；即使加固发现 socket 绑定，Android 17 上绑定到 Network 的 socket 发送子网广播会阻塞在 `send()`（日志停在 "sending discover"）。
- **最终实现**：`LanPeerClient` 用独立 IPv4 临时端口 sender socket 发送发现（接收仍在 UDP 47893）；`AirTossApp` 启动时 `ConnectivityManager.bindProcessToNetwork(非 VPN 的 Wi-Fi/以太网 Network)` 并把发现 socket 绑定到该 Network + 持有 Wi-Fi MulticastLock；每 4 秒发送一轮，目标为各 LAN 接口定向广播（192.168.1.255）+ 255.255.255.255 + 239.255.47.89；收到 announce 即更新列表；本机地址只显示真实 LAN IPv4（Pixel 上仅 192.168.1.157，不再显示 198.18.0.1 / 10.134.96.238）。
- **验证**：Pixel 日志（`adb logcat -s AirTossLan`）：`bindProcessToNetwork=true network=222`、`discovery socket bound to LAN network 222`、`beacon started; targets=[192.168.1.255, 255.255.255.255, 239.255.47.89]`、`sending discover` → `discover round sent` → `announce from 192.168.1.126:47892`；移除已配对设备后，中枢页无需手动操作即在数秒内显示「AHN-JIAOLONG-15 · Windows · 未配对」；点「输入 6 位配对码」进入配对弹窗（自动带入 192.168.1.126:47892）。

### 3.3 Shizuku 捕获 `Cannot create AudioRecord`（P0）

- **根因（Pixel 8 Pro / Android 17 logcat）**：`AudioFlinger ... EX_SECURITY ... createFromTrustedUidNoPackage ... invalid attr AttributionSourceState{uid:2000, packageName: com.airtoss.android}` → `AudioRecord error code -20`。UserService 运行在 UID 2000（shell），录音归因包名却是宿主包 `com.airtoss.android`，不是 UID 2000 拥有的包；2.0.1 草稿的 `createPackageContext("com.android.shell")` 无效。
- **修复**：`ShizukuAudioService` 新增 `ShellAttributionContext`（`ContextWrapper`）：`getPackageName/getOpPackageName = com.android.shell`、`getAttributionSource() = AttributionSource.Builder(Process.myUid()).setPid(Process.myPid()).setPackageName("com.android.shell")`、`getDeviceId()=0`、application/attribution/configuration context 均返回自身；并在进程主 Looper 上构建 `REMOTE_SUBMIX AudioRecord`（Binder 线程无 Looper，主 Looper 构造满足 AppOps 钩子）。未使用 ActivityThread 反射补丁。
- **验证**：日志 `AirTossShizuku: creating REMOTE_SUBMIX record · API 37 · uid=2000 pkg=com.android.shell` 与 `AudioSvc.RecMon: ... uid:2000 ... src:REMOTE_SUBMIX ... pack:com.android.shell`；连接后进入「正在播放」，记录页 P95 ≈ 30 ms、欠载个位数；停止后重新连接成功（新 UserService 进程重建 AudioRecord）；作为从设备接受 Windows 直连接力后同样进入「正在播放」（P95 38.8 ms）。

### 3.4 Android 系统授权流程与接力顺序（P0）

- **系统弹窗**：Android 17 上无参 `createScreenCaptureIntent()` 默认选中「共享一个应用」（2.0.0 复现；需手选「共享整个屏幕」才能正常采集）。2.0.1 在 API 34+ 使用 `MediaProjectionConfig.createConfigForDefaultDisplay()`。真机弹窗直接显示「共享整个屏幕」+ 取消/共享屏幕；接受后开始采集并显示「正在播放」。
- **接力顺序修复**：AirTossApp 增加 `armHandoff/clearHandoff/consumeHandoffFor`；UI 不再直接 POST `/v1/handoff-release`。`AirTossStreamService` 仅在手机采集启动成功且 native 会话返回句柄后，一次性消费登记并异步 POST 释放原端；取消/拒绝/采集失败/引擎启动失败/授权被撤销/停止服务都不释放。MainActivity 对投影授权结果、RECORD_AUDIO 拒绝、弹窗取消、服务启动失败均清理登记。
- **验证（手机记录页时间线）**：
  - Shizuku 直连：`23:23:05 已登记接力` → `23:23:06 开始连接 … SHIZUKU_SUBMIX` → `23:23:06 手机采集已启动，正在通知原设备…` → `23:23:07 原设备 AHN-JIAOLONG-15 已释放播放，接力完成` → `23:23:07 AirPlay 2 推流已建立`；Windows 由「正在播放」变为「未连接」，手机正在播放（P95 30.3 ms）。
  - 系统投影直连：`23:26:18 已登记接力 → 已获得系统音频捕获授权 → 开始连接 … MEDIA_PROJECTION → 手机采集已启动，正在通知原设备 → 系统音频捕获已启动` → `23:26:19 原设备已释放播放 → AirPlay 2 推流已建立`；Windows 停止，手机 P95 32.8 ms。
  - Windows 发起、手机弹出「接力到手机」：点「取消」后 Windows 仍在播放（active=true）；点「授权并接力」→ 整屏弹窗 → 接受后 Windows 才释放（`23:27:48–49` 同顺序），手机进入播放。
  - RECORD_AUDIO 权限弹窗点「不允许」：记录 `已取消系统音频捕获授权，原设备继续播放`，Windows 仍在播放、无释放调用。
  - 系统运行中「停止共享」：记录 `系统音频捕获已停止（授权被撤销或系统中断）`、`会话已停止`，状态回「未连接」，Windows 不受影响。
  - 普通连接（无接力登记）：系统投影连接成功并在手机播放，Windows 保持未连接，无 release 调用。
  - Windows 直连接力（Android 为 Shizuku 就绪状态，Windows 端发起）：Windows 先停自身后 Android 直接启动采集并播放成功（P95 38.8 ms）；此路径 Windows 在请求前自行停止，若手机采集随后失败不会自动恢复 Windows（Windows 宿主既有行为，本次未改 Windows）。

### 3.5 远端音量与延迟

- Android 中枢控制 Windows：对方音量 6% → 拖到 28%（Windows 状态 Volume=28）；对方目标延迟 181 → 160（Windows 状态 Latency=160，Android 显示「已发送延迟设置」与 160 ms）。
- Windows 中枢控制 Android（经 Windows 命名管道 `lan-peer-volume` / `lan-peer-latency`）：音量 40%、延迟 180 ms，Android 界面显示 40% 与目标延迟 180 ms；Windows 刷新后看到 volume=40、latency=180。Android 延迟语义为下次连接生效（界面明确提示「Android 端目标延迟在下次连接时生效」；播放中显示「下次连接延迟」与「新延迟将在下次连接时生效，当前播放不受影响」）。
- Android 本地延迟滑杆范围 60–600 ms（便于 120–300 预设）；若历史保存值 >600 仍显示原值，拖动会归一到 ≤600（已知小限制）。

### 3.6 界面重排

- 新 UI：Windows V2 风格浅紫画布 + 白色 20dp 圆角卡片 + 1dp 描边 + 蓝色主色；独立浅/深色配色；大标题/分组小标题/大号数值；底部悬浮 5 项导航（播放、混音台、中枢、记录、设置）+ 选中胶囊；页面切换 200–220 ms 淡入 + 16dp 方向滑动；安全区/键盘适配；弹窗键盘弹出时保持全部字段可见。
- 覆盖：播放（空闲/系统捕获播放/Shizuku 播放/错误与回退/设备空态）、中枢（开启/关闭/已配对在线/播放中/未配对发现/滚动后的远端音量/延迟/移除/底部提示）、混音台（简版 + 十一行精细 EQ）、记录、设置、手动添加 HomePod 弹窗、配对弹窗（初始/键盘/校验/错误内嵌）、接力确认弹窗、Android 整屏授权弹窗、浅色与深色。
- 已按 Pixel 8 Pro 448×997 dp 实机截图检查；无横向溢出；可点击目标 ≥ 48dp；截图见 `docs/screenshots-2.0.1/`（配对码区域已遮盖）。

## 4. 未验证 / 已知限制

1. **未做人耳听音确认**：HomePod 出声通过引擎「AirPlay 2 推流已建立」事件、PCM 采集队列/欠载指标、HomePod 音量/延迟回读与 Windows 对流状态验证；没有录音回放或人耳听音。建议用户现场播放一次音乐确认听感。
2. **429 真机锁**：单测覆盖 429 文案与限速；真机只验证了错误配对码的 403 内嵌提示（输入 111111 → 「配对码不正确（HTTP 403）…」）与正确配对码成功，未在真机连续输错 5 次触发 429 锁定。
3. **Shizuku 异常路径**：未授权状态已观察（重装后「Shizuku 运行中 · 未授权」）；Shizuku 服务未运行、授权被拒、以及强制 Shizuku 采集失败后点「改用系统捕获」重试未在本轮最终版真机强制复现（早期 2.0.1 草稿在修复归因前观察过失败提示 +「改用系统捕获」按钮；最终代码路径已审查）。建议现场按「设置 → Shizuku 授权 → 停用 Shizuku」再验证一次回退。
4. **Android 延迟下次连接生效**：界面与远端回读已验证，未在重连前后用引擎日志/测量对比实际缓冲变化。
5. **Windows 发起直连且 Android 可直接连接（Shizuku 就绪）**：Windows 会先停止自身再请求手机；若手机随后采集失败不会自动恢复 Windows（既有 Windows 行为，本次未改 Windows）。手机侧所有需要授权的接力路径已保证取消/拒绝/失败时原端继续播放。
6. **Windows 宿主未改动**：桌面快捷方式仍指向 `A:\airtossdevelop\dist\AirToss.exe`；Windows 端配对/接力/音量延迟通过其命名管道命令（与 UI 同一命令路径）驱动验证，未在 Windows 界面上逐步点选。Windows 升级/重启后如需入站，请重新运行 `Ensure-LanFirewall.ps1`。
7. **路由前提**：自动发现依赖手机未把局域网流量完全锁进 VPN，且路由器未开 AP 隔离；不满足时仍可用「添加设备」填 IP + 配对码手动配对（TCP 47892 已验证）。
8. **升级路径**：2.0.0 Shizuku 版因调试签名不同必须卸载后装 2.0.1（会清空本地配对数据，需重新配对）；标准版亦然。

## 5. 截图索引（docs/screenshots-2.0.1）

| 文件 | 内容 |
| --- | --- |
| 01-play-idle.png | 播放页空闲 |
| 02-play-active-shizuku.png | Shizuku 播放中（含远端下发的音量 40%、下次连接延迟 180 ms 提示） |
| 03-play-active-system.png | 系统捕获播放中 + 三项指标 |
| 04-mixer-simple.png / 05-mixer-detailed.png | 混音台简版 / 十段精细 EQ |
| 06-add-homepod-dialog.png | 手动添加 HomePod 弹窗 |
| 07-pair-dialog.png / 08-pair-wrong-pin.png | 配对弹窗 / 错误配对码内嵌提示 |
| 09-hub-paired.png | 中枢（已配对在线，配对码已遮盖） |
| 10-hub-dark.png | 深色中枢（配对码已遮盖） |
| 11-hub-unpaired-discovery.png | 自动发现到未配对 Windows（配对码已遮盖） |
| 12-hub-scrolled.png | 中枢设备卡片下半部分（音量/延迟/断开/移除；配对码已遮盖） |
| 13-hub-off.png | 中枢关闭状态 |
| 14-settings.png | 设置（捕获方式、Shizuku 授权、版本 2.0.1） |
| 15-history-handoff.png | 记录页：Shizuku 接力释放顺序与链路指标 |
| 16-projection-whole-screen.png | Android 17 整屏授权弹窗（默认「共享整个屏幕」） |
| 17-inbound-handoff-dialog.png | Windows 发起的「接力到手机」确认弹窗（配对码已遮盖） |

\* 深色播放页未单独截图，深色主题由深色中枢与共享组件验证；其余页面均为浅色。
