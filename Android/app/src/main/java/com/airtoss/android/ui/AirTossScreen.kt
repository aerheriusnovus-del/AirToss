package com.airtoss.android.ui

import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.spring
import androidx.compose.foundation.LocalIndication
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.graphics.graphicsLayer
import kotlin.math.abs
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Devices
import androidx.compose.material.icons.outlined.History
import androidx.compose.material.icons.outlined.PlayArrow
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.outlined.Tune
import androidx.compose.material3.Icon
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.airtoss.android.AirTossApp
import com.airtoss.android.HandoffRequest
import com.airtoss.android.model.HomePodDevice

private enum class AirTab(val label: String, val icon: ImageVector) {
    Playback("播放", Icons.Outlined.PlayArrow),
    Mixer("混音台", Icons.Outlined.Tune),
    Hub("中枢", Icons.Outlined.Devices),
    History("记录", Icons.Outlined.History),
    Settings("设置", Icons.Outlined.Settings)
}

@Composable
fun AirTossScreen(
    app: AirTossApp,
    onConnect: (HomePodDevice, Boolean) -> Unit,
    onDisconnect: () -> Unit,
    onRequestShizuku: () -> Unit,
    onRetrySystemCapture: (HomePodDevice) -> Unit,
    onTakeHandoff: (HandoffRequest) -> Unit
) {
    val palette = LocalAirColors.current
    val density = LocalDensity.current
    val state by app.streamState.collectAsState()
    val discovered by app.discovery.devices.collectAsState()
    val manuals by app.manualDevices.collectAsState()
    val devices = remember(discovered, manuals) {
        (discovered + manuals).distinctBy { it.id }
    }

    var currentName by rememberSaveable { mutableStateOf("Playback") }
    val currentTab = AirTab.entries.firstOrNull { it.name == currentName } ?: AirTab.Playback
    val slideUpPx = with(density) { 12.dp.roundToPx() }
    val imeVisible = WindowInsets.ime.getBottom(density) > 0

    Box(
        modifier = Modifier
            .fillMaxSize()
            .background(palette.canvas)
    ) {
        AnimatedContent(
            targetState = currentTab,
            modifier = Modifier.fillMaxSize(),
            transitionSpec = {
                (fadeIn(animationSpec = tween(240)) + slideInVertically(
                    animationSpec = tween(260, easing = FastOutSlowInEasing)
                ) { slideUpPx }) togetherWith fadeOut(animationSpec = tween(140))
            },
            label = "tabContent"
        ) { tab ->
            Box(modifier = Modifier.fillMaxSize()) {
                when (tab) {
                    AirTab.Playback -> PlaybackTab(
                        app,
                        devices,
                        state,
                        onConnect,
                        onDisconnect,
                        onRequestShizuku,
                        onRetrySystemCapture
                    )
                    AirTab.Mixer -> MixerTab(app, state, { currentName = AirTab.Playback.name })
                    AirTab.Hub -> HubTab(
                        app,
                        devices,
                        { dev -> onConnect(dev, false) },
                        onDisconnect,
                        onTakeHandoff,
                        { currentName = AirTab.Playback.name }
                    )
                    AirTab.History -> HistoryTab(app, state, { currentName = AirTab.Playback.name })
                    AirTab.Settings -> SettingsTab(app, state, onRequestShizuku, { currentName = AirTab.Playback.name })
                }
            }
        }

        Box(
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                .height(96.dp)
                .background(
                    Brush.verticalGradient(
                        colorStops = arrayOf(
                            0.0f to Color.Transparent,
                            0.55f to palette.canvas.copy(alpha = 0.25f),
                            1.0f to palette.canvas.copy(alpha = 0.72f)
                        )
                    )
                )
        )

        Box(
            modifier = Modifier
                .align(Alignment.BottomCenter)
                .fillMaxWidth()
                .navigationBarsPadding()
                .padding(bottom = 12.dp),
            contentAlignment = Alignment.Center
        ) {
            AnimatedVisibility(
                visible = !imeVisible,
                enter = slideInVertically(animationSpec = tween(200)) { it / 2 } + fadeIn(animationSpec = tween(200)),
                exit = slideOutVertically(animationSpec = tween(180)) { it / 2 } + fadeOut(animationSpec = tween(160))
            ) {
                Surface(
                    modifier = Modifier
                        .widthIn(max = 368.dp)
                        .fillMaxWidth(0.78f),
                    shape = RoundedCornerShape(26.dp),
                    color = palette.navSurface,
                    border = BorderStroke(
                        width = 1.dp,
                        color = if (palette.dark) Color(0x16FFFFFF) else Color(0x0F000000)
                    ),
                    shadowElevation = 3.dp,
                    tonalElevation = 0.dp
                ) {
                    BoxWithConstraints(
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(56.dp)
                            .padding(horizontal = 6.dp, vertical = 5.dp)
                    ) {
                        val tabWidth = maxWidth / 5
                        val positionAnim = remember { Animatable(initialValue = currentTab.ordinal.toFloat()) }
                        LaunchedEffect(currentTab.ordinal) {
                            positionAnim.animateTo(
                                targetValue = currentTab.ordinal.toFloat(),
                                animationSpec = spring(dampingRatio = 0.84f, stiffness = 380f)
                            )
                        }
                        val capsuleWidth = tabWidth + 6.dp
                        val centerX = tabWidth * (positionAnim.value + 0.5f)
                        val velocityStretch = 1f + (abs(positionAnim.velocity) * 0.045f).coerceIn(0f, 0.14f)
                        val selectedBg = if (palette.dark) {
                            palette.accent.copy(alpha = 0.30f)
                        } else {
                            palette.accent.copy(alpha = 0.14f)
                        }

                        Box(
                            modifier = Modifier
                                .offset(x = centerX - capsuleWidth / 2, y = 0.dp)
                                .width(capsuleWidth)
                                .height(46.dp)
                                .graphicsLayer { scaleX = velocityStretch }
                                .clip(RoundedCornerShape(20.dp))
                                .background(selectedBg)
                        )

                        Row(
                            modifier = Modifier
                                .fillMaxSize()
                                .selectableGroup(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            AirTab.entries.forEach { tab ->
                                val selected = tab == currentTab
                                val interactionSource = remember { MutableInteractionSource() }
                                val pressed by interactionSource.collectIsPressedAsState()
                                val pressScale by animateFloatAsState(
                                    targetValue = if (pressed) 0.95f else 1f,
                                    animationSpec = spring(dampingRatio = 0.75f, stiffness = 520f),
                                    label = "navPressScale"
                                )
                                val selectProgress by animateFloatAsState(
                                    targetValue = if (selected) 1f else 0f,
                                    animationSpec = spring(dampingRatio = 0.78f, stiffness = 420f),
                                    label = "navSelectProgress"
                                )
                                val tint by animateColorAsState(
                                    targetValue = if (selected) palette.accentText else palette.textPrimary.copy(alpha = 0.72f),
                                    animationSpec = spring(stiffness = 360f),
                                    label = "navTabTint"
                                )
                                Column(
                                    modifier = Modifier
                                        .weight(1f)
                                        .height(46.dp)
                                        .clip(RoundedCornerShape(20.dp))
                                        .graphicsLayer {
                                            scaleX = pressScale
                                            scaleY = pressScale
                                        }
                                        .selectable(
                                            selected = selected,
                                            interactionSource = interactionSource,
                                            indication = LocalIndication.current,
                                            role = Role.Tab,
                                            onClick = { currentName = tab.name }
                                        )
                                        .semantics(mergeDescendants = true) {
                                            contentDescription = tab.label
                                        },
                                    horizontalAlignment = Alignment.CenterHorizontally,
                                    verticalArrangement = Arrangement.Center
                                ) {
                                    Icon(
                                        imageVector = tab.icon,
                                        contentDescription = null,
                                        modifier = Modifier
                                            .size(20.dp)
                                            .graphicsLayer {
                                                val iconScale = 0.88f + 0.12f * selectProgress
                                                scaleX = iconScale
                                                scaleY = iconScale
                                            },
                                        tint = tint
                                    )
                                    Spacer(Modifier.height(2.dp))
                                    Text(
                                        text = tab.label,
                                        fontSize = 11.sp,
                                        lineHeight = 13.sp,
                                        fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Medium,
                                        color = tint,
                                        maxLines = 1,
                                        softWrap = false,
                                        textAlign = TextAlign.Center,
                                        modifier = Modifier.graphicsLayer {
                                            translationY = (1f - selectProgress) * 2.dp.toPx()
                                        }
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }

    }
}
