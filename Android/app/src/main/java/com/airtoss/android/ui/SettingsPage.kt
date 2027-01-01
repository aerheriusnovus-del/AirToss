package com.airtoss.android.ui

import android.os.Build
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Check
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.BuildConfig
import com.airtoss.android.R
import com.airtoss.android.lan.LanControlProtocol
import com.airtoss.android.model.CaptureMode
import com.airtoss.android.model.HomePodDevice
import com.airtoss.android.model.StreamUiState

@Composable
internal fun SettingsTab(
    app: AirTossApp,
    state: StreamUiState,
    onRequestShizuku: () -> Unit,
    onBackToPlayback: () -> Unit
) {
    val c = LocalAirColors.current
    val ctx = LocalContext.current
    var tab by rememberSaveable { mutableIntStateOf(0) }
    var pin by rememberSaveable { mutableStateOf("") }
    var pinError by remember { mutableStateOf<String?>(null) }
    var shizukuLaunchHint by remember { mutableStateOf<String?>(null) }
    val pairUi by app.homePodPairing.ui.collectAsState()
    val discovered by app.discovery.devices.collectAsState()
    val themeMode by app.themeMode.collectAsState()
    val accentHex by app.accentHex.collectAsState()

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(c.canvas)
            .statusBarsPadding(),
        contentAlignment = Alignment.TopCenter
    ) {
        LazyColumn(
            modifier = Modifier
                .widthIn(max = 640.dp)
                .fillMaxWidth(),
            contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 2.dp, bottom = 112.dp),
            verticalArrangement = Arrangement.Top
        ) {
            item(key = "settings_header") {
                Box(modifier = Modifier.fillMaxWidth().padding(bottom = 10.dp)) {
                    WinPageHeader(
                        title = "设置",
                        breadcrumb = true,
                        onBreadcrumbClick = onBackToPlayback
                    )
                }
            }
            item(key = "settings_tabs") {
                Box(modifier = Modifier.fillMaxWidth().padding(bottom = 14.dp)) {
                    WinSegmented(
                        options = listOf("音频捕获", "外观", "关于"),
                        selectedIndex = tab,
                        onSelect = { tab = it },
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            }

            when (tab) {
                0 -> {
                    state.lastError?.let { err ->
                        item(key = "cap_error") {
                            Box(modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp)) {
                                WinInfoBar(
                                    text = err,
                                    kind = NoticeKind.Error,
                                    onDismiss = { app.updateState { it.copy(lastError = null) } }
                                )
                            }
                        }
                    }

                    item(key = "cap_mode_group") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            WinSectionHeader(title = "默认捕获方式")
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                SettingsCaptureOptionRow(
                                    title = "Shizuku 内录",
                                    status = if (state.shizukuGranted) {
                                        "免弹窗内录 · 音箱播放时手机不出声"
                                    } else {
                                        "未授权 · 将自动回退系统捕获"
                                    },
                                    description = "通过 Shizuku 授权，无需每次系统录屏确认",
                                    selected = state.captureMode == CaptureMode.SHIZUKU_SUBMIX,
                                    onClick = { app.setCaptureMode(CaptureMode.SHIZUKU_SUBMIX) }
                                )
                                WinDivider()
                                SettingsCaptureOptionRow(
                                    title = "系统音频捕获",
                                    status = null,
                                    description = "使用 Android 原生系统授权捕获，每次连接需确认共享屏幕",
                                    selected = state.captureMode == CaptureMode.MEDIA_PROJECTION,
                                    onClick = { app.setCaptureMode(CaptureMode.MEDIA_PROJECTION) }
                                )
                                WinDivider()
                                Text(
                                    text = "捕获方式在下次连接时生效。未授予 Shizuku 或 Shizuku 未运行时，会自动使用系统捕获。",
                                    fontSize = 11.5.sp,
                                    lineHeight = 16.sp,
                                    color = c.textSecondary,
                                    modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp)
                                )
                            }
                        }
                    }

                    item(key = "cap_shizuku_group") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            WinSectionHeader(title = "Shizuku 授权")
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                Row(
                                    modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    AirStatusDot(
                                        color = when {
                                            state.shizukuGranted -> c.success
                                            state.shizukuAvailable -> c.warning
                                            else -> c.textSecondary
                                        }
                                    )
                                    Spacer(Modifier.width(10.dp))
                                    Column(
                                        modifier = Modifier.weight(1f),
                                        verticalArrangement = Arrangement.spacedBy(2.dp)
                                    ) {
                                        Text(
                                            text = when {
                                                state.shizukuGranted -> "已授权"
                                                state.shizukuAvailable -> "未授权"
                                                else -> "未运行"
                                            },
                                            fontSize = 14.sp,
                                            fontWeight = FontWeight.Medium,
                                            color = c.textPrimary
                                        )
                                        Text(
                                            text = when {
                                                state.shizukuGranted -> "可直接使用免弹窗内录"
                                                state.shizukuAvailable -> "服务已运行，点击请求授权"
                                                else -> "请先启动 Shizuku（无线调试方式），普通系统捕获不受影响"
                                            },
                                            fontSize = 12.sp,
                                            lineHeight = 16.sp,
                                            color = c.textSecondary
                                        )
                                    }
                                    if (!state.shizukuGranted) {
                                        Spacer(Modifier.width(10.dp))
                                        WinButton(
                                            text = if (state.shizukuAvailable) "请求授权" else "打开 Shizuku",
                                            onClick = {
                                                if (state.shizukuAvailable) {
                                                    onRequestShizuku()
                                                } else {
                                                    val launchIntent = ctx.packageManager
                                                        .getLaunchIntentForPackage("moe.shizuku.privileged.api")
                                                    if (launchIntent != null) {
                                                        runCatching { ctx.startActivity(launchIntent) }
                                                            .onSuccess { shizukuLaunchHint = null }
                                                            .onFailure {
                                                                shizukuLaunchHint = "无法启动 Shizuku，可先使用系统音频捕获"
                                                            }
                                                    } else {
                                                        shizukuLaunchHint = "未找到 Shizuku 应用，可先使用系统音频捕获"
                                                    }
                                                }
                                            }
                                        )
                                    }
                                }
                            }
                            shizukuLaunchHint?.let { hint ->
                                Text(
                                    text = hint,
                                    fontSize = 12.sp,
                                    color = c.warning,
                                    modifier = Modifier.padding(horizontal = 2.dp)
                                )
                            }
                        }
                    }

                    item(key = "cap_pair_header") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 8.dp),
                            verticalArrangement = Arrangement.spacedBy(4.dp)
                        ) {
                            WinSectionHeader(title = "HomePod 配对")
                            Text(
                                text = "通常可直接连接；若音箱要求密码配对或临时配对失败，可在此完成密码配对。配对凭据会加密保存在本机。",
                                fontSize = 12.sp,
                                lineHeight = 17.sp,
                                color = c.textSecondary
                            )
                        }
                    }

                    pairUi.message?.let { msg ->
                        item(key = "cap_pair_message") {
                            Box(modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp)) {
                                WinInfoBar(
                                    text = msg,
                                    kind = if (pairUi.isError) NoticeKind.Error else NoticeKind.Success
                                )
                            }
                        }
                    }

                    if (pairUi.active) {
                        item(key = "cap_pair_active") {
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                Column(
                                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    Text(
                                        text = "正在配对：${pairUi.deviceName.ifBlank { pairUi.host }}",
                                        fontSize = 14.sp,
                                        fontWeight = FontWeight.Medium,
                                        color = c.textPrimary
                                    )
                                    if (pairUi.host.isNotBlank() && pairUi.deviceName.isNotBlank()) {
                                        Text(text = pairUi.host, fontSize = 12.sp, color = c.textSecondary)
                                    }
                                    if (pairUi.pinRequired) {
                                        WinTextField(
                                            value = pin,
                                            onValueChange = { raw ->
                                                pin = raw.filter { it.isDigit() }.take(8)
                                                if (pinError != null) pinError = null
                                            },
                                            label = "音箱播报的配对码（4–8 位数字）",
                                            supportingText = pinError,
                                            isError = pinError != null,
                                            keyboardType = KeyboardType.Number,
                                            enabled = !pairUi.busy,
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                            WinButton(
                                                text = "提交配对码",
                                                onClick = {
                                                    val failure = runCatching {
                                                        app.homePodPairing.submitPin(pin)
                                                    }.exceptionOrNull()
                                                    pinError = failure?.message
                                                },
                                                primary = true,
                                                enabled = pin.length in 4..8 && !pairUi.busy,
                                                loading = pairUi.busy,
                                                modifier = Modifier.weight(1f)
                                            )
                                            WinButton(
                                                text = "取消",
                                                onClick = {
                                                    pinError = null
                                                    pin = ""
                                                    app.homePodPairing.cancel()
                                                },
                                                modifier = Modifier.weight(1f)
                                            )
                                        }
                                    } else {
                                        Row(verticalAlignment = Alignment.CenterVertically) {
                                            CircularProgressIndicator(
                                                modifier = Modifier.size(18.dp),
                                                strokeWidth = 2.dp,
                                                color = c.accent
                                            )
                                            Spacer(Modifier.width(10.dp))
                                            Text(
                                                text = "正在等待音箱播报配对码…",
                                                fontSize = 12.sp,
                                                color = c.textSecondary
                                            )
                                        }
                                        WinButton(
                                            text = "取消",
                                            onClick = {
                                                pin = ""
                                                pinError = null
                                                app.homePodPairing.cancel()
                                            },
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                    }
                                }
                            }
                        }
                    } else {
                        item(key = "cap_pair_candidates") {
                            Column(
                                modifier = Modifier.fillMaxWidth().padding(top = 12.dp),
                                verticalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                WinSectionHeader(
                                    title = "可配对的音箱",
                                    trailing = {
                                        Text(
                                            text = "刷新",
                                            fontSize = 12.sp,
                                            color = c.accentText,
                                            modifier = Modifier
                                                .clip(RoundedCornerShape(4.dp))
                                                .clickable { app.discovery.refresh() }
                                                .padding(horizontal = 8.dp, vertical = 4.dp)
                                        )
                                    }
                                )
                                WinCard(modifier = Modifier.fillMaxWidth()) {
                                    val candidates = discovered.take(4)
                                    if (candidates.isEmpty()) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
                                            verticalAlignment = Alignment.CenterVertically
                                        ) {
                                            Text(
                                                text = "未发现在线 HomePod",
                                                fontSize = 12.sp,
                                                color = c.textSecondary,
                                                modifier = Modifier.weight(1f)
                                            )
                                            WinButton(
                                                text = "刷新",
                                                onClick = { app.discovery.refresh() }
                                            )
                                        }
                                    } else {
                                        candidates.forEachIndexed { index, dev ->
                                            SettingsDevicePairRow(
                                                device = dev,
                                                onPair = { app.homePodPairing.start(dev) }
                                            )
                                            if (index != candidates.lastIndex) {
                                                WinDivider()
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                1 -> {
                    item(key = "app_mode_group") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            WinSectionHeader(title = "应用模式")
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                Box(modifier = Modifier.fillMaxWidth().padding(12.dp)) {
                                    WinSegmented(
                                        options = listOf("跟随系统", "浅色", "深色"),
                                        selectedIndex = when (themeMode) {
                                            "light" -> 1
                                            "dark" -> 2
                                            else -> 0
                                        },
                                        onSelect = { idx ->
                                            app.setThemeMode(listOf("system", "light", "dark")[idx])
                                        },
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                }
                            }
                        }
                    }

                    item(key = "accent_group") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            WinSectionHeader(title = "主题色")
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                Column(
                                    modifier = Modifier.fillMaxWidth().padding(14.dp),
                                    verticalArrangement = Arrangement.spacedBy(12.dp)
                                ) {
                                    AccentSwatches.chunked(3).forEach { rowSwatches ->
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                                        ) {
                                            rowSwatches.forEach { swatch ->
                                                val hex = settingsSwatchHex(swatch)
                                                val label = settingsSwatchLabel(swatch)
                                                val swatchColor = settingsParseColor(hex)
                                                val selected = hex == settingsNormalizeHex(accentHex)
                                                Column(
                                                    modifier = Modifier
                                                        .weight(1f)
                                                        .clip(RoundedCornerShape(8.dp))
                                                        .clickable { app.setAccentHex(hex) }
                                                        .padding(vertical = 6.dp),
                                                    horizontalAlignment = Alignment.CenterHorizontally,
                                                    verticalArrangement = Arrangement.spacedBy(6.dp)
                                                ) {
                                                    Box(
                                                        modifier = Modifier
                                                            .size(36.dp)
                                                            .clip(CircleShape)
                                                            .background(swatchColor)
                                                            .border(
                                                                width = if (selected) 2.5.dp else 1.dp,
                                                                color = if (selected) c.accent else c.border,
                                                                shape = CircleShape
                                                            ),
                                                        contentAlignment = Alignment.Center
                                                    ) {
                                                        if (selected) {
                                                            Icon(
                                                                imageVector = Icons.Outlined.Check,
                                                                contentDescription = null,
                                                                tint = if (swatchColor.luminance() > 0.45f) {
                                                                    Color(0xFF1A1A1A)
                                                                } else {
                                                                    Color.White
                                                                },
                                                                modifier = Modifier.size(18.dp)
                                                            )
                                                        }
                                                    }
                                                    Text(
                                                        text = label,
                                                        fontSize = 12.sp,
                                                        fontWeight = if (selected) FontWeight.Medium else FontWeight.Normal,
                                                        color = if (selected) c.accentText else c.textSecondary,
                                                        maxLines = 1
                                                    )
                                                }
                                            }
                                            repeat(3 - rowSwatches.size) {
                                                Spacer(modifier = Modifier.weight(1f))
                                            }
                                        }
                                    }
                                    WinDivider()
                                    val currentName = AccentSwatches
                                        .firstOrNull { settingsSwatchHex(it) == settingsNormalizeHex(accentHex) }
                                        ?.let { settingsSwatchLabel(it) } ?: "自定义"
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            text = "当前主题色",
                                            fontSize = 12.sp,
                                            color = c.textSecondary,
                                            modifier = Modifier.weight(1f)
                                        )
                                        Text(
                                            text = "$currentName · ${settingsNormalizeHex(accentHex)}",
                                            color = c.textPrimary,
                                            style = AirTossType.caption.copy(
                                                fontSize = 12.sp,
                                                fontWeight = FontWeight.Medium,
                                                fontFeatureSettings = "tnum"
                                            )
                                        )
                                    }
                                }
                            }
                        }
                    }
                }

                else -> {
                    item(key = "about_brand") {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                            verticalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            WinSectionHeader(title = "关于 AirToss")
                            WinCard(modifier = Modifier.fillMaxWidth()) {
                                Row(
                                    modifier = Modifier.fillMaxWidth().padding(16.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Image(
                                        painter = painterResource(R.drawable.airtoss_icon),
                                        contentDescription = null,
                                        modifier = Modifier.size(48.dp).clip(RoundedCornerShape(10.dp))
                                    )
                                    Spacer(Modifier.width(12.dp))
                                    Column(
                                        modifier = Modifier.weight(1f),
                                        verticalArrangement = Arrangement.spacedBy(3.dp)
                                    ) {
                                        Text(
                                            text = "AirToss",
                                            fontSize = 17.sp,
                                            fontWeight = FontWeight.SemiBold,
                                            color = c.textPrimary
                                        )
                                        Text(
                                            text = "HomePod 音频接力与多端中枢",
                                            fontSize = 12.sp,
                                            color = c.textSecondary
                                        )
                                    }
                                    Text(
                                        text = "v${BuildConfig.VERSION_NAME}",
                                        fontSize = 12.sp,
                                        color = c.accentText
                                    )
                                }
                            }
                        }
                    }

                    item(key = "about_info") {
                        WinCard(modifier = Modifier.fillMaxWidth()) {
                            SettingsAboutRow(
                                label = "版本号",
                                value = "${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})"
                            )
                            WinDivider()
                            SettingsAboutRow(label = "捕获能力", value = "Shizuku 内录 + 系统授权捕获")
                            WinDivider()
                            SettingsAboutRow(
                                label = "中枢协议",
                                value = "v${LanControlProtocol.PROTOCOL_VERSION}"
                            )
                            WinDivider()
                            SettingsAboutRow(
                                label = "运行平台",
                                value = "Android ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT})"
                            )
                        }
                    }
                }
            }
        }
    }
}


@Composable
private fun SettingsCaptureOptionRow(
    title: String,
    status: String?,
    description: String,
    selected: Boolean,
    onClick: () -> Unit
) {
    val c = LocalAirColors.current
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(6.dp))
            .clickable(onClick = onClick)
            .padding(horizontal = 14.dp, vertical = 12.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(3.dp)) {
            Text(
                text = title,
                fontSize = 14.sp,
                fontWeight = FontWeight.Medium,
                color = c.textPrimary
            )
            if (status != null) {
                Text(
                    text = status,
                    fontSize = 12.sp,
                    color = if (status.startsWith("未授权")) c.warning else c.accentText
                )
            }
            Text(text = description, fontSize = 12.sp, lineHeight = 17.sp, color = c.textSecondary)
        }
        Spacer(Modifier.width(12.dp))
        Box(
            modifier = Modifier
                .size(20.dp)
                .border(
                    width = if (selected) 2.dp else 1.5.dp,
                    color = if (selected) c.accent else c.textSecondary,
                    shape = CircleShape
                ),
            contentAlignment = Alignment.Center
        ) {
            if (selected) {
                Box(
                    modifier = Modifier
                        .size(10.dp)
                        .background(c.accent, CircleShape)
                )
            }
        }
    }
}

@Composable
private fun SettingsDevicePairRow(device: HomePodDevice, onPair: () -> Unit) {
    val c = LocalAirColors.current
    Row(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(
                text = device.name,
                fontSize = 14.sp,
                fontWeight = FontWeight.Medium,
                color = c.textPrimary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Text(text = "${device.host}:${device.port}", fontSize = 11.5.sp, color = c.textSecondary)
        }
        Spacer(Modifier.width(10.dp))
        WinButton(text = "配对", onClick = onPair)
    }
}

@Composable
private fun SettingsAboutRow(label: String, value: String) {
    val c = LocalAirColors.current
    Row(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(text = label, fontSize = 12.sp, color = c.textSecondary)
        Spacer(Modifier.width(12.dp))
        Text(
            text = value,
            fontSize = 12.5.sp,
            fontWeight = FontWeight.Medium,
            color = c.textPrimary,
            textAlign = TextAlign.End,
            maxLines = 2,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f)
        )
    }
}

private fun settingsNormalizeHex(raw: String): String {
    val trimmed = raw.trim()
    return (if (trimmed.startsWith("#")) trimmed else "#$trimmed").uppercase()
}

private fun settingsSwatchHex(swatch: Pair<String, String>): String {
    val raw = if (swatch.first.contains("#")) swatch.first else swatch.second
    return settingsNormalizeHex(raw)
}

private fun settingsSwatchLabel(swatch: Pair<String, String>): String {
    return if (swatch.first.contains("#")) swatch.second else swatch.first
}

private fun settingsParseColor(hex: String): Color {
    return Color(android.graphics.Color.parseColor(hex))
}
