package com.airtoss.android.ui

import android.content.Intent
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material3.Icon
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.BuildConfig
import com.airtoss.android.model.StreamUiState

@Composable
internal fun HistoryTab(app: AirTossApp, state: StreamUiState, onBackToPlayback: () -> Unit) {
    val c = LocalAirColors.current
    val ctx = LocalContext.current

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
            item(key = "history_header") {
                Box(modifier = Modifier.fillMaxWidth().padding(bottom = 10.dp)) {
                    WinPageHeader(
                        title = "运行记录",
                        breadcrumb = true,
                        onBreadcrumbClick = onBackToPlayback,
                        trailing = {
                            Row(
                                horizontalArrangement = Arrangement.spacedBy(4.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = "标记卡顿",
                                    fontSize = 12.sp,
                                    color = c.accentText,
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(4.dp))
                                        .clickable { app.markStutter() }
                                        .padding(horizontal = 8.dp, vertical = 6.dp)
                                )
                                HistoryHeaderShareButton(
                                    enabled = state.logs.isNotEmpty(),
                                    onClick = {
                                        val shareText = buildString {
                                            appendLine("AirToss v${BuildConfig.VERSION_NAME}")
                                            appendLine("状态：${state.status}（${if (state.active) "已连接" else "未连接"}）")
                                            appendLine("设备：${state.currentDeviceName ?: "—"}")
                                            appendLine("捕获方式：${state.activeCaptureMode?.label ?: state.captureMode.label}")
                                            val applied = state.appliedLatencyMs
                                            appendLine(
                                                if (applied != null) {
                                                    "目标延迟：${applied} ms（设定 ${state.latencyMs} ms）"
                                                } else {
                                                    "目标延迟：${state.latencyMs} ms"
                                                }
                                            )
                                            appendLine("欠载：${state.underruns} 次 · 重传：${state.retransmits} 次")
                                            appendLine("--------------------")
                                            state.logs.asReversed().forEach { appendLine(it) }
                                        }
                                        val intent = Intent(Intent.ACTION_SEND).apply {
                                            type = "text/plain"
                                            putExtra(Intent.EXTRA_SUBJECT, "AirToss 运行日志")
                                            putExtra(Intent.EXTRA_TEXT, shareText)
                                        }
                                        runCatching {
                                            ctx.startActivity(
                                                Intent.createChooser(intent, "分享运行日志")
                                                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                                            )
                                        }.onFailure {
                                            app.log("无法打开系统分享面板")
                                        }
                                    }
                                )
                            }
                        }
                    )
                }
            }

            item(key = "history_link_diag") {
                Column(
                    modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    WinSectionHeader(title = "链路诊断")
                    WinCard(modifier = Modifier.fillMaxWidth()) {
                        val dotColor = when {
                            state.active && (state.hasRecentAudio || state.hasAudioSignal) -> c.success
                            state.active || state.connecting -> c.warning
                            else -> c.textSecondary
                        }
                        val statusText = when {
                            !state.active -> "未连接 HomePod"
                            state.sourceMediaMuted -> "手机媒体流已静音，音箱无声音"
                            state.hasRecentAudio || state.hasAudioSignal -> "音频信号正常"
                            state.capturedFrames > 0 -> "已连接，等待播放声音"
                            else -> "会话建立中"
                        }
                        val modeTagSource = if (state.active) {
                            (state.activeCaptureMode ?: state.captureMode).label
                        } else {
                            state.captureMode.label
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            AirStatusDot(color = dotColor)
                            Spacer(Modifier.width(10.dp))
                            Text(
                                text = statusText,
                                fontSize = 13.sp,
                                fontWeight = FontWeight.Medium,
                                color = c.textPrimary,
                                modifier = Modifier.weight(1f)
                            )
                            Spacer(Modifier.width(8.dp))
                            Text(
                                text = modeTagSource.substringBefore("（"),
                                fontSize = 12.sp,
                                color = c.accentText,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        WinDivider()
                        HistoryInfoRow(label = "当前设备", value = state.currentDeviceName ?: "—")
                        WinDivider()
                        HistoryInfoRow(
                            label = "捕获方式",
                            value = state.activeCaptureMode?.label ?: state.captureMode.label
                        )
                        WinDivider()
                        HistoryInfoRow(
                            label = "目标延迟",
                            value = state.appliedLatencyMs?.let { "${it} ms（设定 ${state.latencyMs}）" }
                                ?: "${state.latencyMs} ms"
                        )
                        WinDivider()
                        HistoryInfoRow(
                            label = "已发送音频包",
                            value = String.format("%,d", state.sentPackets),
                            tabularValue = true
                        )
                    }
                }
            }

            item(key = "history_kpi") {
                Column(modifier = Modifier.fillMaxWidth().padding(bottom = 12.dp)) {
                    WinCard(modifier = Modifier.fillMaxWidth()) {
                        Row(
                            modifier = Modifier.fillMaxWidth().height(IntrinsicSize.Min),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            HistoryKpiCell(
                                label = "采集 P95",
                                value = state.localQueueMs?.let { "%.1f".format(it) } ?: "—",
                                unit = "ms",
                                dotColor = c.success,
                                modifier = Modifier.weight(1f)
                            )
                            HistoryKpiDivider()
                            HistoryKpiCell(
                                label = "欠载",
                                value = state.underruns.toString(),
                                unit = "次",
                                dotColor = c.accent,
                                modifier = Modifier.weight(1f)
                            )
                            HistoryKpiDivider()
                            HistoryKpiCell(
                                label = "重传",
                                value = state.retransmits.toString(),
                                unit = "次",
                                dotColor = c.warning,
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }
                    val latestLog = state.logs.firstOrNull()
                    if (latestLog != null) {
                        Spacer(Modifier.height(8.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth().padding(horizontal = 2.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "最新动态",
                                fontSize = 11.sp,
                                fontWeight = FontWeight.Medium,
                                color = c.accentText,
                                modifier = Modifier.padding(end = 8.dp)
                            )
                            Text(
                                text = parseHistoryLogLine(latestLog).second,
                                fontSize = 11.5.sp,
                                color = c.textSecondary,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }
                }
            }

            item(key = "history_logs_header") {
                Box(modifier = Modifier.fillMaxWidth().padding(bottom = 8.dp)) {
                    WinSectionHeader(
                        title = "运行记录",
                        trailing = {
                            Text(
                                text = "${state.logs.size} 条",
                                fontSize = 12.sp,
                                color = c.textSecondary
                            )
                        }
                    )
                }
            }

            if (state.logs.isEmpty()) {
                item(key = "history_logs_empty") {
                    WinCard(modifier = Modifier.fillMaxWidth()) {
                        Column(
                            modifier = Modifier.fillMaxWidth().padding(24.dp),
                            horizontalAlignment = Alignment.CenterHorizontally
                        ) {
                            Icon(
                                imageVector = Icons.Outlined.Info,
                                contentDescription = null,
                                tint = c.textSecondary,
                                modifier = Modifier.size(28.dp)
                            )
                            Spacer(Modifier.height(10.dp))
                            Text(
                                text = "暂无运行记录",
                                fontSize = 14.sp,
                                fontWeight = FontWeight.Medium,
                                color = c.textPrimary
                            )
                            Spacer(Modifier.height(4.dp))
                            Text(
                                text = "连接、切换与接力事件会记录在这里",
                                fontSize = 12.sp,
                                color = c.textSecondary,
                                textAlign = TextAlign.Center
                            )
                        }
                    }
                }
            } else {
                items(
                    count = state.logs.size,
                    key = { index -> index }
                ) { index ->
                    HistoryLogRow(
                        line = state.logs[index],
                        topRounded = index == 0,
                        bottomRounded = index == state.logs.lastIndex,
                        showDivider = index != state.logs.lastIndex
                    )
                }
            }
        }
    }
}

@Composable
private fun HistoryHeaderShareButton(enabled: Boolean, onClick: () -> Unit) {
    val c = LocalAirColors.current
    Surface(
        onClick = onClick,
        enabled = enabled,
        modifier = Modifier.height(32.dp),
        shape = RoundedCornerShape(4.dp),
        color = Color.Transparent,
        contentColor = if (enabled) c.accentText else c.textSecondary
    ) {
        Box(
            modifier = Modifier.padding(horizontal = 10.dp),
            contentAlignment = Alignment.Center
        ) {
            Text(text = "分享日志", fontSize = 12.sp, maxLines = 1)
        }
    }
}

@Composable
private fun HistoryInfoRow(label: String, value: String, tabularValue: Boolean = false) {
    val c = LocalAirColors.current
    Row(
        modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            text = label,
            fontSize = 12.sp,
            color = c.textSecondary,
            modifier = Modifier.padding(end = 16.dp)
        )
        Text(
            text = value,
            color = c.textPrimary,
            textAlign = TextAlign.End,
            style = AirTossType.body.copy(
                fontSize = 12.5.sp,
                fontWeight = FontWeight.Medium,
                fontFeatureSettings = if (tabularValue) "tnum" else AirTossType.body.fontFeatureSettings
            ),
            modifier = Modifier.weight(1f)
        )
    }
}

@Composable
private fun HistoryKpiCell(
    label: String,
    value: String,
    unit: String,
    dotColor: Color,
    modifier: Modifier = Modifier
) {
    val c = LocalAirColors.current
    Column(
        modifier = modifier.padding(horizontal = 12.dp, vertical = 12.dp),
        horizontalAlignment = Alignment.Start
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(
                modifier = Modifier
                    .size(6.dp)
                    .background(dotColor, CircleShape)
            )
            Spacer(Modifier.width(5.dp))
            Text(text = label, fontSize = 11.sp, color = c.textSecondary, maxLines = 1)
        }
        Spacer(Modifier.height(8.dp))
        Row(verticalAlignment = Alignment.Bottom) {
            Text(
                text = value,
                color = c.textPrimary,
                style = AirTossType.kpi.copy(
                    fontSize = 21.sp,
                    lineHeight = 24.sp,
                    fontWeight = FontWeight.SemiBold,
                    fontFeatureSettings = "tnum"
                ),
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier.weight(1f, fill = false)
            )
            Spacer(Modifier.width(3.dp))
            Text(
                text = unit,
                fontSize = 11.sp,
                lineHeight = 15.sp,
                color = c.textSecondary,
                modifier = Modifier.padding(bottom = 1.dp)
            )
        }
    }
}

@Composable
private fun HistoryKpiDivider() {
    val c = LocalAirColors.current
    Box(
        modifier = Modifier
            .width(1.dp)
            .height(56.dp)
            .background(c.divider)
    )
}

@Composable
private fun HistoryLogRow(
    line: String,
    topRounded: Boolean,
    bottomRounded: Boolean,
    showDivider: Boolean
) {
    val c = LocalAirColors.current
    val shape = RoundedCornerShape(
        topStart = if (topRounded) 6.dp else 0.dp,
        topEnd = if (topRounded) 6.dp else 0.dp,
        bottomStart = if (bottomRounded) 6.dp else 0.dp,
        bottomEnd = if (bottomRounded) 6.dp else 0.dp
    )
    val parsed = remember(line) { parseHistoryLogLine(line) }
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(shape)
            .background(c.card)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth().padding(horizontal = 14.dp, vertical = 10.dp),
            verticalAlignment = Alignment.Top
        ) {
            Text(
                text = parsed.first,
                fontSize = 11.sp,
                lineHeight = 18.sp,
                fontFamily = FontFamily.Monospace,
                color = c.textSecondary,
                maxLines = 1,
                modifier = Modifier.width(64.dp)
            )
            Text(
                text = parsed.second,
                fontSize = 13.sp,
                lineHeight = 18.sp,
                color = c.textPrimary,
                modifier = Modifier.weight(1f)
            )
        }
        if (showDivider) {
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(start = 78.dp)
                    .height(1.dp)
                    .background(c.divider)
            )
        }
    }
}

private fun parseHistoryLogLine(line: String): Pair<String, String> {
    val parts = line.split("  ", limit = 2)
    return if (parts.size == 2 && parts[0].trim().matches(Regex("\\d{2}:\\d{2}:\\d{2}"))) {
        parts[0].trim() to parts[1]
    } else {
        "·" to line
    }
}
