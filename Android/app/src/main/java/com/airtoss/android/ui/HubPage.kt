package com.airtoss.android.ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.HandoffRequest
import com.airtoss.android.lan.LanControlProtocol
import com.airtoss.android.lan.LanPeerClient
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.DeviceIdentity
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.model.HubHandoffRules
import com.airtoss.android.model.LanPeerUi
import com.airtoss.android.model.LanPairedClient
import com.airtoss.android.model.LanSavedPeer
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import kotlin.math.roundToInt

internal fun isHubIpv4(text: String): Boolean {
    val parts = text.trim().split('.')
    if (parts.size != 4) return false
    return parts.all { part ->
        part.isNotEmpty() && part.length <= 3 && part.all(Char::isDigit) &&
            (part.length == 1 || part[0] != '0') && (part.toIntOrNull() in 0..255)
    }
}

private data class HubPairRequest(val host: String, val port: Int)

private data class HubNotice(
    val text: String,
    val isError: Boolean = false,
    val isWarning: Boolean = false
)

private fun hubFailure(e: Exception, fallback: String): HubNotice =
    HubNotice(e.message?.takeIf { it.isNotBlank() } ?: fallback, isError = true)

private fun hubSavedFor(app: AirTossApp, peer: LanPeerUi): LanSavedPeer? =
    app.savedLanPeers().firstOrNull { it.deviceId.equals(peer.deviceId, ignoreCase = true) }

private fun hubReadBlockedIds(app: AirTossApp): Set<String> =
    app.credentialStore.getString("lan_blocked_clients", "")
        .split(',')
        .filter { it.isNotBlank() }
        .map { DeviceIdentity.normalize(it) }
        .filter { it.isNotEmpty() }
        .toSet()

private fun hubWriteBlocked(app: AirTossApp, clientId: String, blocked: Boolean) {
    val current = app.credentialStore.getString("lan_blocked_clients", "")
        .split(',')
        .filter { it.isNotBlank() }
        .filterNot { DeviceIdentity.normalize(it) == DeviceIdentity.normalize(clientId) }
    val next = if (blocked) current + clientId else current
    app.credentialStore.putString("lan_blocked_clients", next.joinToString(","))
}

@Composable
internal fun HubTab(
    app: AirTossApp,
    homePods: List<HomePodDevice>,
    onConnect: (HomePodDevice) -> Unit,
    onDisconnect: () -> Unit,
    onTakeHandoff: (HandoffRequest) -> Unit,
    onBackToPlayback: () -> Unit
) {
    val c = LocalAirColors.current
    val scope = rememberCoroutineScope()
    val peers by app.lanPeers.peers.collectAsState()
    val enabled by app.lanEnabled.collectAsState()
    val pin by app.lanPin.collectAsState()
    val clientCount by app.lanClientCount.collectAsState()
    val allowRemoteConnect by app.allowRemoteConnect.collectAsState()
    val allowRemoteAudio by app.allowRemoteAudio.collectAsState()
    val pairedClients by app.pairedClientsFlow.collectAsState()

    var message by remember { mutableStateOf<HubNotice?>(null) }
    var pairRequest by remember { mutableStateOf<HubPairRequest?>(null) }
    var showClearClients by remember { mutableStateOf(false) }
    var revokeClient by remember { mutableStateOf<LanPairedClient?>(null) }
    var blockedIds by remember { mutableStateOf(hubReadBlockedIds(app)) }
    var busyPeerId by remember { mutableStateOf<String?>(null) }
    var busyAction by remember { mutableStateOf<String?>(null) }

    suspend fun refreshAllNow() {
        app.lanPeers.broadcastDiscover()
        val saved = app.savedLanPeers()
        app.lanPeers.publish(saved)
        coroutineScope {
            saved.map { item ->
                async { runCatching { app.lanPeers.refreshPeer(item, saved) } }
            }.awaitAll()
        }
    }

    fun refreshAllAsync() {
        scope.launch {
            try {
                refreshAllNow()
            } catch (ce: CancellationException) {
                throw ce
            } catch (_: Exception) {
            }
        }
    }

    LaunchedEffect(enabled) {
        if (!enabled) return@LaunchedEffect
        while (true) {
            try {
                refreshAllNow()
            } catch (ce: CancellationException) {
                throw ce
            } catch (_: Exception) {
            }
            delay(5_000)
        }
    }

    LaunchedEffect(message) {
        val current = message
        if (current != null && !current.isError && !current.isWarning) {
            delay(5_000)
            if (message == current) message = null
        }
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(c.canvas)
            .statusBarsPadding()
    ) {
        WinPageHeader(
            title = "中枢",
            breadcrumb = true,
            onBreadcrumbClick = onBackToPlayback,
            modifier = Modifier.padding(horizontal = 16.dp),
            trailing = {
                AirStatusDot(color = if (enabled) c.success else c.textSecondary)
                Spacer(Modifier.width(6.dp))
                Text(
                    text = if (enabled) "运行中" else "已关闭",
                    fontSize = 12.sp,
                    color = c.textSecondary
                )
            }
        )

        LazyColumn(
            modifier = Modifier.fillMaxSize(),
            contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 2.dp, bottom = 112.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            message?.let { current ->
                item(key = "hub-notice") {
                    WinInfoBar(
                        text = current.text,
                        kind = when {
                            current.isError -> NoticeKind.Error
                            current.isWarning -> NoticeKind.Warning
                            else -> NoticeKind.Success
                        },
                        onDismiss = { message = null }
                    )
                }
            }

            item(key = "local-hub-header") {
                WinSectionHeader(title = "本机中枢")
            }
            item(key = "local-hub-card") {
                val localAddresses = remember(enabled, app.lanServer.port) {
                    if (!enabled) emptyList()
                    else LanPeerClient.localIpv4Addresses().filterNot { it.startsWith("198.18.") }.distinct()
                }
                WinCard {
                    Row(
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 14.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text("开启局域网互联", fontSize = 14.sp, fontWeight = FontWeight.SemiBold, color = c.textPrimary)
                            Text(
                                text = if (enabled) {
                                    "本机 ${localAddresses.firstOrNull() ?: "—"} · 端口 ${if (app.lanServer.port > 0) app.lanServer.port else "未就绪"}"
                                } else {
                                    "开启后可被同一 Wi-Fi 下的设备发现与控制"
                                },
                                fontSize = 12.sp,
                                color = c.textSecondary
                            )
                        }
                        Spacer(Modifier.width(12.dp))
                        WinSwitch(
                            checked = enabled,
                            onCheckedChange = { next ->
                                app.setLanEnabled(next)
                                if (!next) pairRequest = null
                            }
                        )
                    }

                    AnimatedVisibility(
                        visible = enabled,
                        enter = expandVertically(tween(180)) + fadeIn(tween(180)),
                        exit = shrinkVertically(tween(180)) + fadeOut(tween(180))
                    ) {
                        Column(modifier = Modifier.fillMaxWidth()) {
                            WinDivider()
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp),
                                verticalAlignment = Alignment.Top
                            ) {
                                Text("本机地址", fontSize = 12.sp, color = c.textSecondary)
                                Spacer(Modifier.width(12.dp))
                                Text(
                                    text = if (localAddresses.isEmpty()) "未获取到局域网地址" else localAddresses.joinToString(", "),
                                    fontSize = 12.sp,
                                    color = c.textPrimary,
                                    textAlign = TextAlign.End,
                                    modifier = Modifier.weight(1f)
                                )
                            }
                            if (app.lanServer.port <= 0) {
                                Row(modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp).padding(bottom = 10.dp)) {
                                    Text("端口状态", fontSize = 12.sp, color = c.textSecondary)
                                    Spacer(Modifier.weight(1f))
                                    Text("端口监听未就绪", fontSize = 12.sp, color = c.warning)
                                }
                            }

                            WinDivider()
                            Column(
                                modifier = Modifier.fillMaxWidth().padding(16.dp),
                                verticalArrangement = Arrangement.spacedBy(12.dp)
                            ) {
                                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    Text("本机配对码", fontSize = 12.sp, color = c.textSecondary)
                                    Text(
                                        text = if (pin.length == 6) "${pin.substring(0, 3)} ${pin.substring(3)}" else pin,
                                        style = TextStyle(
                                            fontSize = 28.sp,
                                            fontWeight = FontWeight.SemiBold,
                                            letterSpacing = 1.5.sp,
                                            fontFeatureSettings = "tnum"
                                        ),
                                        color = c.textPrimary
                                    )
                                    Text(
                                        "已授权 $clientCount 台设备控制本机",
                                        fontSize = 12.sp,
                                        color = c.textSecondary
                                    )
                                }
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    WinButton(
                                        text = "刷新配对码",
                                        onClick = {
                                            app.refreshLanPin()
                                            message = HubNotice("已刷新配对码，旧配对码已失效")
                                        },
                                        modifier = Modifier.weight(1f)
                                    )
                                    WinButton(
                                        text = "撤销全部授权",
                                        onClick = { showClearClients = true },
                                        modifier = Modifier.weight(1f),
                                        danger = true,
                                        enabled = clientCount > 0
                                    )
                                }
                            }
                        }
                    }
                }
            }

            item(key = "permission-header") {
                WinSectionHeader(title = "本机控制权限")
            }
            item(key = "permission-card") {
                WinCard {
                    Row(
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text("允许远程连接与断开", fontSize = 14.sp, fontWeight = FontWeight.SemiBold, color = c.textPrimary)
                            Text("包含远程连接/断开音箱与接力释放", fontSize = 12.sp, color = c.textSecondary)
                        }
                        Spacer(Modifier.width(12.dp))
                        WinSwitch(checked = allowRemoteConnect, onCheckedChange = { app.setAllowRemoteConnectControl(it) })
                    }
                    WinDivider()
                    Row(
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text("允许远程调整音量与延迟", fontSize = 14.sp, fontWeight = FontWeight.SemiBold, color = c.textPrimary)
                            Text("未开启时远端只能查看状态，不能修改音量或延迟", fontSize = 12.sp, color = c.textSecondary)
                        }
                        Spacer(Modifier.width(12.dp))
                        WinSwitch(checked = allowRemoteAudio, onCheckedChange = { app.setAllowRemoteAudioControl(it) })
                    }
                    if (pairedClients.isNotEmpty()) {
                        WinDivider()
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Text("已授权控端（${pairedClients.size}）", fontSize = 12.sp, color = c.textSecondary)
                            pairedClients.forEach { client ->
                                val normId = DeviceIdentity.normalize(client.clientId)
                                val isBlocked = normId in blockedIds
                                Row(
                                    modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                        Text(
                                            text = "${client.name} · ${client.platform}",
                                            fontSize = 13.sp,
                                            fontWeight = FontWeight.Medium,
                                            color = c.textPrimary,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                        Text(
                                            text = "ID ${client.clientId.take(8)}${if (isBlocked) " · 已禁用" else ""}",
                                            fontSize = 12.sp,
                                            color = if (isBlocked) c.warning else c.textSecondary
                                        )
                                    }
                                    Spacer(Modifier.width(8.dp))
                                    Text(
                                        text = if (isBlocked) "启用" else "禁用",
                                        fontSize = 13.sp,
                                        color = c.accentText,
                                        modifier = Modifier
                                            .clickable {
                                                hubWriteBlocked(app, client.clientId, !isBlocked)
                                                blockedIds = hubReadBlockedIds(app)
                                            }
                                            .padding(horizontal = 8.dp, vertical = 6.dp)
                                    )
                                    Text(
                                        text = "撤销",
                                        fontSize = 13.sp,
                                        color = c.danger,
                                        modifier = Modifier
                                            .clickable { revokeClient = client }
                                            .padding(horizontal = 8.dp, vertical = 6.dp)
                                    )
                                }
                            }
                        }
                    }
                }
            }

            item(key = "devices-header") {
                WinSectionHeader(
                    title = "其他设备",
                    trailing = {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            Text(
                                text = "刷新",
                                fontSize = 13.sp,
                                color = c.accentText,
                                modifier = Modifier
                                    .clickable { refreshAllAsync() }
                                    .padding(horizontal = 8.dp, vertical = 6.dp)
                            )
                            Text(
                                text = "添加设备",
                                fontSize = 13.sp,
                                color = c.accentText,
                                modifier = Modifier
                                    .clickable { pairRequest = HubPairRequest("", LanControlProtocol.CONTROL_PORT) }
                                    .padding(horizontal = 8.dp, vertical = 6.dp)
                            )
                        }
                    }
                )
            }

            if (peers.isEmpty()) {
                item(key = "devices-empty") {
                    WinCard {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Text("暂未发现其他 AirToss 设备", fontSize = 14.sp, fontWeight = FontWeight.SemiBold, color = c.textPrimary)
                            Text(
                                "确认设备在同一 Wi-Fi 下并已开启中枢；Windows 防火墙需放行 TCP 47892 / UDP 47893，或运行 Ensure-LanFirewall.ps1。",
                                fontSize = 12.sp,
                                color = c.textSecondary
                            )
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                WinButton(text = "立即刷新", onClick = { refreshAllAsync() })
                                WinButton(
                                    text = "手动添加",
                                    onClick = { pairRequest = HubPairRequest("", LanControlProtocol.CONTROL_PORT) }
                                )
                            }
                        }
                    }
                }
            } else {
                items(peers, key = { it.deviceId }) { peer ->
                    val cardBusyAction = if (busyPeerId == peer.deviceId) busyAction else null
                    HubPeerCard(
                        app = app,
                        peer = peer,
                        busyAction = cardBusyAction,
                        onPair = { pairRequest = HubPairRequest(peer.host, peer.port) },
                        onNotice = { message = it },
                        onHandoffToPhone = {
                            if (busyPeerId != peer.deviceId) {
                                busyPeerId = peer.deviceId
                                busyAction = "toPhone"
                                scope.launch {
                                    try {
                                        val saved = hubSavedFor(app, peer)
                                            ?: run { message = HubNotice("未找到 ${peer.name} 的配对记录，请重新配对", isError = true); return@launch }
                                        val remote = app.lanPeers.refreshPeer(saved, app.savedLanPeers())
                                            ?: error("${peer.name} 未响应，请确认对方在线")
                                        if (remote.has("streaming") && !remote.optBoolean("streaming", false)) {
                                            error("对方尚未开始推流，请先让对方连接音箱并开始播放")
                                        }
                                        val streaming = remote.optBoolean("streaming", remote.optBoolean("active"))
                                        val targetId = remote.optString("current_receiver_id").orEmpty()
                                        val targetName = remote.optString("current_receiver_name").orEmpty()
                                        check(streaming && targetId.isNotBlank()) { "对方当前未连接 HomePod 推流" }
                                        val localTarget = HubHandoffRules.findLocalTarget(homePods, targetId, targetName)
                                            ?: error("本机尚未找到对方正在使用的 HomePod（$targetName）")
                                        val request = HandoffRequest(saved, targetId, localTarget, requiresInboundAuthorization = false)
                                        val current = app.streamState.value
                                        if (current.shizukuGranted && current.captureMode == CaptureMode.SHIZUKU_SUBMIX) {
                                            app.armHandoff(request)
                                            onConnect(localTarget)
                                            message = HubNotice("已发起手机接力，正在连接 ${localTarget.name}…")
                                        } else {
                                            onTakeHandoff(request)
                                        }
                                    } catch (e: CancellationException) {
                                        throw e
                                    } catch (e: Exception) {
                                        message = hubFailure(e, "发起手机接力失败，请重试")
                                    } finally {
                                        if (busyPeerId == peer.deviceId) {
                                            busyPeerId = null
                                            busyAction = null
                                        }
                                    }
                                }
                            }
                        },
                        onHandoffToPeer = {
                            if (busyPeerId != peer.deviceId) {
                                busyPeerId = peer.deviceId
                                busyAction = "toPeer"
                                scope.launch {
                                    try {
                                        val saved = hubSavedFor(app, peer)
                                            ?: run { message = HubNotice("未找到 ${peer.name} 的配对记录，请重新配对", isError = true); return@launch }
                                        val remote = app.lanPeers.refreshPeer(saved, app.savedLanPeers())
                                            ?: error("${peer.name} 未响应，请确认对方在线")
                                        val currentState = app.streamState.value
                                        val local = homePods.firstOrNull { it.id == currentState.currentDeviceId }
                                            ?: homePods.singleOrNull()
                                            ?: error("请先在本机选择一台 HomePod")
                                        val list = remote.optJSONArray("devices") ?: error("对方尚未发现这台 HomePod")
                                        val boxes = (0 until list.length()).mapNotNull { list.optJSONObject(it) }
                                        val matched = boxes.firstOrNull { it.optString("id") == local.id }
                                            ?: boxes.firstOrNull {
                                                DeviceIdentity.normalize(local.id).isNotEmpty() &&
                                                    DeviceIdentity.matches(it.optString("id"), local.id)
                                            }
                                            ?: boxes.firstOrNull { it.optString("name").equals(local.name, ignoreCase = true) }
                                            ?: boxes.singleOrNull()
                                        val targetId = matched?.optString("id").orEmpty().takeIf { it.isNotBlank() }
                                            ?: error("对方尚未发现这台 HomePod")
                                        val direct = remote.optBoolean("can_connect", peer.platform.equals("windows", ignoreCase = true))
                                        if (!direct && !remote.optBoolean("can_request_connect")) error("对方尚未准备好接力")

                                        app.lanPeers.post(
                                            saved,
                                            "/v1/connect",
                                            JSONObject()
                                                .put("id", targetId)
                                                .put("force", false)
                                                .put("source_receiver_id", local.id),
                                            app.savedLanPeers()
                                        )

                                        if (!direct) {
                                            message = HubNotice("请在 ${peer.name} 上确认接力")
                                        } else {
                                            message = HubNotice("正在确认 ${peer.name} 的推流…", isWarning = true)
                                            val confirmed = withTimeoutOrNull(20_000L) {
                                                var confirmedCount = 0
                                                var lastConfirmedAt = 0L
                                                while (true) {
                                                    val json = try {
                                                        app.lanPeers.refreshPeer(saved, app.savedLanPeers())
                                                    } catch (ce: CancellationException) {
                                                        throw ce
                                                    } catch (_: Exception) {
                                                        null
                                                    }
                                                    if (json != null && HubHandoffRules.isConfirmedRemotePlaying(json, targetId)) {
                                                        val now = System.currentTimeMillis()
                                                        confirmedCount += 1
                                                        if (confirmedCount >= 2 && lastConfirmedAt > 0L && now - lastConfirmedAt >= 800L) {
                                                            return@withTimeoutOrNull true
                                                        }
                                                        lastConfirmedAt = now
                                                    } else {
                                                        confirmedCount = 0
                                                    }
                                                    delay(900L)
                                                }
                                                @Suppress("UNREACHABLE_CODE")
                                                true
                                            } == true
                                            if (confirmed) {
                                                val current = app.streamState.value
                                                if (current.currentDeviceId == local.id && (current.active || current.connecting)) {
                                                    onDisconnect()
                                                }
                                                message = HubNotice("已切换到 ${peer.name}")
                                                app.lanPeers.refreshPeer(saved, app.savedLanPeers())
                                            } else {
                                                message = HubNotice("对方尚未稳定推流，已保持本机播放不变", isWarning = true)
                                            }
                                        }
                                    } catch (e: CancellationException) {
                                        throw e
                                    } catch (e: Exception) {
                                        message = hubFailure(e, "发起接力失败，请重试")
                                    } finally {
                                        if (busyPeerId == peer.deviceId) {
                                            busyPeerId = null
                                            busyAction = null
                                        }
                                    }
                                }
                            }
                        },
                        onDisconnectPeer = {
                            if (busyPeerId != peer.deviceId) {
                                busyPeerId = peer.deviceId
                                busyAction = "disconnect"
                                scope.launch {
                                    try {
                                        val saved = hubSavedFor(app, peer)
                                            ?: run { message = HubNotice("未找到 ${peer.name} 的配对记录", isError = true); return@launch }
                                        val result = app.lanPeers.post(saved, "/v1/disconnect", null, app.savedLanPeers())
                                        if (result?.optBoolean("active") == true) {
                                            message = HubNotice("对方尚未停止播放，请稍后重试", isError = true)
                                        } else {
                                            message = HubNotice("已断开 ${peer.name}")
                                        }
                                    } catch (e: CancellationException) {
                                        throw e
                                    } catch (e: Exception) {
                                        message = hubFailure(e, "断开对方失败，请重试")
                                    } finally {
                                        if (busyPeerId == peer.deviceId) {
                                            busyPeerId = null
                                            busyAction = null
                                        }
                                    }
                                }
                            }
                        }
                    )
                }
            }
        }
    }

    if (showClearClients) {
        WinDialog(
            onDismiss = { showClearClients = false },
            title = "撤销全部已授权设备？",
            subtitle = "撤销后所有已配对电脑需重新输入新配对码才能控制本机",
            confirmText = "全部撤销",
            onConfirm = {
                app.clearLanClients()
                showClearClients = false
                message = HubNotice("已撤销全部授权")
            },
            dismissText = "取消"
        ) {
            Text(
                "本机当前已授权 $clientCount 台控端设备，此操作不可撤回。",
                fontSize = 13.sp,
                color = LocalAirColors.current.textSecondary
            )
        }
    }

    revokeClient?.let { target ->
        WinDialog(
            onDismiss = { revokeClient = null },
            title = "撤销 ${target.name} 的授权？",
            subtitle = "撤销后该设备将立即失去控制本机的权限，需重新配对才能再次连接。",
            confirmText = "撤销授权",
            onConfirm = {
                app.revokeLanClient(target.clientId)
                revokeClient = null
                message = HubNotice("已撤销 ${target.name} 的授权")
            },
            dismissText = "取消"
        ) {}
    }

    pairRequest?.let { request ->
        HubPairDialog(
            app = app,
            initialHost = request.host,
            initialPort = request.port,
            onDismiss = { pairRequest = null },
            onPaired = { saved ->
                app.saveLanPeer(saved)
                pairRequest = null
                message = HubNotice("已成功配对 ${saved.name}")
                scope.launch {
                    runCatching { app.lanPeers.refreshPeer(saved, app.savedLanPeers()) }
                }
            }
        )
    }
}

@Composable
private fun HubPeerCard(
    app: AirTossApp,
    peer: LanPeerUi,
    busyAction: String?,
    onPair: () -> Unit,
    onNotice: (HubNotice) -> Unit,
    onHandoffToPhone: () -> Unit,
    onHandoffToPeer: () -> Unit,
    onDisconnectPeer: () -> Unit
) {
    val c = LocalAirColors.current
    val scope = rememberCoroutineScope()
    val isBusy = busyAction != null
    var confirmDisconnect by remember(peer.deviceId) { mutableStateOf(false) }
    var confirmRemove by remember(peer.deviceId) { mutableStateOf(false) }

    var volDraft by remember(peer.deviceId, peer.volume) {
        androidx.compose.runtime.mutableFloatStateOf((peer.volume ?: 50).toFloat().coerceIn(0f, 100f))
    }
    var latencyText by remember(peer.deviceId, peer.latencyMs) { mutableStateOf(peer.latencyMs.toString()) }
    var latencyTouched by remember(peer.deviceId, peer.latencyMs) { mutableStateOf(false) }
    val latencyParsed = latencyText.toIntOrNull()
    val latencyValid = latencyParsed != null && latencyParsed in 0..2000

    WinCard(modifier = Modifier.fillMaxWidth()) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Text(
                    text = peer.platform,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = c.accentText
                )
                Spacer(Modifier.width(4.dp))
                Text(
                    text = peer.name,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = c.textPrimary,
                    modifier = Modifier.weight(1f),
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                AirStatusDot(color = if (peer.online) c.success else c.textSecondary)
                Text(
                    text = if (peer.online && peer.status.isNotBlank()) peer.status else "离线",
                    fontSize = 12.sp,
                    color = c.textSecondary
                )
            }

            Column(verticalArrangement = Arrangement.spacedBy(3.dp)) {
                Text("${peer.host}:${peer.port}", fontSize = 12.sp, color = c.textSecondary)
                if (!peer.paired) {
                    Text("输入对方中枢页显示的 6 位配对码后即可管理", fontSize = 12.sp, color = c.textSecondary)
                }
            }

            if (!peer.paired) {
                WinButton(
                    text = "输入配对码",
                    onClick = onPair,
                    modifier = Modifier.fillMaxWidth().padding(top = 4.dp)
                )
            } else {
                if ((peer.active || peer.currentReceiverName != null) && (peer.currentReceiverName != null || peer.latencyMs > 0)) {
                    val parts = mutableListOf<String>()
                    peer.currentReceiverName?.takeIf { it.isNotBlank() }?.let { parts.add("音箱：$it") }
                    if (peer.active || peer.currentReceiverName != null) parts.add("延迟 ${peer.latencyMs} ms")
                    if (parts.isNotEmpty()) {
                        Text(parts.joinToString(" · "), fontSize = 12.sp, color = c.textSecondary)
                    }
                }

                if (peer.online && (peer.active || peer.volume != null)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text("对方音量", fontSize = 12.sp, color = c.textSecondary, modifier = Modifier.width(56.dp))
                        WinSlider(
                            value = volDraft,
                            onValueChange = { volDraft = it },
                            valueRange = 0f..100f,
                            onValueChangeFinished = {
                                scope.launch {
                                    val saved = hubSavedFor(app, peer)
                                    if (saved == null) {
                                        volDraft = (peer.volume ?: 50).toFloat().coerceIn(0f, 100f)
                                        onNotice(HubNotice("未找到 ${peer.name} 的配对记录，请重新配对", isError = true))
                                        return@launch
                                    }
                                    try {
                                        app.lanPeers.post(
                                            saved,
                                            "/v1/volume",
                                            JSONObject().put("value", volDraft.roundToInt().coerceIn(0, 100)),
                                            app.savedLanPeers()
                                        )
                                    } catch (ce: CancellationException) {
                                        throw ce
                                    } catch (e: Exception) {
                                        volDraft = (peer.volume ?: 50).toFloat().coerceIn(0f, 100f)
                                        onNotice(hubFailure(e, "同步对方音量失败，请重试"))
                                    }
                                }
                            },
                            enabled = peer.online && !isBusy,
                            modifier = Modifier.weight(1f)
                        )
                        Text(
                            text = "${volDraft.roundToInt()}%",
                            fontSize = 12.sp,
                            color = c.textPrimary,
                            textAlign = TextAlign.End,
                            style = TextStyle(fontSize = 12.sp, fontFeatureSettings = "tnum"),
                            modifier = Modifier.width(38.dp)
                        )
                    }
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    WinButton(
                        text = "切到手机",
                        onClick = onHandoffToPhone,
                        modifier = Modifier.weight(1f),
                        primary = true,
                        enabled = peer.online && peer.active && !isBusy,
                        loading = busyAction == "toPhone"
                    )
                    WinButton(
                        text = "切给对方",
                        onClick = onHandoffToPeer,
                        modifier = Modifier.weight(1f),
                        enabled = peer.online && (peer.canConnect || peer.canRequestConnect) && !isBusy,
                        loading = busyAction == "toPeer"
                    )
                }

                if (peer.online) {
                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = if (peer.liveLatency) "对方延迟（实时）" else "对方下次连接延迟",
                                fontSize = 12.sp,
                                color = c.textPrimary,
                                modifier = Modifier.width(96.dp)
                            )
                            WinTextField(
                                value = latencyText,
                                onValueChange = { raw ->
                                    latencyText = raw.filter(Char::isDigit).take(4)
                                    latencyTouched = true
                                },
                                modifier = Modifier.weight(1f),
                                placeholder = "0–2000",
                                isError = latencyTouched && !latencyValid,
                                keyboardType = KeyboardType.Number,
                                enabled = !isBusy
                            )
                            Spacer(Modifier.width(8.dp))
                            WinButton(
                                text = "应用",
                                onClick = {
                                    val value = latencyParsed
                                    if (value == null || value !in 0..2000) {
                                        onNotice(HubNotice("延迟需为 0–2000 之间的整数", isError = true))
                                        return@WinButton
                                    }
                                    scope.launch {
                                        val saved = hubSavedFor(app, peer)
                                        if (saved == null) {
                                            onNotice(HubNotice("未找到 ${peer.name} 的配对记录", isError = true))
                                            return@launch
                                        }
                                        try {
                                            app.lanPeers.post(saved, "/v1/latency", JSONObject().put("value", value), app.savedLanPeers())
                                            onNotice(HubNotice("已发送对方延迟设置"))
                                        } catch (ce: CancellationException) {
                                            throw ce
                                        } catch (ex: Exception) {
                                            onNotice(hubFailure(ex, "发送延迟设置失败，请重试"))
                                        }
                                    }
                                },
                                enabled = latencyValid && !isBusy
                            )
                        }
                        Text(
                            text = if (latencyTouched && !latencyValid) "请输入 0–2000 之间的整数"
                            else if (peer.liveLatency) "对方支持实时平滑延迟，可调范围随当前会话能力变化"
                            else "应用后对方将在下次连接 HomePod 时生效",
                            fontSize = 12.sp,
                            color = if (latencyTouched && !latencyValid) c.danger else c.textSecondary
                        )
                    }
                }

                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.End,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    if (peer.active) {
                        Text(
                            text = "断开对方",
                            fontSize = 13.sp,
                            color = c.accentText,
                            modifier = Modifier
                                .clickable(enabled = !isBusy) { confirmDisconnect = true }
                                .padding(horizontal = 10.dp, vertical = 6.dp)
                        )
                    }
                    Text(
                        text = "移除",
                        fontSize = 13.sp,
                        color = c.danger,
                        modifier = Modifier
                            .clickable { confirmRemove = true }
                            .padding(horizontal = 10.dp, vertical = 6.dp)
                    )
                }
            }
        }
    }

    if (confirmDisconnect) {
        WinDialog(
            onDismiss = { confirmDisconnect = false },
            title = "断开 ${peer.name} 的播放？",
            subtitle = "将请求对方停止当前 HomePod 推流，本机保存的配对记录会保留。",
            confirmText = "断开",
            onConfirm = {
                confirmDisconnect = false
                onDisconnectPeer()
            },
            dismissText = "取消"
        ) {}
    }

    if (confirmRemove) {
        WinDialog(
            onDismiss = { confirmRemove = false },
            title = "从中枢移除 ${peer.name}？",
            subtitle = "只移除本机保存的对方记录，不会撤销对方对本机的授权（如需撤销请到上方已授权控端操作）。",
            confirmText = "移除",
            onConfirm = {
                app.removeLanPeer(peer.deviceId)
                confirmRemove = false
                onNotice(HubNotice("已移除 ${peer.name}"))
            },
            dismissText = "取消"
        ) {}
    }
}

@Composable
private fun HubPairDialog(
    app: AirTossApp,
    initialHost: String,
    initialPort: Int,
    onDismiss: () -> Unit,
    onPaired: (LanSavedPeer) -> Unit
) {
    val c = LocalAirColors.current
    val scope = rememberCoroutineScope()
    var host by remember { mutableStateOf(initialHost) }
    var portText by remember { mutableStateOf(initialPort.toString()) }
    var pin by remember { mutableStateOf("") }
    var submitted by remember { mutableStateOf(false) }
    var loading by remember { mutableStateOf(false) }
    var serverError by remember { mutableStateOf<String?>(null) }

    val hostInvalid = !isHubIpv4(host)
    val portNumber = portText.trim().toIntOrNull()
    val portInvalid = portNumber == null || portNumber !in 1..65535
    val pinInvalid = pin.length != 6

    fun submit() {
        if (loading) return
        submitted = true
        if (hostInvalid || portInvalid || pinInvalid) return
        val parsedPort = portText.trim().toInt()
        loading = true
        serverError = null
        scope.launch {
            try {
                val saved = app.lanPeers.pair(host.trim(), parsedPort, pin)
                loading = false
                onPaired(saved)
            } catch (ce: CancellationException) {
                loading = false
                throw ce
            } catch (e: Exception) {
                serverError = e.message?.takeIf { it.isNotBlank() } ?: "配对失败，请检查 IP、端口和配对码后重试"
                loading = false
            }
        }
    }

    WinDialog(
        onDismiss = { if (!loading) onDismiss() },
        title = "配对局域网设备",
        subtitle = "输入对方 IPv4 地址、端口与中枢页显示的 6 位配对码",
        confirmText = if (loading) "正在配对…" else "配对",
        onConfirm = { submit() },
        dismissText = "取消",
        confirmEnabled = !loading,
        dismissible = !loading
    ) {
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            WinTextField(
                value = host,
                onValueChange = { host = it; serverError = null },
                label = "IPv4 地址",
                placeholder = "192.168.1.100",
                isError = submitted && hostInvalid,
                supportingText = if (submitted && hostInvalid) "请输入有效的四段 IPv4 地址（0–255）" else null,
                keyboardType = KeyboardType.Uri,
                enabled = !loading
            )
            WinTextField(
                value = portText,
                onValueChange = { portText = it.filter(Char::isDigit).take(5); serverError = null },
                label = "端口",
                placeholder = "47892",
                isError = submitted && portInvalid,
                supportingText = if (submitted && portInvalid) "端口需为 1–65535 之间的数字" else "默认 47892，通常无需修改",
                keyboardType = KeyboardType.Number,
                enabled = !loading
            )
            WinTextField(
                value = pin,
                onValueChange = { raw -> pin = raw.filter(Char::isDigit).take(6); serverError = null },
                label = "配对码",
                placeholder = "6 位数字",
                isError = (submitted && pinInvalid) || serverError != null,
                supportingText = if (submitted && pinInvalid) "配对码应为 6 位数字" else "配对码显示在对方中枢页的本机配对码处",
                keyboardType = KeyboardType.Number,
                enabled = !loading
            )
            serverError?.let { err ->
                WinInfoBar(text = err, kind = NoticeKind.Error)
            }
            Text(
                "请确认两台设备在同一 Wi-Fi 下且对方已开启中枢。",
                fontSize = 12.sp,
                color = c.textSecondary
            )
        }
    }
}
