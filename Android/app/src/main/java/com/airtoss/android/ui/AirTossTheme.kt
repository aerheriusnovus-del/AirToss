package com.airtoss.android.ui

import android.app.Activity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.ProvidableCompositionLocal
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.WindowCompat

data class AirColors(
    val dark: Boolean,
    val canvas: Color,
    val card: Color,
    val cardSubtle: Color,
    val track: Color,
    val border: Color,
    val divider: Color,
    val textPrimary: Color,
    val textSecondary: Color,
    val accent: Color,
    val onAccent: Color,
    val accentText: Color,
    val accentSoft: Color,
    val success: Color,
    val warning: Color,
    val danger: Color,
    val navSurface: Color,
    val navSelected: Color
)

private fun relativeLuminance(c: Color): Double {
    fun lin(v: Float): Double {
        val d = v.toDouble()
        return if (d <= 0.04045) d / 12.92 else Math.pow((d + 0.055) / 1.055, 2.4)
    }
    return 0.2126 * lin(c.red) + 0.7152 * lin(c.green) + 0.0722 * lin(c.blue)
}

private fun contrastRatio(a: Color, b: Color): Double {
    val la = relativeLuminance(a)
    val lb = relativeLuminance(b)
    return (maxOf(la, lb) + 0.05) / (minOf(la, lb) + 0.05)
}

private fun parseHexColor(hex: String, fallback: Color): Color {
    val clean = hex.trim().removePrefix("#")
    if (clean.length != 6) return fallback
    val value = clean.toLongOrNull(16) ?: return fallback
    return Color((0xFF000000L or value).toInt())
}

private fun mixToward(color: Color, target: Color, fraction: Float): Color {
    val f = fraction.coerceIn(0f, 1f)
    return Color(
        red = color.red + (target.red - color.red) * f,
        green = color.green + (target.green - color.green) * f,
        blue = color.blue + (target.blue - color.blue) * f,
        alpha = 1f
    )
}

private fun adjustForContrast(base: Color, target: Color, reference: Color): Color {
    if (contrastRatio(base, reference) >= 4.52) return base
    var lo = 0f
    var hi = 1f
    var best = target
    repeat(24) {
        val mid = (lo + hi) / 2f
        val candidate = mixToward(base, target, mid)
        if (contrastRatio(candidate, reference) >= 4.52) {
            hi = mid
            best = candidate
        } else {
            lo = mid
        }
    }
    return best
}

private fun solidOverlay(base: Color, overlay: Color, alpha: Float): Color {
    val a = alpha.coerceIn(0f, 1f)
    return Color(
        red = overlay.red * a + base.red * (1f - a),
        green = overlay.green * a + base.green * (1f - a),
        blue = overlay.blue * a + base.blue * (1f - a),
        alpha = 1f
    )
}

private fun buildPalette(dark: Boolean, accentHex: String): AirColors {
    val defaultAccent = Color(0xFF265779)
    val requestedAccent = parseHexColor(accentHex, defaultAccent)

    val accentFill: Color
    val onAccent: Color
    if (!dark) {
        val blackCr = contrastRatio(requestedAccent, Color.Black)
        val whiteCr = contrastRatio(requestedAccent, Color.White)
        when {
            whiteCr >= 4.5 && whiteCr >= blackCr -> {
                accentFill = requestedAccent
                onAccent = Color.White
            }
            blackCr >= 4.5 -> {
                accentFill = requestedAccent
                onAccent = Color.Black
            }
            else -> {
                accentFill = adjustForContrast(requestedAccent, Color.Black, Color.White)
                onAccent = Color.White
            }
        }
    } else {
        accentFill = adjustForContrast(requestedAccent, Color.Black, Color.White)
        onAccent = Color.White
    }

    val cardColor = if (dark) Color(0xFF323232) else Color(0xFFFFFFFF)
    val accentTarget = if (dark) Color(0xFF323232) else Color(0xFFFFFFFF)
    val textAccent = adjustForContrast(
        base = requestedAccent,
        target = if (dark) Color.White else Color.Black,
        reference = accentTarget
    )

    return if (!dark) {
        AirColors(
            dark = false,
            canvas = Color(0xFFF3F4F6),
            card = Color(0xFFFFFFFF),
            cardSubtle = Color(0xFFF8F9FA),
            track = Color(0x0A000000),
            border = Color(0x0F000000),
            divider = Color(0x0F000000),
            textPrimary = Color(0xE6000000),
            textSecondary = Color(0xFF595959),
            accent = accentFill,
            onAccent = onAccent,
            accentText = textAccent,
            accentSoft = solidOverlay(Color.White, accentFill, 0.10f),
            success = Color(0xFF1F7A38),
            warning = Color(0xFFA85B00),
            danger = Color(0xFFC42B1C),
            navSurface = Color(0xF7FFFFFF),
            navSelected = Color(0xFFFFFFFF)
        )
    } else {
        AirColors(
            dark = true,
            canvas = Color(0xFF202020),
            card = Color(0xFF323232),
            cardSubtle = Color(0xFF2A2A2A),
            track = Color(0xFF262626),
            border = Color(0x16FFFFFF),
            divider = Color(0x14FFFFFF),
            textPrimary = Color(0xFFFFFFFF),
            textSecondary = Color(0xFFBFBFBF),
            accent = accentFill,
            onAccent = onAccent,
            accentText = textAccent,
            accentSoft = solidOverlay(cardColor, accentFill, 0.22f),
            success = Color(0xFF30D158),
            warning = Color(0xFFFF9F0A),
            danger = Color(0xFFFF8A80),
            navSurface = Color(0xF7323232),
            navSelected = Color(0xFF404040)
        )
    }
}

val LocalAirColors: ProvidableCompositionLocal<AirColors> = staticCompositionLocalOf {
    buildPalette(dark = false, accentHex = "#265779")
}

val AccentSwatches: List<Pair<String, String>> = listOf(
    "#265779" to "深石蓝",
    "#0071EC" to "苹果蓝",
    "#2B5B84" to "午夜靛",
    "#1F7A5C" to "松石绿",
    "#C85A17" to "暖陶橙",
    "#6E44B8" to "薰衣草紫"
)

object AirTossType {
    val pageTitle: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.SemiBold,
        fontSize = 23.sp,
        lineHeight = 30.sp
    )
    val heroTitle: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.SemiBold,
        fontSize = 20.sp,
        lineHeight = 26.sp
    )
    val cardTitle: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.SemiBold,
        fontSize = 14.sp,
        lineHeight = 20.sp
    )
    val body: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.Normal,
        fontSize = 13.sp,
        lineHeight = 18.sp
    )
    val caption: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.Normal,
        fontSize = 12.sp,
        lineHeight = 17.sp
    )
    val button: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.SemiBold,
        fontSize = 13.sp,
        lineHeight = 18.sp
    )
    val kpi: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.SemiBold,
        fontSize = 22.sp,
        lineHeight = 28.sp,
        fontFeatureSettings = "tnum"
    )
    val navLabel: TextStyle = TextStyle(
        fontFamily = FontFamily.Default,
        fontWeight = FontWeight.Normal,
        fontSize = 11.sp,
        lineHeight = 14.sp
    )
}

private fun buildColorScheme(palette: AirColors): ColorScheme {
    return if (!palette.dark) {
        lightColorScheme(
            primary = palette.accent,
            onPrimary = palette.onAccent,
            primaryContainer = palette.accentSoft,
            onPrimaryContainer = palette.accentText,
            secondary = palette.accent,
            onSecondary = palette.onAccent,
            secondaryContainer = palette.accentSoft,
            onSecondaryContainer = palette.accentText,
            tertiary = palette.accent,
            background = palette.canvas,
            onBackground = palette.textPrimary,
            surface = palette.card,
            onSurface = palette.textPrimary,
            surfaceVariant = palette.cardSubtle,
            onSurfaceVariant = palette.textSecondary,
            surfaceContainerLowest = Color(0xFFFFFFFF),
            surfaceContainerLow = palette.cardSubtle,
            surfaceContainer = palette.card,
            surfaceContainerHigh = Color(0xFFF2F3F5),
            surfaceContainerHighest = Color(0xFFECEEF1),
            outline = palette.textSecondary.copy(alpha = 0.4f),
            outlineVariant = palette.border,
            error = palette.danger,
            onError = Color.White,
            scrim = Color(0x52000000)
        )
    } else {
        darkColorScheme(
            primary = palette.accent,
            onPrimary = palette.onAccent,
            primaryContainer = palette.accentSoft,
            onPrimaryContainer = palette.accentText,
            secondary = palette.accent,
            onSecondary = palette.onAccent,
            secondaryContainer = palette.accentSoft,
            onSecondaryContainer = palette.accentText,
            tertiary = palette.accent,
            background = palette.canvas,
            onBackground = palette.textPrimary,
            surface = palette.card,
            onSurface = palette.textPrimary,
            surfaceVariant = palette.cardSubtle,
            onSurfaceVariant = palette.textSecondary,
            surfaceContainerLowest = Color(0xFF1B1B1B),
            surfaceContainerLow = Color(0xFF282828),
            surfaceContainer = palette.card,
            surfaceContainerHigh = Color(0xFF383838),
            surfaceContainerHighest = Color(0xFF404040),
            outline = palette.textSecondary.copy(alpha = 0.4f),
            outlineVariant = palette.border,
            error = palette.danger,
            onError = Color(0xFF202020),
            scrim = Color(0xB3000000)
        )
    }
}

@Composable
fun AirTossTheme(
    darkTheme: Boolean = isSystemInDarkTheme(),
    accentHex: String = "#265779",
    content: @Composable () -> Unit
) {
    val palette = buildPalette(dark = darkTheme, accentHex = accentHex)
    AirTossSystemBars(darkTheme = darkTheme)
    CompositionLocalProvider(LocalAirColors provides palette) {
        MaterialTheme(
            colorScheme = buildColorScheme(palette),
            shapes = Shapes(
                small = RoundedCornerShape(4.dp),
                medium = RoundedCornerShape(6.dp),
                large = RoundedCornerShape(8.dp)
            ),
            typography = Typography(),
            content = content
        )
    }
}

@Composable
internal fun AirTossSystemBars(darkTheme: Boolean) {
    val view = LocalView.current
    SideEffect {
        if (view.isInEditMode) return@SideEffect
        val activity = view.context as? Activity ?: return@SideEffect
        val window = activity.window
        window.statusBarColor = android.graphics.Color.TRANSPARENT
        window.navigationBarColor = android.graphics.Color.TRANSPARENT
        val controller = WindowCompat.getInsetsController(window, view)
        controller.isAppearanceLightStatusBars = !darkTheme
        controller.isAppearanceLightNavigationBars = !darkTheme
    }
}
