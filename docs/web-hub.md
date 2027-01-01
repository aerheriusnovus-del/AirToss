# AirToss 局域网网页中枢（Web Hub）

网页中枢是 AirToss 的**浏览器控制面**：在同一台 Windows 主机的浏览器（Loopback HTTP）或可信专用局域网内的浏览器（HTTPS）上查看发送端、音箱和混音器状态，执行连接、断开、音量、混音和接管命令。

边界与现状（如实声明）：

- 只做控制面，不传 PCM/RTP，不让浏览器直连 HomePod 或 Rust 引擎，也不作为 Session 0 服务运行。浏览器命令经宿主管道进入唯一的 `TrayHost` 实例。
- 默认**全部关闭**：`WebHubEnabled=false`（本机 Loopback HTTP）与 `WebHubLanEnabled=false`（局域网 HTTPS）。
- 原有 `LanControlServer`（TCP 47892 明文 `/ping`、`/pair`、`/v1/*`）仍是原生多端互联接口，与网页中枢 `/api/v1/*` 相互独立；本次没有重写它。
- 没有对真实 HomePod、真实 Android 手机或跨机器浏览器做过端到端实测；当前验证范围是自动化测试（见文末）。Android 适配器已接入现有 LAN 传输，但"支持"仅指接口映射诚实，不代表真机验收。

## 启用与配置

在 AirToss 主窗口「中枢」页底部的「局域网网页中枢（浏览器控制面）」卡片中操作：

| 控件 | 说明 |
| --- | --- |
| 启用本机网页中枢（仅 Loopback HTTP） | 对应 `WebHubEnabled`，默认关闭。仅监听回环地址，端口 `WebHubPort` 默认 `47910`。 |
| HTTPS 证书指纹 + 保存证书指纹 | 保存在当前用户个人证书存储（`CurrentUser\My`）中含私钥且未过期的证书 SHA-1 指纹；对应 `WebHubCertificateThumbprint`。也支持内部命令 `web-hub-save-cert` 传入 JSON `{ "thumbprint", "pfxPath", "password" }`，PFX 密码用 DPAPI（CurrentUser）保护后保存。 |
| 开启 LAN (HTTPS) / 关闭 LAN | 对应 `WebHubLanEnabled`，默认关闭；端口 `WebHubLanPort` 默认 `47911`。若输入框里填了新指纹，会先保存证书再启动。 |
| 打开本机网页 | 必要时自动启用 Loopback 服务，并用系统默认浏览器打开本机地址。 |
| 配对确认列表 | 显示待批准浏览器配对请求与「批准」/「拒绝」；不区分角色，批准后统一为管理员。 |
| 已授权浏览器列表 | 显示设备名称、设备 ID、最近活动；「吊销」需二次确认。 |

`config.json` 中相关字段：`webHubEnabled`、`webHubLanEnabled`、`webHubPort`、`webHubLanPort`、`webHubCertificateThumbprint`、`webHubCertificatePfxPath`、`webHubCertificatePasswordProtected`（DPAPI 密文）。

## 配对流程

1. 浏览器打开 `POST /api/v1/pairing/request`（提交 `deviceName`）获得 `pairingId` 与 8 位无歧义配对码（2 分钟有效，服务端只存 SHA-256 散列）。
2. 浏览器用 `POST /api/v1/pairing/confirm` 提交 `pairingId + code`。**主机未批准前即使配对码正确也只返回 `409 pairing_pending_confirmation`，且不扣减失败次数**。
3. 在 Windows 主机的网页中枢卡片里点击「批准」（所有已配对浏览器统一为管理员权限）。
4. 浏览器再次 `confirm`：配对码被一次性消费，签发 32 字节随机设备令牌（服务端只存散列），响应 `Set-Cookie: airtoss_hub=...; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000`，HTTPS 下追加 `Secure`；同时返回 `csrfToken` 与 `deviceId`。
5. 之后所有 POST 必须同时携带 Cookie 和 `X-CSRF-Token` 请求头。

限制与失败处理：

- 每个 IP 每 5 分钟最多 8 次配对请求（超限 `429 rate_limited`）。
- 配对码错误最多 5 次：前 4 次 `403 pairing_code_invalid` 并返回 `attemptsRemaining`，第 5 次 `429 pairing_attempts_exceeded` 并作废本次配对，同 IP 同时锁定 1 分钟。
- 配对确认本身每 IP 每 5 分钟最多 30 次。
- 设备令牌持久化在数据目录的 `web-hub-devices.json`，只存令牌散列与 CSRF token；吊销立即生效并写审计。审计位于内存环与数据目录 `web-hub-audit.jsonl`（只记时间、设备、角色、action、目标、`requestId`、结果、错误码，不记秘密或原始负载）。

### 权限模型：统一管理员

已取消角色权限划分：每个完成配对的浏览器都默认是管理员，可执行全部控制命令（连接/断开/音量/混音）、`receiver.takeover` 强制接管、吊销任意设备凭据和查看审计。旧版本遗留的 `viewer`/`controller` 角色字符串与已保存凭据记录会在加载时自动归一为 `admin`；配对批准接口和页面不再提供角色选择，也不存在只读或禁止接管的角色限制。

## API 概览（`/api/v1/*`）

| 方法与路径 | 认证 | 说明 |
| --- | --- | --- |
| `GET /api/v1/health` | 公开 | 返回 `status`、`protocolVersion`（1）、`epoch`、`tls`、`lan`、`serverTime`。 |
| `POST /api/v1/pairing/request` | 公开 | 申请配对，返回 `pairingId`、`code`、`expiresAt`。 |
| `POST /api/v1/pairing/confirm` | 公开 | 确认配对并签发 Cookie 与 CSRF token。 |
| `GET /api/v1/snapshot[?refresh=1]` | 会话 | 完整快照（含 `senders`、`receivers`、`mixers`、`jobs`、`ownerships`、`devices`、`lastEventId`、`csrfToken`、`principal`、`hubActions`）。 |
| `POST /api/v1/refresh` | 会话 + CSRF | 强制刷新适配器状态并返回快照。 |
| `POST /api/v1/commands` | 会话 + CSRF | 提交命令信封（见下）。长任务返回 `202` 与 `jobId`；同步命令返回 `200`。 |
| `GET /api/v1/requests/{requestId}`（兼容 `/api/v1/commands/{requestId}`） | 会话 | 查询原命令结果；仍在执行或网络中断后用于核对，返回 `202 { status: "accepted_or_running", jobId }` 或原响应。 |
| `GET /api/v1/jobs/{jobId}` | 会话 | 查询长任务。 |
| `POST /api/v1/jobs/{jobId}/cancel` | 会话 + CSRF | 取消任务（终态任务原样返回）。 |
| `GET /api/v1/events` | 会话 | SSE 事件流，见下。 |
| `POST /api/v1/devices/{deviceId}/revoke` | 会话 + CSRF | 吊销设备，请求体必须为 `{"confirm":true}`；吊销自己时同时下发过期 Cookie。 |
| `GET /api/v1/audit` | 会话 | 最近审计记录（最新在前，最多 100 条）。 |
| `GET /`、`/index.html`、`/app.js`、`/styles.css`、`/favicon.ico` | 公开 | 内嵌的静态页面与资源。 |

错误响应统一为 `{ "code": "...", "message": "...", "error": { "code", "message", "retryable", "details" }, "currentRevision", "snapshot" }`；`snapshot` 只在 409 冲突时附带（未认证等早期错误除外）。

常见错误码：`invalid_json`、`invalid_payload`、`unsupported_protocol_version`、`unknown_action`、`invalid_request_id`、`deadline_expired`、`forbidden`、`unauthenticated`、`device_revoked`、`csrf_invalid`、`host_forbidden`、`origin_forbidden`、`unsupported_media_type`、`payload_too_large`、`duplicate_header`、`unsupported_transfer_encoding`、`request_id_payload_mismatch`、`revision_conflict`、`OccupiedConflict`、`stale_fencing_token`、`sender_offline`、`sender_not_streaming`、`sender_not_found`、`receiver_not_found`、`capability_unsupported`、`channel_unavailable`、`channel_not_found`、`engine_failed`、`confirmation_timeout`、`command_timeout`、`rate_limited`、`pairing_pending_confirmation`、`pairing_code_invalid`、`pairing_attempts_exceeded`、`pairing_not_found`、`confirmation_required`、`device_not_found`、`job_not_found`、`request_not_found`、`invalid_cursor`、`too_many_subscriptions`。

### 命令信封

```json
{
  "protocolVersion": 1,
  "requestId": "客户端生成的唯一 ID（≤128 字符）",
  "clientId": "web-client",
  "deviceId": "当前会话的 deviceId",
  "expectedRevision": null,
  "action": "sender.set_volume",
  "payload": { "senderId": "windows-local", "value": 42 },
  "deadline": null,
  "senderId": "windows-local",
  "receiverKey": null,
  "fencingToken": null
}
```

协议版本固定为 `1`；不支持的版本返回 `400 unsupported_protocol_version`，未知 action 返回 `400 unknown_action`。`deadline` 已过期返回 `400 deadline_expired`，且会收敛到服务器默认超时以内（不会无限执行）。

支持 6 个 action：

| action | 类型 | 关键 payload / 字段 | 说明 |
| --- | --- | --- | --- |
| `sender.connect` | 长任务 | `receiverKey`（或顶层 `receiverKey`） | 普通连接，永不强制接管；受占用冲突、`expectedRevision`、`fencingToken` 约束。 |
| `sender.disconnect` | 长任务 | — | 断开并等待发送端进入 `Idle`/`Disconnected`。 |
| `receiver.takeover` | 长任务 | `receiverKey` | 显式强制接管，递增 `fencingToken`（所有已配对浏览器均已统一为管理员，可直接发起）。 |
| `sender.set_volume` | 同步 | `value`（或 `volume`），整数 0–100 | 等待发送端刷新确认后返回 `confirmed:true`。 |
| `mixer.set_gain` | 同步 | `channelId`（或 `id`）、`gain`（有限数 0–100） | 逐应用通道音量；等待发送端确认实际值。 |
| `mixer.set_muted` | 同步 | `channelId`（或 `id`）、`muted`（布尔） | 静音时把通道音量置 0，取消静音恢复上次非零值。 |

### 幂等、版本与长任务

- **幂等**：按 `deviceId + requestId` 缓存结果（默认容量 512、TTL 10 分钟，均有界）。相同 payload 的并发或重复提交只产生一次副作用并返回原响应/原 `jobId`；相同 `requestId` 配不同 payload 返回 `409 request_id_payload_mismatch`。
- **乐观并发**：同步命令与连接/接管接受请求时校验 `expectedRevision`；冲突返回 `409 revision_conflict` 并附带最新 `snapshot`，不执行副作用。revision 只在实体内容实际变化时递增（租约到期时间续期不会造成抖动，混音器通道比较按值比较）。
- **长任务 6 种状态**：`Queued`、`Running`、`Succeeded`、`Failed`、`Cancelled`、`Superseded`。终态不可被晚到的回调覆盖。同一发送端的新 connect/takeover 会取代尚在 `Queued` 的旧 connect/takeover（`Superseded`，并记录 `SupersededBy`）。超时进入 `Failed / command_timeout`；取消进入 `Cancelled`；发送端断线/离线立即使相关任务进入 `Failed / sender_offline`。失败的连接/接管、被取消或被取代的任务都会回滚中枢租约（接管回滚恢复原所有者，但已递增的 `fencingToken` 不回退）。
- 每个发送端串行执行，跨发送端最多 4 个长任务并行、4 个状态刷新并行；HTTP 连接中断不会取消已受理的命令，可用 `/api/v1/requests/{requestId}` 或 `/api/v1/jobs/{jobId}` 核对结果。

### 所有权与 fencing（保守租约）

- 所有权是**中枢进程内存中的保守租约**（默认 90 秒，确认活跃时续期），不是跨进程/分布式强一致锁。进程重启后租约与 `fencingToken` 从当前观测重新建立。
- 立体声成员按 `stereo:{stereoGroupId}` 合并为一个组，共享所有者、`leaseId`、`fencingToken` 与到期时间。
- 普通 `sender.connect` 遇到他人占用返回 `409 OccupiedConflict`（附 `reason`、`ownerSenderId`、`fencingToken` 等）；任意已配对浏览器可显式发起 `receiver.takeover`，立即递增 `fencingToken` 并换新 `leaseId`。
- 带旧 `fencingToken` 的迟到命令（非 connect/takeover）返回 `409 stale_fencing_token`，不产生副作用。
- 租约到期只释放中枢里的排他标记，不会主动掐断音箱上正在播放的音频。
- **断开即释放占用**：通过网页 `sender.disconnect` 断开、在 Windows 端自行断开、或发送端离线/被移除后，中枢会立即清除该发送端持有的租约，接收端 `occupied` 恢复为 `false`、`ownerSenderId`/`leaseId` 归空（保留 `fencingToken` 只增不减），其他发送端可以立刻普通连接，不必等待 90 秒租约自然过期。
- 自动重连（`TryAutoReconnectAsync`）遇到占用或其他所有者时直接返回 `false` 并发布 `ownership.conflict` 事件，不会把普通连接升级为强制接管。
- 第三方或未接入中枢的发送端占用只通过 `Busy`/占用状态展示，不由中枢控制。

### SSE 事件流

`GET /api/v1/events` 响应 `text/event-stream`，首帧 `retry: 2000`，之后每条事件为：

```text
id: 12
data: {"eventId":12,"type":"sender.updated","revision":3,"sessionId":"...","occurredAt":"...","payload":{...}}
```

- `eventId` 在进程内严格递增（从 1 开始），事件环容量有限且优先淘汰遥测事件；游标续传支持 `Last-Event-ID` 头、`X-Last-Event-ID` 头、`?lastEventId=`、`?after=`，以及用于校验进程纪元的 `?epoch=`。
- 事件空洞、游标超前、`epoch` 不匹配时，服务端发送一帧 `{"type":"resync_required","reason":"event_gap|cursor_ahead|epoch_changed",...}` 后关闭该流，客户端应重取快照再重连。
- 慢订阅者不会无限堆积：每订阅队列有界（64），溢出时清空并只发一帧 `resync_required`（`subscriber_overflow`）；遥测事件在待发送队列中按类型合并但保持 `eventId` 递增。
- 心跳为 `: heartbeat` 注释帧；每设备默认最多 4 条、全局最多 24 条并发订阅，超限 `429 too_many_subscriptions`；设备被吊销后其事件流在收到 `device.revoked` 时立即断开。
- 写超时后断开慢连接，不会阻塞其他请求。

## 能力矩阵

| 能力 | Windows 发送端 | Android 发送端 |
| --- | --- | --- |
| connect / disconnect / volume | 支持（真实引擎与混音台） | 支持（映射现有 `/v1/connect`、`/v1/disconnect`、`/v1/volume`；音量仅播放中可用，否则 `409 sender_not_streaming`） |
| mixer（逐应用通道增益/静音） | 支持（真实 `StudioMixer` + `app-rule`；通道 gain 0–100 映射为逐应用通道音量，非活跃应用 `available=false` 并拒绝修改） | **不支持**：`capabilities.mixer=false`，命令返回 `400 capability_unsupported`，页面不显示混音器 |
| takeover | 支持（复用引擎强制连接；普通 connect 不强制） | 仅当对方状态 `can_connect=true`（Shizuku 直连可用）时开放；普通 connect 永远 `force=false`；不支持时返回 `403 capability_unsupported` |
| liveLatency（网页平滑延迟控制） | 状态可展示，但网页中枢当前没有延迟控制 action | **固定 `false`**；Android 延迟设置只影响下次连接，网页不提供延迟控制 |

Windows 混音器修改会轮询桥接状态直到确认值生效（最多 3 秒），未确认返回 `504 confirmation_timeout`；`available=false` 的通道返回 `409 channel_unavailable`；通道不存在返回 `404 channel_not_found`。

Android 适配器不会把传输层返回的 `LiveLatency=true` 透传给网页：能力字段硬编码 `liveLatency=false`、`mixer=false`。如果 Android 侧把 `/v1/connect` 转成手机界面内的确认请求，网页任务会保持 `Running` 直到命令超时，进入明确的 `Failed / command_timeout` 终态（不会永久 `Running`）。

## HTTPS 证书与局域网 (LAN) 要求

- **LAN 必须 HTTPS，没有明文回退**：非 Loopback 绑定缺少证书时 `WebHubServer` 直接拒绝构造；`IsLan=true` 时还需要 `LanPrivateProfileCheck()` 返回 `true`。
- 启动与运行期间检查 Windows Network List Manager：对所有处于连接状态、拥有私有 IPv4 地址的物理 Wi-Fi/以太网网卡（排除 FlClash、TUN/TAP、WSL/Hyper-V 等虚拟与隧道网卡）要求网络类别为 `Private`（专用网络）；任一物理局域网网卡为 `Public` 或域网络、没有候选网卡或 NLM 调用失败都视为不满足（失败关闭）。这样 VPN 虚拟网卡的配置文件不会误伤家庭 Wi-Fi，而处于公用网络的物理网卡仍会阻止启动。每个连接接受时与 SSE 心跳时都会复查；检测到网络配置文件变化会停止 LAN 服务（Loopback 不受影响），**不会回退明文**。
- 证书准备方式（二选一）：
  1. 在当前用户个人证书存储（`certmgr.msc` → 个人 → 证书）导入含私钥的证书，把 **SHA-1 指纹** 粘贴到卡片输入框并保存；
  2. 通过内部命令 `web-hub-save-cert` 提交 `{"pfxPath":"...","password":"..."}`（保存在配置里的密码是 DPAPI CurrentUser 密文）。
  服务端会校验私钥存在且证书未过期。
- **不会自动把自签根证书装入系统受信任根**。手机或其他电脑浏览器访问 LAN 地址时，需要手动导入并信任该根证书（或使用受浏览器信任的证书）；否则会出现证书警告或连接被拒。Loopback 本机浏览器同样需要信任该证书（或忽略告警继续访问）。
- LAN 监听器只接受同源 `Host`（必须带正确端口，不接受 `localhost` 别名，除非显式配置允许）、同源 `Origin`，拒绝跨站 `Sec-Fetch-Site`、`OPTIONS` 预检，从不发送 `Access-Control-Allow-Origin`。

## 安全基线（实现摘要）

- 安全响应头：严格 CSP（`default-src 'self'; script-src 'self'; style-src 'self'; ...`，无 `unsafe-inline`/`unsafe-eval`）、`X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY`、`Referrer-Policy: no-referrer`、`Permissions-Policy`、`Cross-Origin-Resource-Policy: same-origin`、`Cache-Control: no-store`。
- 请求限制：请求头 ≤8KB 且 ≤64 行；请求体默认 ≤16KB（超限 `413 payload_too_large`）；POST/PUT/PATCH 必须 `Content-Type: application/json*`（否则 `415`）；拒绝重复 `Host`/`Origin`/`X-CSRF-Token`/`Authorization`、拒绝 `Transfer-Encoding`。
- 前端资源无内联脚本、无内联样式、无内联事件属性；`app.js` 不使用 `innerHTML`/`outerHTML`/`eval`/`document.write`，全部用 `textContent` 与 DOM 构建。
- 未改动的既有边界：`BrowserBridge` 仍只监听 `127.0.0.1:47891`；命名管道保持 `CurrentUserOnly`；未改 Rust 引擎与 RTP/ALAC/PTP/NTP/平滑延迟核心算法。

## 防火墙

- 原生 LAN 互联规则（TCP `47892`、UDP `47893`）与网页中枢 LAN 规则相互独立。
- `Ensure-LanFirewall.ps1` 现已包含可选参数 `-WebHubLanPort`（默认 `47911`，不能与 47892/47893 冲突），会创建/更新 `AirToss Web Hub TCP <端口>` 入站规则，限定程序为 `dist\AirToss.exe`、远程地址为私有网段，并且**固定 `-Profile Private`**——即使传入 `-AllowPublic`，该规则也不会加入 `Public`；脚本会校验规则配置文件符合预期。
- 脚本需要管理员权限，并且不会关闭 Windows 防火墙或修改其他程序的规则。本机已以管理员执行该脚本并创建 `AirToss Web Hub TCP 47911`（Private，远程地址仅私有网段，程序限定 `dist\AirToss.exe`）；同时把原有 `47892/47893` 规则收紧为仅 Private。需要重新应用时运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Ensure-LanFirewall.ps1
```

## 自动化测试与验证范围

```bash
# 领域/适配器/调度器测试
./.tools/dotnet10/dotnet.exe test Tests/AirToss.Tests.csproj -c Debug --filter "FullyQualifiedName~WebHubDomainTests"
# HTTP/SSE/HTTPS 集成测试（真实 TcpClient + HttpClient，临时端口）
./.tools/dotnet10/dotnet.exe test Tests/AirToss.Tests.csproj -c Debug --filter "FullyQualifiedName~WebHubServerTests"
# 前端纯函数与静态资源 Node 测试
node --test Tests/WebHubFrontendTests.mjs
```

- `WebHubDomainTests`：幂等（同 payload 执行一次、冲突 payload、TTL 与容量淘汰）、`expectedRevision` 冲突回滚、长任务 6 状态（成功/引擎失败/超时/取消/排队取代/断线立即失败/断开成功）、终态不可覆盖、断开/外部断开/断线后立即释放占用与租约、协议校验与统一管理员（旧 viewer/controller 不再受限）、Android 能力硬编码与 `force=false`、Windows 混音 gain/mute 恢复/非活跃通道/延迟确认/确认超时、租约与立体声组 fencing、自动重连不抢占、事件环空洞与 `epoch`/游标超前、慢订阅有界与遥测合并、配对需主机批准、配对码锁定、配对请求限流、吊销与审计、凭据文件只存散列及旧角色记录归一为管理员。
- `WebHubServerTests`：配对与 Cookie 属性、CSRF/设备身份与统一管理员、吊销即断 SSE、配对码耗尽与 429、Host/Origin/Sec-Fetch-Site/OPTIONS/重复头/Transfer-Encoding/415/413/畸形 JSON/协议版本/未知 action、静态资源 CSP、HTTP 连接任务闭环与超时请求不重复执行、任务取消接口、SSE 实时增量/`Last-Event-ID` 续传/`resync_required`（epoch 与游标超前）/非法游标/每设备订阅上限、HTTPS（自签证书 + 自定义信任回调 + `Secure` Cookie + 明文访问 TLS 端口失败）、非 Loopback 无证书 / `IsLan` 无证书 / 非 Private 配置文件拒绝启动。
- `WebHubFrontendTests.mjs`：Android 不显示延迟/混音器、`applyHubEvent` 更新与去重、`resync_required`、占用冲突提取、重试计划去除 `force` 且接管降级为普通连接、所有已登录浏览器均可接管（无只读/权限不足提示）、`MixerCoalescer` 合并拖动与最多一个在途请求、静态资源无内联脚本/样式/事件属性与 HTML sink。
- 未自动化覆盖/未实测的部分：当前用户证书存储指纹路径 `LoadConfiguredCertificate(thumbprint)` 的 SslStream 握手（本机实际使用 PFX + DPAPI 路径，已人工实测 HTTPS 握手成功）、真实网络配置文件切换时 NLM 检查对物理网卡的完整组合、真实手机/HomePod 端到端、原有 47892 LAN 接口与网页中枢的并行真机联调。
- 注意：Windows SChannel 无法使用 `EphemeralKeySet` 私钥完成服务端 TLS 握手，`WebHubTls.LoadConfiguredCertificate` 的 PFX 路径已改为 `UserKeySet | Exportable`；且 `StartWebHubLan` 不再提前 `Dispose` 证书，证书随 LAN 服务停止时才释放（PFX + `UserKeySet` 路径由 `WebHubServerTests` 的 HTTPS 集成测试覆盖）。
