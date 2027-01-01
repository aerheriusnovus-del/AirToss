# AirToss 2.0 安卓与多端中枢

> **版本提示（2.1.0）**：AirToss Android 2.1.0 已合并为**单一 APK**（`com.airtoss.android`，versionCode `210`，Android 10+ ARM64），内置 Shizuku 能力，Shizuku 不可用或采集失败时回退系统授权捕获，不再提供独立的 `com.airtoss.android.standard` 标准版安装包。下文第 1–4 节保留 2.0.1 时期的标准版 / Shizuku 版双包记录，作为历史验证说明；安装与升级请以 [迁移到 AirToss 2.0](migration-2.0.md#android) 和 [CHANGELOG](../CHANGELOG.md) 为准。

以下为 2.0.1 时期的两套 APK 说明：两套都适用于 Android 10 及以上的 ARM64 手机。它们使用不同的包名，可以并存。两套都需占用同一个中枢端口，测试时只在其中一套开启中枢。

| 版本 | 包名 | 音频捕获 |
| --- | --- | --- |
| 标准版 | `com.airtoss.android.standard` | Android 系统授权的 AudioPlaybackCapture |
| Shizuku 版 | `com.airtoss.android` | 已启动并授权的 shell UserService，可切回系统授权捕获 |

## 2.0.1 安装与升级

- 本地 APK 由 Android 调试证书签名。**2.0.1 的调试签名证书与 2.0.0 不同**（构建机的调试 keystore 已重建，旧 2.0.0 APK 由旧调试密钥签名）。
- **Shizuku 版必须先卸载旧 2.0.0 再安装 2.0.1**：包名同为 `com.airtoss.android`，但签名不同，系统会拒绝覆盖安装（签名不一致）。卸载会清除该应用的本地数据（已配对设备、配对码、本机设备标识等），安装后需要重新配对；如需保留旧数据请先自行备份。
- **标准版可并存**：包名 `com.airtoss.android.standard` 与 Shizuku 版不同。如果手机上装有旧 2.0.0 标准版，同样因签名不同，需要先卸载旧标准版再安装 2.0.1 标准版；未安装旧标准版时，2.0.1 标准版可直接与 2.0.1 Shizuku 版并存、在同一手机上分别开启中枢测试（同一时间只开一套）。
- 验证状态（最终版）：Pixel 8 Pro 已卸载旧 2.0.0 Shizuku 版并安装 2.0.1 标准版 + Shizuku 版（手机上无 2.0.0 残留）；`dist-android` 已删除旧 2.0.0 APK，只保留 2.0.1；两份最终 APK 的版本（2.0.1 / 201）与 SHA-256 已核对，详见 [android-2.0.1-verification.md](android-2.0.1-verification.md)。

## 配对与接力

1. 把手机、电脑、HomePod 连到同一个可信家庭局域网。电脑和手机分别在 AirToss「中枢」打开本机控制。
2. 在两端的「添加设备」中，分别使用对方的本机地址与配对码。配对码给出访问该端的授权，双向授权可供手机确认后请求原端释放音箱。
3. 若自动发现被路由器隔离或手机 VPN 影响，通过本机地址和 TCP 47892 手动配对。设备换了 IP 时重新配对。Windows 入站仅需本程序在局域网接收 TCP 47892 和 UDP 47893：TCP 47892 用于配对和 `/v1/*` 控制，UDP 47893 仅用于设备发现。
4. 两端都发现同一台 HomePod 后，可以从中枢发起接力。标准版及 Shizuku 未就绪时，在手机上打开 AirToss、接受接力请求，再完成 Android 系统授权。取消或拒绝授权时原设备继续播放（详见「接力顺序与取消/拒绝行为」）。
5. Shizuku 直连需要 Shizuku 已启动并授权、AirToss 在前台或已有播放服务，采集期间保持 Shizuku 运行。连接状态以收到播放确认后的设备卡片为准。
6. 安卓的目标延迟设置在下次连接时应用；Windows 主机走自己的延迟设置流程（Windows 状态 `live_latency=true`，Android `live_latency=false`）。Android 记录页的采集到发送指标与 HomePod 实际出声延迟不同。

Android 采集的是允许采集的系统媒体流，混音台的音量和均衡器作用于整条 HomePod 音轨。标准版的应用可捕获性与扬声器行为由 Android 和播放应用决定。Windows 按应用分流、WASAPI、桌面快捷键和实时智能平滑延迟没有移植到 Android。

## 手动配对与故障排查

### 1. 先确认网络

- 手机与电脑连接同一 Wi-Fi（同一 SSID/子网，例如都在 `192.168.1.x`），不要使用访客网络；路由器开启「AP 隔离 / 客户端隔离」时设备之间无法互访。
- Windows 可能同时存在 WLAN、VPN（如 FlClash 的 `198.18.0.1`）、WSL/Hyper-V 虚拟网卡等地址。手动配对和 `Ensure-LanFirewall.ps1` 输出的测试地址应使用 WLAN/以太网的 IPv4 地址（如 `192.168.1.126`），不要填 VPN 或 vEthernet 地址。
- 手机端同理：2.0.1 的「本机地址」只显示 Wi-Fi/以太网的私有 IPv4，已排除 TUN/PPP/WG、移动数据（`rmnet`/`ccmni` 等）、`198.18.0.0/15` 基准测试段、回环和链路本地以外的非私有地址；因此不再把 FlClash 的 `198.18.0.1`、移动数据的 `10.x` 显示成本机中枢地址。（Pixel 真机已验证：仅显示 `192.168.1.157`。）

### 2. Windows 防火墙

在 Windows 上以**管理员** PowerShell 运行（脚本要求管理员权限）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1
# 可选：同时清理旧的宽泛 'AirToss' Query-User 规则
powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1 -RemoveLegacy
```

脚本会创建/更新两条入站允许规则（可重复运行，结果一致）：

| 规则名 | 协议/端口 | 程序 | 远程地址 | 配置文件 |
| --- | --- | --- | --- | --- |
| `AirToss Hub TCP 47892` | TCP 47892 | `<项目根>\dist\AirToss.exe` | `192.168.0.0/16,10.0.0.0/8,172.16.0.0/12` | `Private,Public`，已启用，Allow |
| `AirToss Hub UDP 47893` | UDP 47893 | `<项目根>\dist\AirToss.exe` | 同上 | 同上 |

- 脚本不会关闭 Windows 防火墙，也不会修改其他程序的规则；运行后会打印结果规则、精确的 `http://<LAN IP>:47892/ping` 手机测试地址、本机 `curl.exe` 检查命令和 47892 监听状态。
- **本机曾出现的问题**：旧规则是首次运行弹窗生成的 `AirToss` Query-User 规则（绑定旧的 `airtoss.exe`、仅 Public、协议端口与远程地址均为 Any）。它们没有匹配当前的 `dist\AirToss.exe`，手机到 Windows 的 TCP 47892 SYN 到达网卡后没有 SYN-ACK，表现为配对超时。`-RemoveLegacy` 只删除显示名恰为 `AirToss` 且内部名含 `Query User` 的旧规则，不影响 `airtoss-engine` 等其他规则。本机已清理这 2 条旧规则，只保留上面两条按程序与局域网范围限定的 Hub 规则。
- 不要用关闭防火墙、放行所有程序或 Any 端口/Any 远程地址的方式绕过问题。

### 3. 用 IP 手动配对与连通性测试

1. 在电脑 AirToss「中枢」页查看本机地址（例如 `192.168.1.126`）与端口 `47892`；在手机「添加设备」中填写该 IPv4、端口 `47892` 和电脑上显示的 6 位配对码。
2. 在手机浏览器（同一 Wi-Fi）打开 `http://<电脑 LAN IP>:47892/ping`。正常返回 JSON，包含 `"app":"AirToss"` 和 `"protocol":1`。
   - 浏览器也打不开：检查 IP 是否正确、两端是否同一 Wi-Fi、防火墙规则是否生效、路由器是否开启 AP 隔离、手机/电脑 VPN 是否拦截局域网流量。
   - 浏览器能打开但配对失败：查看手机提示的具体原因（见下表）。
3. 手动配对只依赖 TCP 47892；UDP 47893 仅用于自动发现。

### 4. 配对错误提示（2.0.1）

| 手机提示（要点） | 含义与处理 |
| --- | --- |
| 连接超时（…）：同一 Wi-Fi、Windows 防火墙 TCP 47892、核对 IP | 手机到电脑的 TCP 握手没有完成。确认同一 Wi-Fi；在电脑以管理员运行 `Ensure-LanFirewall.ps1`；核对填写的 IP；手机开启 VPN 时确认其未拦截局域网。 |
| 对方未开启 AirToss 中枢或端口未监听 | 连接被拒绝：电脑上的 AirToss 未启动、未开启「局域网中枢」，或端口不是 47892。 |
| 地址无效：请输入对方电脑的局域网 IPv4 地址… | 地址不是可信私有 IPv4（如填了公网地址、主机名或格式错误）。填写电脑 WLAN 地址，如 `192.168.1.126`，端口 `47892`。 |
| 无法到达对方地址… | 没有路由（`No route to host` / network unreachable）：检查同一 Wi-Fi、IP 与 VPN。 |
| 配对码不正确（HTTP 403）：请核对最新 6 位配对码 | 对方返回 403。核对对方屏幕上**最新**显示的 6 位配对码；刷新配对码后旧码立即失效。 |
| 配对失败次数过多（HTTP 429）：请 1 分钟后重试 | 同一来源 IP 连续失败过多被临时锁定（约 1 分钟），等待后重试。 |
| 对方拒绝访问（HTTP 401）：请重新配对 | 凭据无效或已撤销，需重新配对。 |
| 配对请求格式错误（HTTP 400） | 请求缺少配对码或客户端标识，或对方版本不匹配；确认对方为 AirToss 2.0.1 或更新版本。 |
| 对方返回错误（HTTP 4xx/5xx）… | 其他 HTTP 错误（如 404 地址/端口不是 AirToss、5xx 对方内部错误、503 对方正忙）；按提示核对版本/地址、稍后重试。 |
| 配对成功但对方未返回授权令牌 / 数据不完整（缺少设备标识） | 端口指向了其他服务，或对方为旧版/不兼容版本；确认对方为 AirToss 2.0.1 或更新版本（协议 v1）。 |
| 与对方通信中断… | 连接中途被重置或断开：确认对方中枢仍在运行、同一 Wi-Fi 且防火墙已放行 TCP 47892。 |

配对失败提示只使用固定文案与输入的地址/端口，**不会回显服务端错误正文、配对码或令牌**。

### 5. 配对码与令牌安全

- 6 位配对码和配对成功后返回的 Bearer 令牌都是访问凭据。不要截图、复制或发送包含配对码/令牌的界面、日志、抓包或聊天记录；本文件不包含任何真实配对码或令牌。
- 配对码可随时在「中枢」页刷新（旧配对码立即失效）；不再信任某台设备时使用「撤销全部授权」或移除该设备。怀疑泄漏时，刷新配对码并撤销已有配对。
- Android 客户端不打印配对码或令牌；诊断信息只含错误类别、HTTP 状态码、地址与端口。

## 自动发现、VPN 与 AP 隔离

- 2.0.1 手机端在中枢开启期间，会**每约 4 秒**发送一轮 UDP 发现：目标是每个可用 LAN 接口的**定向子网广播地址**（如 `192.168.1.255`）、`255.255.255.255` 和组播 `239.255.47.89`。每个目标独立发送并单独捕获异常，一个目标失败不会中断其余目标。点击「刷新」会立即再发一轮，与周期发现共用同一实现。
- 接收仍绑定 IPv4 `0.0.0.0:47893`；对端 `announce` 回复到 `47893`，收到 `announce` 会更新已发现设备并刷新列表；手机收到 `discover` 仍向来源地址回复 `announce`。**发送**使用独立的 IPv4 临时端口 sender socket：在 Android 17 上把 socket 直接绑定到某个 `Network` 后发送子网广播会阻塞在 `send()`（实测日志停在「sending discover」），因此接收 socket 绑定 LAN `Network`，发送走进程级 `bindProcessToNetwork` 的 sender socket。Windows 端发现行为未改。
- 手机开启 VPN（如 FlClash TUN，`198.18.0.1`）时，受限广播和组播会被 VPN 默认网络吞掉；2.0.1 启动时将进程网络绑定到非 VPN 的 Wi-Fi/以太网 `Network`，把接收 socket 绑定到该 `Network`，并持有 `WifiManager.MulticastLock`（`LanPeerClient.setSocketBinder` / `setMulticastLockProvider` 两个钩子由 `AirTossApp` 启用）。
- 如果 FlClash 仍把局域网流量路由进 TUN，或路由器开启 AP 隔离，自动发现仍可能失败。此时使用 IP + 端口手动配对（走 TCP 47892）；手机浏览器打开 `/ping` 可区分「网络可达但发现不到」与「网络不可达」。
- 验证状态（Pixel 8 Pro + FlClash，最终版）：**自动发现通过**。日志 `AirTossLan` 显示 `bindProcessToNetwork=true network=222`、`discovery socket bound to LAN network 222`、`beacon started; targets=[192.168.1.255, 255.255.255.255, 239.255.47.89]`、`discover round sent`、`announce from 192.168.1.126:47892`；移除已配对设备后，中枢页数秒内显示「AHN-JIAOLONG-15 · Windows · 未配对」，点「输入 6 位配对码」可直接配对。手动配对、错误配对码 403 内嵌提示、正确配对码成功均已在真机验证；429 仅单测。

## 接力顺序与取消/拒绝行为

- **释放顺序**：2.0.1 只有在手机采集真正启动成功（系统捕获或 Shizuku 采集已运行，且 native 会话已启动）之后，才向原设备 `POST /v1/handoff-release` 释放音箱。UI 不再提前发送释放请求，而是调用 `app.armHandoff(...)` 登记；服务在采集启动成功后一次性消费该登记。普通连接没有登记接力，永远不会释放原设备。
- **取消/拒绝/失败不释放原设备**：用户在系统音频捕获弹窗或录音权限弹窗点取消/拒绝、系统弹窗无法打开、采集初始化失败、接力登记超过 120 秒过期、目标 HomePod 已变化、手机局域网中枢已关闭或原设备配对信息已失效时，都不发送 `/v1/handoff-release`，原设备继续播放，手机端同时提示原因。
- 如果释放通知 POST 失败（例如原设备网络中断），手机端记录失败日志，原设备可能继续播放；不会把失败当作成功。
- 直接 Shizuku 路径同样先登记再由采集服务在启动成功后释放，UI 不再直接 POST `/v1/handoff-release`。
- 验证状态（Pixel 真机）：Shizuku 直连、系统投影直连、Windows 发起弹窗取消/接受、RECORD_AUDIO 拒绝、运行中「停止共享」、普通连接均按上述顺序通过；记录页时间线见 [android-2.0.1-verification.md](android-2.0.1-verification.md)。Windows 直连（Android `can_connect=true`）时 Windows 会在请求前先停自身（既有 Windows 行为，本次未改 Windows）。

## Android 14+/17 系统捕获与整屏选择

- Android 14+ 的 MediaProjection 弹窗默认可能是「共享一个应用」。2.0.0 在 Android 17 上需要手动选择「共享整个屏幕」再点「共享屏幕」；此前 2.0.0 手动选整屏后可正常播放（本地队列约 31 ms），但若停留在默认的「共享一个应用」，只能捕获所选应用及其音频，可能出现只听到单个应用的声音。
- 2.0.1 在 API 34+ 改为直接请求整屏：`MediaProjectionManager.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())`；低版本仍使用无参调用。界面/日志保留兜底提示：若仅听到单个应用的声音，重新连接并在系统弹窗中选择整屏。
- 系统捕获需要授予录音权限与 MediaProjection 授权；其他录屏/投屏应用或系统限制可能导致 AudioRecord 初始化/读取失败，此时关闭其他录屏/投屏应用后重新授权。
- 验证状态（Pixel 真机）：弹窗直接显示「共享整个屏幕」+ 取消/共享屏幕（无「共享一个应用」默认项）；接受后「正在播放」，系统捕获 P95 约 29–33 ms；取消保持原端播放；运行中「停止共享」能回到未连接并给出重新授权提示。

## Shizuku 捕获（Android 17）

- 使用条件：安装并启动 Shizuku（无线调试模式或 adb 启动），在 AirToss 中授予 Shizuku 权限；**采集期间保持 Shizuku 运行且授权有效**。Shizuku 版通过 `com.android.shell`（UID 2000）的 UserService 使用 `REMOTE_SUBMIX` 直接采集系统输出；由远端发起的手机端连接还要求 AirToss 在前台或已有播放服务（对应 `can_connect`）。
- Android 17 归因问题与修复：AudioFlinger 会校验录音调用方身份。2.0.0 与早期 2.0.1 在 Pixel 8 Pro（Android 17）上出现 `AudioFlinger EX_SECURITY ... packageName com.airtoss.android`，AudioRecord 错误码 -20，抛出 `Cannot create AudioRecord`（`setContext(createPackageContext("com.android.shell", 0))` 仍失败）。2.0.1 最终版在 `ShizukuAudioService` 中使用 `ShellAttributionContext`（`ContextWrapper`：包名/opPackage 均为 `com.android.shell`，`AttributionSource.Builder(Process.myUid()).setPid(Process.myPid()).setPackageName("com.android.shell")`，`getDeviceId()=0`），并在进程主 Looper 上构建 `REMOTE_SUBMIX AudioRecord`；无需 ActivityThread 反射补丁。
- 回退：Shizuku 未运行、未授权或采集失败时，改用「系统捕获」（MediaProjection 整屏授权）。Shizuku 采集失败提示会引导改用系统捕获；Shizuku 服务中途停止时也会提示回退。
- 验证状态（Pixel 真机）：**通过**。日志 `AirTossShizuku: creating REMOTE_SUBMIX record · API 37 · uid=2000 pkg=com.android.shell`、`AudioSvc.RecMon ... src:REMOTE_SUBMIX ... pack:com.android.shell`；连接后「正在播放」，P95 约 30 ms；停止后重连成功；Windows 发起的直连接力也成功。Shizuku 未授权状态已观察；服务未运行/强制失败后「改用系统捕获」重试未在最终版真机强制复现（见验证记录限制）。

## 延迟

- 安卓的目标延迟设置在下次连接时应用（Android 状态 `live_latency=false`），Windows 主机会走自己的延迟设置流程（Windows 状态 `live_latency=true`）。Android 记录页的采集到发送指标与 HomePod 实际出声延迟不同。2.0.1 未改变该语义。
- 真机验证：Android 中枢设置 Windows 音量 28%、延迟 160 ms 生效（Windows 状态回读）；Windows 中枢设置 Android 音量 40%、延迟 180 ms，Android 界面回读并在播放中提示「新延迟将在下次连接时生效，当前播放不受影响」。

## 网页中枢接入与 API 契约

### 局域网控制协议（v1，TCP 47892）

基础地址 `http://<设备局域网 IP>:47892`，协议版本 `1`。仅面向可信家庭局域网，使用明文 HTTP，不提供 TLS、跨站访问或公网暴露；不要把 47892/47893 映射到公网。

| 方法与路径 | 鉴权 | 请求体 | 成功响应 | 主要错误 |
| --- | --- | --- | --- | --- |
| `GET /ping` | 无 | — | `200 {app:"AirToss", device_id, device_name, platform, protocol:1, requires_pair:true}` | — |
| `POST /pair` | 无 | `{pin, client_id, client_name, platform}` | `200 {token, device_id, device_name, platform}` | `400` 缺少配对码/客户端标识；`403` 配对码不正确；`429` 失败次数过多，约 1 分钟后重试 |
| `GET /v1/state` | Bearer | — | `200` 状态对象（见下） | `401` 未配对或凭据失效 |
| `POST /v1/connect` | Bearer | `{id?, force?, source_receiver_id?}` | `200 {ok:true, state}`（已受理） | `400`；`409 {error}` 冲突/未就绪 |
| `POST /v1/disconnect` | Bearer | — | `200 {ok:true, state}` | `409 {error}` |
| `POST /v1/handoff-release` | Bearer | `{receiver_id?}` | `200 {released:true, state}` | `409 {error}`（如原设备已连接其他音箱） |
| `POST /v1/volume` | Bearer | `{value:0..100}` | `200 {ok:true}` | `400 {error:"invalid_volume"}`；`409` |
| `POST /v1/mute` | Bearer | — | `200 {ok:true}`（切换静音） | `409` |
| `POST /v1/latency` | Bearer | `{value:0..2000}` | `200 {ok:true}` | `400 {error:"invalid_latency"}`；`409` |

- 鉴权：`Authorization: Bearer <token>`。token 只在 `/pair` 成功响应中返回一次，服务端只保存其哈希；缺失、失效或已撤销返回 `401 {error}`。
- `/pair` 失败限速按来源 IP：默认 1 分钟内累计 5 次失败后锁定 1 分钟，锁定期间返回 `429`（Android 与 Windows 实现一致）。
- 未知路径返回 `404 {error:"not_found"}`；已知路径方法不符返回 `405 {error:"method_not_allowed"}`；Windows 并发已满时可能返回 `503 {error:"busy"}`；请求头/体过大或截断返回 `400/413/431`。
- 状态对象字段：`device_id`、`device_name`、`platform`、`active`、`status`、`current_receiver_id`、`current_receiver_name`、`volume`、`latency_ms`、`devices:[{id,name,busy,is_stereo}]`，以及能力字段：
  - `can_connect`：对方当前能否直接开始采集/播放以接受远端连接。Windows 恒为 `true`；Android 仅在 Shizuku 已授权、采集模式为 Shizuku 且 AirToss 在前台或已处于播放状态时为 `true`，否则为 `false`。
  - `can_request_connect`：是否支持以「请求接力、由对方确认」的方式发起连接。Android 恒为 `true`（手机会弹出接力确认，用户确认并完成采集授权后才切换）；Windows 当前为 `false`（`can_connect=true`，可直接接受连接）。
  - `live_latency`：延迟设置是否立即生效。Windows 为 `true`；Android 为 `false`（延迟在下次连接生效）。
- `POST /v1/connect`：`id` 为目标 HomePod 设备 id（可省略表示唯一设备），`force` 为占用忙碌设备；`source_receiver_id` 是发起端当前连接的 HomePod id，Android 用它登记接力请求（当 `can_connect=false` 时需在手机端确认），Windows 忽略该字段。`200` 仅表示请求已受理/已登记，是否真正播放需再查 `/v1/state` 的 `active/status`。
- `POST /v1/handoff-release`：原设备收到后停止播放并返回 `released=true`；`receiver_id` 与原设备当前播放的 HomePod 不一致时返回 `409`，避免误释放。2.0.1 手机端只在自身采集启动成功后才会调用。
- 能力字段的客户端用法：`can_connect=true` 可直接请求；`can_connect=false` 且 `can_request_connect=true` 时提示用户到对方设备确认；`live_latency=false` 时延迟滑杆应说明「下次连接生效」。
- 既有浏览器扩展桥接：`GET http://127.0.0.1:47891/status` 仅监听回环、只读、校验 Host 与扩展 Origin，用于浏览器扩展同步；它不属于局域网 47892 API，也不暴露 `/v1/*` 控制接口。计划中的浏览器适配层仍需放在本机或 HTTPS 网关，由代理负责设备发现和保存配对凭据，网页只访问同源接口；本仓库没有跨站开放接口、公开代理或浏览器端设备凭据保存。

### 2.0.1 配对诊断实现

- 实现位置：`lan/LanPeerClient.kt`（发现、配对与控制）、`lan/LanDiscovery.kt`（地址过滤与定向广播纯规则）、`lan/LanPairDiagnostics.kt`（HTTP 状态与异常到中文提示的映射）。
- 配对错误只使用固定文案加已输入的地址/端口，不回显服务端错误正文、配对码或令牌；UI 直接展示 `e.message`。
- JVM 单测覆盖：广播地址计算、LAN 地址/接口过滤、超时/拒绝连接/无路由/地址错误/IO 中断分类、HTTP 400/401/403/404/429/500/503 提示、成功但缺令牌、数据不完整，以及本地模拟服务上的 403/429/关闭端口/非法地址/成功配对流程。

## 验证状态汇总

完整设备/时间线/截图/限制见 [android-2.0.1-verification.md](android-2.0.1-verification.md)。

| 项目 | 状态 |
| --- | --- |
| 防火墙脚本与规则 | **已验证**：重复运行幂等；`-RemoveLegacy` 只移除 2 条旧 `AirToss` Query-User 规则，22 条 `airtoss-engine` 规则未动；两条 Hub 规则启用且限定程序/端口/局域网范围；`/ping` 返回 `protocol:1`。 |
| Android→Windows 手动配对与反向配对 | **已验证**：Android→Windows 显示「已成功配对 AHN-JIAOLONG-15」、Windows 已授权 1 台、状态/远端断开有效；Windows→Android 通过 Windows 命令路径配对成功、手机显示已授权 1 台。 |
| 自动发现（FlClash 开启） | **已验证**：定向广播 + 进程绑定 Wi-Fi + 独立 IPv4 sender socket；日志 `announce from 192.168.1.126:47892`，界面发现未配对 Windows。 |
| 配对错误提示（403/429 等） | **403 真机验证**（错误配对码在弹窗内显示「配对码不正确（HTTP 403）…」）；正确配对码成功；**429/超时等仅 JVM 单测**，未在真机触发锁定。 |
| 本机地址过滤 | **真机验证**：仅显示 `192.168.1.157`，不再显示 TUN/移动数据地址。 |
| 2.0.1 整屏 MediaProjection 弹窗 | **已验证**：默认「共享整个屏幕」；接受后播放（P95 约 29–33 ms）；取消保持原端；运行中停止共享回退正常。 |
| 接力释放顺序与取消/拒绝行为 | **已验证**：Shizuku 直连、投影直连、入站弹窗取消/接受、RECORD_AUDIO 拒绝、停止共享、普通连接全部符合；时间线见验证记录。 |
| Android 17 Shizuku 采集 | **已验证**：`com.android.shell` 归因 Context + 主 Looper；`REMOTE_SUBMIX` 成功，播放/断开重连/Windows 直连接力通过。未强制复现「Shizuku 失败→改用系统捕获」重试。 |
| 远端音量与延迟 | **已验证**：Android→Windows 音量 28%、延迟 160 ms；Windows→Android 音量 40%、延迟 180 ms；Android 延迟下次连接生效有 UI 提示。 |
| 界面重排（Pixel 8 Pro 448×997dp） | **已验证**：播放/中枢/混音台/记录/设置、弹窗、浅色与深色中枢截图见 `docs/screenshots-2.0.1/`（深色播放未单独截图）。 |
| 2.0.1 最终 APK 构建、安装与校验 | **已验证**：Rust JNI + 每 flavor 26 个 JUnit 全过；两份 APK 写入 `dist-android`，SHA-256 与 `.sha256` 一致，Pixel 已安装 2.0.1/201。 |
| 人耳听音确认 / 真机 429 / Shizuku 强制失败回退 | **待现场验证**（见验证记录「未验证/已知限制」）。 |

## 构建

在开发根目录运行 `Build-Android.ps1`，默认交叉编译 Rust、运行两套 JUnit 测试，再将两份 APK 和 SHA-256 写入 `dist-android`。修改 Kotlin 或资源后可以用 `-SkipRust` 复用当前已构建的 arm64 原生库；只做编译检查可加 `-SkipTests` 并用 `-OutputDir` 指向暂存目录。

防火墙脚本 `Ensure-LanFirewall.ps1` 仅用于 Windows 发布目录 `dist\AirToss.exe`，不会在构建时自动运行；部署新版 Windows 程序后如规则缺失，请以管理员身份重新运行。
