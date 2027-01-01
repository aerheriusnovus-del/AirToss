package com.airtoss.android.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Delete
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.Speaker
import androidx.compose.material.icons.outlined.VolumeOff
import androidx.compose.material.icons.outlined.VolumeUp
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.DeviceIdentity
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.model.StreamUiState
import java.util.Locale
import kotlin.math.roundToInt

internal fun sameDeviceId(a: String?, b: String?): Boolean =
    a != null && b != null && (a == b || DeviceIdentity.matches(a, b))

internal fun isStrictIpv4(text: String): Boolean {
    if (text.isEmpty() || text.length > 15) return false
    val parts = text.split('.')
    if (parts.size != 4) return false
    return parts.all { part ->
        part.isNotEmpty() && part.length <= 3 && part.all { it in '0'..'9' } &&
            part.toInt() in 0..255
    }
}

@Composable
internal fun PlaybackTab(
    app: AirTossApp,
    devices: List<HomePodDevice>,
    state: StreamUiState,
    onConnect: (HomePodDevice, Boolean) -> Unit,
    onDisconnect: () -> Unit,
    onRequestShizuku: () -> Unit,
    onRetrySystemCapture: (HomePodDevice) -> Unit
) {
    val c = LocalAirColors.current
    val localSpeaker by app.localSpeakerOutput.collectAsState()
    val primary = remember(devices, state.currentDeviceId) {
        devices.firstOrNull { sameDeviceId(it.id, state.currentDeviceId) }
            ?: devices.firstOrNull { !it.busy }
            ?: devices.firstOrNull()
    }
    var showAddDialog by remember { mutableStateOf(false) }
    var busyConfirmDevice by remember { mutableStateOf<HomePodDevice?>(null) }
    var removeConfirmDevice by remember { mutableStateOf<HomePodDevice?>(null) }

    Box(Modifier.fillMaxSize().background(c.canvas).statusBarsPadding()) {
        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.TopCenter) {
            LazyColumn(
                modifier = Modifier.widthIn(max = 640.dp).fillMaxWidth(),
                contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 2.dp, bottom = 112.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                item {
                    WinPageHeader(
                        title = "播放",
                        breadcrumb = false,
                        trailing = {
                            WinIconButton(
                                icon = Icons.Outlined.Refresh,
                                label = "刷新设备",
                                onClick = { app.discovery.refresh() }
                            )
                        }
                    )
                }

                item {
                    WinCard {
                        Column(Modifier.fillMaxWidth().padding(16.dp)) {
                            HeroTopRow(primary = primary, state = state)
                            Spacer(Modifier.height(12.dp))
                            HeroNotices(
                                app = app,
                                devices = devices,
                                state = state,
                                onRequestShizuku = onRequestShizuku,
                                onRetrySystemCapture = onRetrySystemCapture
                            )
                            when {
                                state.active -> WinButton(
                                    text = "断开连接",
                                    onClick = onDisconnect,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                state.connecting -> WinButton(
                                    text = "取消连接",
                                    onClick = onDisconnect,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                primary != null -> WinButton(
                                    text = "连接到 ${primary.name}",
                                    onClick = { if (primary.busy) busyConfirmDevice = primary else onConnect(primary, false) },
                                    primary = true,
                                    modifier = Modifier.fillMaxWidth()
                                )
                                else -> WinButton(
                                    text = "未发现 HomePod",
                                    onClick = {},
                                    enabled = false,
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }
                            Spacer(Modifier.height(12.dp))
                            WinDivider()
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(top = 10.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Column(Modifier.weight(1f)) {
                                    Text(
                                        text = "本机扬声器播放",
                                        fontSize = 14.sp,
                                        fontWeight = FontWeight.SemiBold,
                                        color = c.textPrimary
                                    )
                                    Text(
                                        text = when {
                                            localSpeaker -> "已切回本机扬声器 · HomePod 已断开"
                                            state.active || state.connecting -> "开启后断开音箱连接，声音切回本机扬声器"
                                            else -> "不连接 HomePod，直接用手机扬声器出声"
                                        },
                                        fontSize = 12.sp,
                                        color = c.textSecondary
                                    )
                                }
                                Spacer(Modifier.width(12.dp))
                                WinSwitch(
                                    checked = localSpeaker,
                                    onCheckedChange = { app.setLocalSpeakerOutput(it) }
                                )
                            }
                        }
                    }
                }

                if (state.active || state.connecting) {
                    item {
                        WinCard {
                            Row(
                                modifier = Modifier.fillMaxWidth().padding(12.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                MetricColumn(
                                    value = state.localQueueMs?.let { String.format(Locale.US, "%.0f ms", it) } ?: "—",
                                    label = "本机队列",
                                    modifier = Modifier.weight(1f)
                                )
                                Box(Modifier.width(1.dp).height(28.dp).background(c.divider))
                                MetricColumn(
                                    value = "${state.underruns}",
                                    label = "欠载",
                                    modifier = Modifier.weight(1f)
                                )
                                Box(Modifier.width(1.dp).height(28.dp).background(c.divider))
                                MetricColumn(
                                    value = "${state.retransmits}",
                                    label = "重传",
                                    modifier = Modifier.weight(1f)
                                )
                            }
                        }
                    }
                }

                item {
                    Column(Modifier.fillMaxWidth()) {
                        WinSectionHeader("声音")
                        Spacer(Modifier.height(6.dp))
                        VolumeCard(
                            app = app,
                            state = state,
                            subtitle = if (state.active) {
                                if (state.volumeConfirmed) "已同步音箱音量" else "音量读取中…"
                            } else {
                                "连接后同步到音箱"
                            }
                        )
                    }
                }

                item {
                    LatencySection(app = app, state = state)
                }

                item {
                    Column(Modifier.fillMaxWidth()) {
                        WinSectionHeader(
                            title = "局域网 HomePod",
                            trailing = {
                                Text(
                                    text = "${devices.size} 台",
                                    style = AirTossType.caption,
                                    color = c.textSecondary
                                )
                                Spacer(Modifier.width(4.dp))
                                Box(
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(4.dp))
                                        .clickable { showAddDialog = true }
                                        .padding(horizontal = 8.dp, vertical = 6.dp),
                                    contentAlignment = Alignment.Center
                                ) {
                                    Text(
                                        text = "添加 IP",
                                        style = AirTossType.button,
                                        color = c.accentText
                                    )
                                }
                            }
                        )
                        Spacer(Modifier.height(6.dp))
                        if (devices.isEmpty()) {
                            EmptyDevicesCard(
                                onRefresh = { app.discovery.refresh() },
                                onAdd = { showAddDialog = true }
                            )
                        } else {
                            WinCard {
                                devices.forEachIndexed { index, device ->
                                    if (index > 0) {
                                        WinDivider(Modifier.padding(horizontal = 16.dp))
                                    }
                                    DeviceRow(
                                        device = device,
                                        state = state,
                                        onConnectClick = {
                                            if (device.busy) busyConfirmDevice = device else onConnect(device, false)
                                        },
                                        onDisconnect = onDisconnect,
                                        onRemove = { removeConfirmDevice = device }
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showAddDialog) {
        AddManualDialog(
            onDismiss = { showAddDialog = false },
            onConfirm = { name, host, port ->
                app.addManualDevice(name, host, port)
                showAddDialog = false
            }
        )
    }

    val activeBusy = busyConfirmDevice
    if (activeBusy != null) {
        WinDialog(
            onDismiss = { busyConfirmDevice = null },
            title = "音箱正被占用",
            confirmText = "仍要连接",
            onConfirm = {
                busyConfirmDevice = null
                onConnect(activeBusy, true)
            },
            dismissText = "取消"
        ) {
            Text(
                text = "这台音箱正被其他设备使用。确定要抢占它的播放并连接这台手机吗？",
                style = AirTossType.body,
                color = LocalAirColors.current.textSecondary
            )
        }
    }

    val removeTarget = removeConfirmDevice
    if (removeTarget != null) {
        WinDialog(
            onDismiss = { removeConfirmDevice = null },
            title = "移除手动添加的音箱？",
            confirmText = "移除",
            onConfirm = {
                removeConfirmDevice = null
                app.removeManualDevice(removeTarget.id)
            },
            dismissText = "取消"
        ) {
            Text(
                text = removeTarget.name,
                style = AirTossType.body,
                color = LocalAirColors.current.textSecondary
            )
        }
    }
}

@Composable
private fun HeroTopRow(primary: HomePodDevice?, state: StreamUiState) {
    val c = LocalAirColors.current
    val curName = state.currentDeviceName
    val titleText = when {
        (state.active || state.connecting) && curName != null -> curName
        primary != null -> primary.name
        else -> "选择 HomePod"
    }
    val dotColor = when {
        state.active && state.hasRecentAudio -> c.success
        state.active -> c.warning
        state.connecting -> c.warning
        else -> c.textSecondary
    }
    val captureLabel = when (state.activeCaptureMode ?: state.captureMode) {
        CaptureMode.SHIZUKU_SUBMIX -> "Shizuku 内录"
        CaptureMode.MEDIA_PROJECTION -> "系统捕获"
    }
    val shownLatency = if (state.active) state.appliedLatencyMs ?: state.latencyMs else state.latencyMs
    val latencyLabel = if (state.active) "当前延迟" else "目标延迟"

    Column(modifier = Modifier.fillMaxWidth()) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = if (state.active || state.connecting) "当前音箱" else "目标音箱",
                style = AirTossType.caption,
                color = c.textSecondary,
                modifier = Modifier.weight(1f)
            )
            Spacer(Modifier.width(12.dp))
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.widthIn(max = 232.dp)
            ) {
                AirStatusDot(color = dotColor)
                Spacer(Modifier.width(6.dp))
                Text(
                    text = state.status.ifBlank { if (state.active) "已连接" else "未连接" },
                    fontSize = 12.sp,
                    lineHeight = 17.sp,
                    fontWeight = FontWeight.Medium,
                    color = c.textSecondary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
        Spacer(Modifier.height(6.dp))
        Text(
            text = titleText,
            style = AirTossType.heroTitle,
            color = c.textPrimary,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
        Spacer(Modifier.height(4.dp))
        Text(
            text = "$captureLabel · $latencyLabel $shownLatency ms",
            style = AirTossType.caption,
            color = c.textSecondary
        )
    }
}

@Composable
private fun HeroNotices(
    app: AirTossApp,
    devices: List<HomePodDevice>,
    state: StreamUiState,
    onRequestShizuku: () -> Unit,
    onRetrySystemCapture: (HomePodDevice) -> Unit
) {
    if (state.captureMode == CaptureMode.SHIZUKU_SUBMIX && !state.shizukuGranted) {
        WinInfoBar(
            text = "Shizuku 未就绪，连接时将自动使用系统捕获（会弹系统授权）",
            kind = NoticeKind.Warning,
            actionText = "授权 Shizuku",
            onAction = onRequestShizuku
        )
        Spacer(Modifier.height(8.dp))
    }
    if (state.captureMode == CaptureMode.MEDIA_PROJECTION && state.shizukuGranted) {
        WinInfoBar(
            text = "当前默认使用系统捕获",
            kind = NoticeKind.Info,
            actionText = "改用 Shizuku",
            onAction = { app.setCaptureMode(CaptureMode.SHIZUKU_SUBMIX) }
        )
        Spacer(Modifier.height(8.dp))
    }
    if (state.sourceMediaMuted && state.active) {
        WinInfoBar(
            text = "手机媒体流已被静音，HomePod 将听不到声音。请取消手机静音。",
            kind = NoticeKind.Warning,
            actionText = "打开音量面板",
            onAction = { app.showMediaVolume() }
        )
        Spacer(Modifier.height(8.dp))
    }
    val errText = state.lastError
    if (errText != null) {
        val retryId = state.systemCaptureRetryDeviceId
        val retryDevice = if (retryId != null) devices.firstOrNull { sameDeviceId(it.id, retryId) } else null
        WinInfoBar(
            text = errText,
            kind = NoticeKind.Error,
            actionText = if (retryDevice != null) "改用系统捕获" else null,
            onAction = if (retryDevice != null) ({ onRetrySystemCapture(retryDevice) }) else null
        )
        Spacer(Modifier.height(8.dp))
    }
    val hintText = state.systemCaptureHint
    if (hintText != null) {
        WinInfoBar(text = hintText, kind = NoticeKind.Warning)
        Spacer(Modifier.height(8.dp))
    }
}

@Composable
private fun MetricColumn(value: String, label: String, modifier: Modifier = Modifier) {
    val c = LocalAirColors.current
    Column(modifier = modifier, horizontalAlignment = Alignment.CenterHorizontally) {
        Text(
            text = value,
            style = AirTossType.body.copy(
                fontSize = 18.sp,
                fontWeight = FontWeight.SemiBold,
                fontFeatureSettings = "tnum"
            ),
            color = c.textPrimary
        )
        Spacer(Modifier.height(2.dp))
        Text(text = label, style = AirTossType.caption, color = c.textSecondary)
    }
}

@Composable
internal fun VolumeCard(
    app: AirTossApp,
    state: StreamUiState,
    subtitle: String
) {
    val c = LocalAirColors.current
    var dragging by remember { mutableStateOf(false) }
    var localVol by remember { mutableStateOf(state.volume.toFloat()) }
    val lastSentAt = remember { longArrayOf(0L) }

    LaunchedEffect(state.volume) {
        if (!dragging) {
            localVol = state.volume.toFloat()
        }
    }

    WinCard {
        Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                Icon(
                    imageVector = if (localVol.roundToInt() == 0) Icons.Outlined.VolumeOff else Icons.Outlined.VolumeUp,
                    contentDescription = null,
                    tint = c.textSecondary,
                    modifier = Modifier.size(18.dp)
                )
                Spacer(Modifier.width(10.dp))
                Column(Modifier.weight(1f)) {
                    Text(text = "HomePod 音量", style = AirTossType.cardTitle, color = c.textPrimary)
                    Text(text = subtitle, style = AirTossType.caption, color = c.textSecondary)
                }
                WinIconButton(
                    icon = if (localVol.roundToInt() == 0) Icons.Outlined.VolumeOff else Icons.Outlined.VolumeUp,
                    label = "静音切换",
                    onClick = { app.toggleLocalMute() },
                    enabled = state.active
                )
                Text(
                    text = "${localVol.roundToInt()}%",
                    style = AirTossType.body.copy(
                        fontSize = 14.sp,
                        fontWeight = FontWeight.SemiBold,
                        fontFeatureSettings = "tnum"
                    ),
                    color = c.textPrimary,
                    textAlign = TextAlign.End,
                    modifier = Modifier.width(42.dp)
                )
            }
            Spacer(Modifier.height(6.dp))
            WinSlider(
                value = localVol.coerceIn(0f, 100f),
                onValueChange = { v ->
                    dragging = true
                    localVol = v
                    val now = System.currentTimeMillis()
                    if (now - lastSentAt[0] >= 60L) {
                        lastSentAt[0] = now
                        app.setVolumePercent(v.roundToInt())
                    }
                },
                valueRange = 0f..100f,
                onValueChangeFinished = {
                    app.setVolumePercent(localVol.roundToInt())
                    lastSentAt[0] = System.currentTimeMillis()
                    dragging = false
                },
                enabled = state.active
            )
        }
    }
}

@Composable
private fun LatencySection(app: AirTossApp, state: StreamUiState) {
    val c = LocalAirColors.current
    var latencyDraft by remember(state.latencyMs) { mutableStateOf(state.latencyMs.toString()) }
    var latDragging by remember { mutableStateOf(false) }
    var latDragValue by remember { mutableStateOf(state.latencyMs.toFloat()) }
    val lastLatSent = remember { longArrayOf(0L) }
    val sliderMax = maxOf(600, state.latencyMs).toFloat()
    val shownSliderValue = (if (latDragging) latDragValue else state.latencyMs.toFloat()).coerceIn(60f, sliderMax)
    val draftInt = latencyDraft.toIntOrNull()
    val draftValid = draftInt != null && draftInt in 0..2000

    Column(Modifier.fillMaxWidth()) {
        WinSectionHeader("延迟")
        Spacer(Modifier.height(6.dp))
        WinCard {
            Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp)) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(Modifier.weight(1f)) {
                        Text(text = "目标延迟", style = AirTossType.cardTitle, color = c.textPrimary)
                        Text(
                            text = "推荐 120–300 ms · 0–2000 ms 可调",
                            style = AirTossType.caption,
                            color = c.textSecondary
                        )
                    }
                    Spacer(Modifier.width(10.dp))
                    WinTextField(
                        value = latencyDraft,
                        onValueChange = { input ->
                            val filtered = input.filter { it in '0'..'9' }.take(4)
                            latencyDraft = filtered
                            val v = filtered.toIntOrNull()
                            if (v != null && v in 0..2000) {
                                app.setLatencyMs(v)
                            }
                        },
                        modifier = Modifier.width(112.dp),
                        supportingText = if (!draftValid) "0–2000" else null,
                        isError = !draftValid,
                        keyboardType = KeyboardType.Number
                    )
                }

                Spacer(Modifier.height(10.dp))
                WinSegmented(
                    options = listOf("游戏 120", "观影 180", "听歌 240", "稳妥 300"),
                    selectedIndex = when (state.latencyMs) {
                        120 -> 0
                        180 -> 1
                        240 -> 2
                        300 -> 3
                        else -> -1
                    },
                    onSelect = { idx ->
                        val values = listOf(120, 180, 240, 300)
                        if (idx in values.indices) app.setLatencyMs(values[idx])
                    },
                    modifier = Modifier.fillMaxWidth()
                )
                Spacer(Modifier.height(6.dp))
                WinSlider(
                    value = shownSliderValue,
                    onValueChange = { v ->
                        latDragging = true
                        latDragValue = v
                        val now = System.currentTimeMillis()
                        if (now - lastLatSent[0] >= 80L) {
                            lastLatSent[0] = now
                            app.setLatencyMs(v.roundToInt())
                        }
                    },
                    valueRange = 60f..sliderMax,
                    onValueChangeFinished = {
                        app.setLatencyMs(latDragValue.roundToInt())
                        lastLatSent[0] = System.currentTimeMillis()
                        latDragging = false
                    },
                    modifier = Modifier.fillMaxWidth()
                )
                Text(
                    text = if (state.active) "正在播放：新延迟将在下次连接时生效" else "作用于下次连接，音箱协商延迟",
                    style = AirTossType.caption,
                    color = c.textSecondary
                )
            }
        }
    }
}

@Composable
private fun DeviceRow(
    device: HomePodDevice,
    state: StreamUiState,
    onConnectClick: () -> Unit,
    onDisconnect: () -> Unit,
    onRemove: () -> Unit
) {
    val c = LocalAirColors.current
    val isCurrent = sameDeviceId(device.id, state.currentDeviceId)
    val rowStatus = when {
        isCurrent && state.active -> "当前连接"
        isCurrent && state.connecting -> "连接中"
        device.busy -> "占用中"
        else -> ""
    }
    val rowStatusColor = when {
        isCurrent && state.active -> c.success
        isCurrent && state.connecting -> c.warning
        device.busy -> c.warning
        else -> c.textSecondary
    }
    val hostLine = (if (device.isManual) "\u624b\u52a8\u6dfb\u52a0 \u00b7 " else "") + "${device.host}:${device.port}"
    val subText = buildAnnotatedString {
        append(hostLine)
        if (rowStatus.isNotEmpty()) {
            append(" \u00b7 ")
            withStyle(SpanStyle(color = rowStatusColor, fontWeight = FontWeight.Medium)) {
                append(rowStatus)
            }
        }
    }
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp)
    ) {
        Column(Modifier.weight(1f)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(
                    text = device.name,
                    fontSize = 14.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = c.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f, fill = false)
                )
                if (device.isStereo) {
                    Text(
                        text = " \u00b7 \u7acb\u4f53\u58f0\u5bf9",
                        fontSize = 12.sp,
                        color = c.textSecondary
                    )
                }
            }
            Spacer(Modifier.height(2.dp))
            Text(text = subText, style = AirTossType.caption, color = c.textSecondary)
        }
        Spacer(Modifier.width(12.dp))
        if (device.isManual && !isCurrent) {
            WinIconButton(
                icon = Icons.Outlined.Delete,
                label = "\u5220\u9664",
                onClick = onRemove,
                enabled = true
            )
        }
        if (isCurrent && state.active) {
            WinButton(text = "\u65ad\u5f00", onClick = onDisconnect)
        } else {
            WinButton(
                text = "\u8fde\u63a5",
                onClick = onConnectClick,
                primary = false,
                enabled = !state.connecting || !isCurrent
            )
        }
    }
}

@Composable
private fun EmptyDevicesCard(onRefresh: () -> Unit, onAdd: () -> Unit) {
    val c = LocalAirColors.current
    WinCard {
        Column(
            modifier = Modifier.fillMaxWidth().padding(24.dp),
            horizontalAlignment = Alignment.CenterHorizontally
        ) {
            Icon(
                imageVector = Icons.Outlined.Speaker,
                contentDescription = null,
                tint = c.textSecondary,
                modifier = Modifier.size(32.dp)
            )
            Spacer(Modifier.height(10.dp))
            Text(text = "未发现 HomePod", fontSize = 14.sp, color = c.textPrimary)
            Spacer(Modifier.height(4.dp))
            Text(
                text = "确认手机与音箱连接同一 Wi-Fi，或手动输入音箱 IP",
                style = AirTossType.caption,
                color = c.textSecondary
            )
            Spacer(Modifier.height(16.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                WinButton(text = "重新搜索", onClick = onRefresh)
                WinButton(text = "手动添加 IP", onClick = onAdd, primary = true)
            }
        }
    }
}

@Composable
private fun AddManualDialog(
    onDismiss: () -> Unit,
    onConfirm: (String, String, Int) -> Unit
) {
    var name by remember { mutableStateOf("") }
    var host by remember { mutableStateOf("") }
    var port by remember { mutableStateOf("7000") }
    val hostValid = isStrictIpv4(host)
    val portInt = port.toIntOrNull()
    val portValid = portInt != null && portInt in 1..65535

    WinDialog(
        onDismiss = onDismiss,
        title = "手动添加音箱",
        subtitle = "通过局域网 IP 添加 HomePod",
        confirmText = "添加",
        onConfirm = { onConfirm(name.trim(), host, portInt ?: 7000) },
        dismissText = "取消",
        confirmEnabled = hostValid && portValid
    ) {
        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
            WinTextField(
                value = name,
                onValueChange = { name = it },
                modifier = Modifier.fillMaxWidth(),
                label = "名称（可选）"
            )
            WinTextField(
                value = host,
                onValueChange = { host = it.trim() },
                modifier = Modifier.fillMaxWidth(),
                label = "IPv4 地址",
                supportingText = if (host.isNotEmpty() && !hostValid) "请输入有效的 IPv4 地址（四段 0–255）" else null,
                isError = host.isNotEmpty() && !hostValid
            )
            WinTextField(
                value = port,
                onValueChange = { input -> port = input.filter { it in '0'..'9' }.take(5) },
                modifier = Modifier.fillMaxWidth(),
                label = "端口",
                supportingText = if (port.isNotEmpty() && !portValid) "端口范围 1–65535" else null,
                isError = port.isNotEmpty() && !portValid,
                keyboardType = KeyboardType.Number
            )
        }
    }
}
