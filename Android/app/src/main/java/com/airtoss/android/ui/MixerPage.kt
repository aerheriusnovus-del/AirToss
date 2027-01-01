package com.airtoss.android.ui

import androidx.compose.foundation.Canvas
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
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.model.EqPreset
import com.airtoss.android.model.StreamUiState
import java.util.Locale
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.ln
import kotlin.math.log10
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin
import kotlin.math.sqrt

private val EQ_BAND_FREQS = doubleArrayOf(32.0, 64.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0)
private const val EQ_BAND_Q = 1.4142135623730951

private class BiquadBand(
    val b0: Double,
    val b1: Double,
    val b2: Double,
    val a1: Double,
    val a2: Double
)

private fun safeGain(gainsDb: FloatArray, index: Int): Double {
    val raw = if (index < gainsDb.size) gainsDb[index] else 0f
    return if (raw.isFinite()) raw.toDouble().coerceIn(-12.0, 12.0) else 0.0
}

private fun peakingBand(sampleRate: Double, freq: Double, gainDb: Double): BiquadBand {
    if (abs(gainDb) < 0.01 || freq >= sampleRate * 0.48) {
        return BiquadBand(1.0, 0.0, 0.0, 0.0, 0.0)
    }
    val a = 10.0.pow(gainDb / 40.0)
    val w0 = 2.0 * PI * freq / sampleRate
    val alpha = sin(w0) / (2.0 * EQ_BAND_Q)
    val cosW0 = cos(w0)
    val b0 = 1.0 + alpha * a
    val b1 = -2.0 * cosW0
    val b2 = 1.0 - alpha * a
    val a0 = 1.0 + alpha / a
    val a1 = -2.0 * cosW0
    val a2 = 1.0 - alpha / a
    return BiquadBand(b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0)
}

internal fun eqFrequencyResponse(
    gainsDb: FloatArray,
    sampleRate: Double = 48000.0
): List<Pair<Double, Double>> {
    val sr = if (sampleRate.isFinite() && sampleRate > 0.0) sampleRate else 48000.0
    val preampDb = safeGain(gainsDb, 0)
    val bands = Array(10) { i -> peakingBand(sr, EQ_BAND_FREQS[i], safeGain(gainsDb, i + 1)) }
    val minFreq = 28.0
    val maxFreq = 18000.0
    val count = 96
    val ratio = maxFreq / minFreq
    return List(count) { idx ->
        val freq = minFreq * ratio.pow(idx.toDouble() / (count - 1))
        val w = 2.0 * PI * freq / sr
        val cosW = cos(w)
        val sinW = sin(w)
        val cos2W = cos(2.0 * w)
        val sin2W = sin(2.0 * w)
        var mag = 1.0
        for (b in bands) {
            val nRe = b.b0 + b.b1 * cosW + b.b2 * cos2W
            val nIm = -(b.b1 * sinW + b.b2 * sin2W)
            val dRe = 1.0 + b.a1 * cosW + b.a2 * cos2W
            val dIm = -(b.a1 * sinW + b.a2 * sin2W)
            val den = dRe * dRe + dIm * dIm
            val power = (nRe * nRe + nIm * nIm) / den
            mag *= sqrt(power)
        }
        val db = if (mag.isFinite() && mag > 1e-12) 20.0 * log10(mag) + preampDb else 0.0
        Pair(freq, db)
    }
}

@Composable
internal fun MixerTab(app: AirTossApp, state: StreamUiState, onBackToPlayback: () -> Unit) {
    val c = LocalAirColors.current
    var detailed by rememberSaveable { mutableStateOf(false) }

    Box(Modifier.fillMaxSize().background(c.canvas).statusBarsPadding()) {
        Box(Modifier.fillMaxSize(), contentAlignment = Alignment.TopCenter) {
            LazyColumn(
                modifier = Modifier.widthIn(max = 640.dp).fillMaxWidth(),
                contentPadding = PaddingValues(start = 16.dp, end = 16.dp, top = 2.dp, bottom = 112.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                item {
                    WinPageHeader(
                        title = "混音台",
                        breadcrumb = true,
                        onBreadcrumbClick = onBackToPlayback,
                        trailing = {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                AirStatusDot(color = if (state.active) c.success else c.textSecondary)
                                Spacer(Modifier.width(6.dp))
                                Text(
                                    text = if (state.active) "正在生效" else "未连接",
                                    style = AirTossType.caption,
                                    color = if (state.active) c.textPrimary else c.textSecondary
                                )
                            }
                        }
                    )
                }

                item {
                    if (!state.active) {
                        WinInfoBar(text = "未连接音箱 · 当前均衡与音量将在连接后应用", kind = NoticeKind.Info)
                    } else {
                        Text(
                            text = "调整会实时作用于当前推流 · 保存于本机",
                            style = AirTossType.caption,
                            color = c.textSecondary,
                            modifier = Modifier.padding(start = 4.dp, top = 4.dp)
                        )
                    }
                }

                item {
                    Column(Modifier.fillMaxWidth()) {
                        WinSectionHeader("主音量")
                        Spacer(Modifier.height(6.dp))
                        VolumeCard(app = app, state = state, subtitle = if (state.active) "已连接 · 实时同步音箱音量" else "连接后同步到音箱")
                    }
                }

                item {
                    EqualizerCard(
                        app = app,
                        state = state,
                        detailed = detailed,
                        onDetailedChange = { detailed = it }
                    )
                }
            }
        }
    }
}

@Composable
private fun EqualizerCard(
    app: AirTossApp,
    state: StreamUiState,
    detailed: Boolean,
    onDetailedChange: (Boolean) -> Unit
) {
    val c = LocalAirColors.current
    var draft by remember { mutableStateOf(state.eqGains.copyOf()) }
    var eqDragging by remember { mutableStateOf(false) }
    val lastPreviewAt = remember { longArrayOf(0L) }

    LaunchedEffect(state.eqGains) {
        if (!eqDragging) {
            draft = state.eqGains.copyOf()
        }
    }

    val activePreset = EqPreset.PRESETS.firstOrNull { preset ->
        preset.gains11.indices.all { i -> abs(draft.getOrElse(i) { 0f } - preset.gains11[i]) <= 0.05f }
    }?.name ?: "自定义"

    WinCard {
        Column(Modifier.fillMaxWidth().padding(16.dp)) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween,
                modifier = Modifier.fillMaxWidth()
            ) {
                Text(text = "均衡器", style = AirTossType.cardTitle, color = c.textPrimary)
                WinSegmented(
                    options = listOf("简易", "详细"),
                    selectedIndex = if (detailed) 1 else 0,
                    onSelect = { idx -> onDetailedChange(idx == 1) },
                    modifier = Modifier.width(148.dp)
                )
            }
            Spacer(Modifier.height(6.dp))
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                Text(
                    text = "10 频段均衡 + 前级增益 · 实时作用于推流",
                    style = AirTossType.caption,
                    color = c.textSecondary,
                    modifier = Modifier.weight(1f)
                )
                Text(
                    text = activePreset,
                    fontSize = 12.sp,
                    color = c.accentText,
                    modifier = Modifier.padding(start = 8.dp)
                )
            }
            Spacer(Modifier.height(12.dp))
            val presets = EqPreset.PRESETS
            for (row in 0 until 2) {
                if (row > 0) Spacer(Modifier.height(8.dp))
                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    for (col in 0 until 3) {
                        val preset = presets[row * 3 + col]
                        val selected = activePreset == preset.name
                        Box(
                            modifier = Modifier
                                .weight(1f)
                                .height(36.dp)
                                .clip(RoundedCornerShape(4.dp))
                                .background(if (selected) c.accentSoft else c.card)
                                .border(
                                    width = 1.dp,
                                    color = if (selected) c.accent.copy(alpha = 0.5f) else c.border,
                                    shape = RoundedCornerShape(4.dp)
                                )
                                .clickable {
                                    draft = preset.gains11.copyOf()
                                    app.setEqGains(preset.gains11.copyOf())
                                },
                            contentAlignment = Alignment.Center
                        ) {
                            Text(
                                text = preset.name,
                                fontSize = 12.sp,
                                fontWeight = if (selected) FontWeight.Medium else FontWeight.Normal,
                                color = if (selected) c.accentText else c.textPrimary
                            )
                        }
                    }
                }
            }

            Spacer(Modifier.height(12.dp))
            Text("纵轴增益 -12 ～ +12 dB · 曲线为当前均衡响应", fontSize = 11.sp, color = c.textSecondary)
            Spacer(Modifier.height(6.dp))
            EqCurveCanvas(gains = draft)
            Spacer(Modifier.height(4.dp))
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                Text("32 Hz", fontSize = 11.sp, color = c.textSecondary)
                Text("250 Hz", fontSize = 11.sp, color = c.textSecondary)
                Text("1 kHz", fontSize = 11.sp, color = c.textSecondary)
                Text("4 kHz", fontSize = 11.sp, color = c.textSecondary)
                Text("16 kHz", fontSize = 11.sp, color = c.textSecondary)
            }
            Spacer(Modifier.height(8.dp))

            fun pushPreview(next: FloatArray) {
                draft = next
                val now = System.currentTimeMillis()
                if (now - lastPreviewAt[0] >= 40L) {
                    lastPreviewAt[0] = now
                    app.previewEqGains(next)
                }
            }

            fun finishEdit() {
                app.setEqGains(draft.copyOf())
                lastPreviewAt[0] = System.currentTimeMillis()
                eqDragging = false
            }

            if (!detailed) {
                val groups = listOf(
                    Triple("前级", "整体电平", listOf(0)),
                    Triple("低音", "32–125 Hz", listOf(1, 2, 3)),
                    Triple("人声", "250–2000 Hz", listOf(4, 5, 6, 7)),
                    Triple("高音", "4–16 kHz", listOf(8, 9, 10))
                )
                groups.forEach { (label, sub, indices) ->
                    val avg = indices.map { draft[it] }.average().toFloat().coerceIn(-12f, 12f)
                    EqGroupSliderRow(
                        label = label,
                        sub = sub,
                        value = avg,
                        onChange = { target ->
                            val delta = target - avg
                            val next = draft.copyOf()
                            for (i in indices) next[i] = (draft[i] + delta).coerceIn(-12f, 12f)
                            eqDragging = true
                            pushPreview(next)
                        },
                        onFinished = { finishEdit() }
                    )
                }
            } else {
                val bandLabels = listOf("前级", "32 Hz", "64 Hz", "125 Hz", "250 Hz", "500 Hz", "1k Hz", "2k Hz", "4k Hz", "8k Hz", "16k Hz")
                for (i in 0 until 11) {
                    val idx = i
                    DetailedEqSliderRow(
                        label = bandLabels[idx],
                        value = draft[idx].coerceIn(-12f, 12f),
                        onChange = { raw ->
                            val rounded = (raw * 2f).roundToInt() / 2f
                            val next = draft.copyOf()
                            next[idx] = rounded
                            eqDragging = true
                            pushPreview(next)
                        },
                        onFinished = { finishEdit() }
                    )
                }
            }
            Spacer(Modifier.height(8.dp))
            Row(
                horizontalArrangement = Arrangement.spacedBy(16.dp, Alignment.End),
                modifier = Modifier.fillMaxWidth()
            ) {
                Text(
                    text = "降低前级 1 dB",
                    fontSize = 12.sp,
                    color = if (draft[0] > -12f) c.accentText else c.textSecondary,
                    modifier = Modifier
                        .clip(RoundedCornerShape(4.dp))
                        .clickable(enabled = draft[0] > -12f) {
                            val next = draft.copyOf()
                            next[0] = (next[0] - 1f).coerceIn(-12f, 12f)
                            draft = next
                            app.setEqGains(next)
                        }
                        .padding(horizontal = 6.dp, vertical = 6.dp)
                )
                Text(
                    text = "还原平直",
                    fontSize = 12.sp,
                    color = c.accentText,
                    modifier = Modifier
                        .clip(RoundedCornerShape(4.dp))
                        .clickable {
                            val flat = FloatArray(11)
                            draft = flat
                            app.setEqGains(flat)
                        }
                        .padding(horizontal = 6.dp, vertical = 6.dp)
                )
            }
        }
    }
}

@Composable
private fun EqCurveCanvas(gains: FloatArray) {
    val c = LocalAirColors.current
    val curve = remember(gains) { eqFrequencyResponse(gains) }
    Canvas(
        modifier = Modifier
            .fillMaxWidth()
            .height(132.dp)
            .clip(RoundedCornerShape(6.dp))
            .background(c.track)
    ) {
        val padV = 6.dp.toPx()
        val padH = 6.dp.toPx()
        val chartH = (size.height - 2f * padV).coerceAtLeast(1f)
        fun yOf(db: Double): Float {
            val clamped = db.coerceIn(-15.0, 15.0)
            return padV + (((15.0 - clamped) / 30.0) * chartH).toFloat()
        }
        for (g in listOf(-12, -6, 0, 6, 12)) {
            val y = yOf(g.toDouble())
            drawLine(
                color = if (g == 0) c.textSecondary.copy(alpha = 0.35f) else c.textSecondary.copy(alpha = 0.14f),
                start = Offset(padH, y),
                end = Offset(size.width - padH, y),
                strokeWidth = 1.dp.toPx()
            )
        }
        val linePath = Path()
        val fillPath = Path()
        curve.forEachIndexed { idx, pair ->
            val xFrac = (ln(pair.first) - ln(28.0)) / (ln(18000.0) - ln(28.0))
            val x = padH + (xFrac.toFloat() * (size.width - 2f * padH))
            val y = yOf(pair.second)
            if (idx == 0) {
                linePath.moveTo(x, y)
                fillPath.moveTo(x, size.height - padV)
                fillPath.lineTo(x, y)
            } else {
                linePath.lineTo(x, y)
                fillPath.lineTo(x, y)
            }
        }
        if (curve.isNotEmpty()) {
            fillPath.lineTo(size.width - padH, size.height - padV)
            fillPath.close()
        }
        drawPath(path = fillPath, color = c.accent.copy(alpha = 0.10f))
        drawPath(
            path = linePath,
            color = c.accent,
            style = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
        )
    }
}

@Composable
private fun EqGroupSliderRow(
    label: String,
    sub: String,
    value: Float,
    onChange: (Float) -> Unit,
    onFinished: () -> Unit
) {
    val c = LocalAirColors.current
    Column(Modifier.fillMaxWidth().padding(top = 6.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
            Text(
                text = label,
                fontSize = 13.sp,
                fontWeight = FontWeight.Medium,
                color = c.textPrimary
            )
            Spacer(Modifier.width(8.dp))
            Text(text = sub, style = AirTossType.caption, color = c.textSecondary, modifier = Modifier.weight(1f))
            Text(
                text = String.format(Locale.US, "%.1f dB", value),
                style = AirTossType.caption.copy(fontFeatureSettings = "tnum"),
                color = c.textPrimary,
                textAlign = TextAlign.End
            )
        }
        WinSlider(
            value = value,
            onValueChange = onChange,
            valueRange = -12f..12f,
            onValueChangeFinished = onFinished,
            enabled = true,
            modifier = Modifier.fillMaxWidth()
        )
    }
}

@Composable
private fun DetailedEqSliderRow(
    label: String,
    value: Float,
    onChange: (Float) -> Unit,
    onFinished: () -> Unit
) {
    val c = LocalAirColors.current
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().height(44.dp)
    ) {
        Text(
            text = label,
            fontSize = 13.sp,
            fontWeight = FontWeight.Medium,
            color = c.textPrimary,
            modifier = Modifier.width(52.dp)
        )
        WinSlider(
            value = value,
            onValueChange = onChange,
            valueRange = -12f..12f,
            onValueChangeFinished = onFinished,
            enabled = true,
            modifier = Modifier.weight(1f)
        )
        Text(
            text = String.format(Locale.US, "%.1f dB", value),
            fontSize = 12.sp,
            color = c.textSecondary,
            textAlign = TextAlign.End,
            style = AirTossType.caption.copy(fontFeatureSettings = "tnum"),
            modifier = Modifier.width(54.dp)
        )
    }
}
