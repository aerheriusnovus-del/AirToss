package com.airtoss.android.ui

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.LocalIndication
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.sizeIn
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.wrapContentHeight
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.CheckCircle
import androidx.compose.material.icons.outlined.Close
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material.icons.outlined.Warning
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.LocalMinimumInteractiveComponentSize
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.minimumInteractiveComponentSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties

enum class NoticeKind { Info, Success, Warning, Error }

@Composable
fun WinCard(
    modifier: Modifier = Modifier,
    content: @Composable ColumnScope.() -> Unit
) {
    val colors = LocalAirColors.current
    Surface(
        modifier = modifier,
        shape = RoundedCornerShape(6.dp),
        color = colors.card,
        border = BorderStroke(1.dp, colors.border),
        shadowElevation = 0.dp,
        tonalElevation = 0.dp
    ) {
        Column(content = content)
    }
}

@Composable
fun WinSectionHeader(
    title: String,
    modifier: Modifier = Modifier,
    trailing: @Composable RowScope.() -> Unit = {}
) {
    val colors = LocalAirColors.current
    Row(
        modifier = modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            text = title,
            style = AirTossType.cardTitle,
            color = colors.textPrimary
        )
        Spacer(Modifier.weight(1f))
        Row(
            verticalAlignment = Alignment.CenterVertically,
            content = trailing
        )
    }
}

@Composable
fun WinDivider(modifier: Modifier = Modifier) {
    val colors = LocalAirColors.current
    HorizontalDivider(
        modifier = modifier,
        thickness = 1.dp,
        color = colors.divider
    )
}

@Composable
fun WinInfoBar(
    text: String,
    kind: NoticeKind = NoticeKind.Info,
    actionText: String? = null,
    onAction: (() -> Unit)? = null,
    onDismiss: (() -> Unit)? = null
) {
    val colors = LocalAirColors.current
    val kindColor = when (kind) {
        NoticeKind.Info -> colors.accentText
        NoticeKind.Success -> colors.success
        NoticeKind.Warning -> colors.warning
        NoticeKind.Error -> colors.danger
    }
    val kindIcon = when (kind) {
        NoticeKind.Info -> Icons.Outlined.Info
        NoticeKind.Success -> Icons.Outlined.CheckCircle
        NoticeKind.Warning -> Icons.Outlined.Warning
        NoticeKind.Error -> Icons.Outlined.ErrorOutline
    }
    Surface(
        modifier = Modifier.fillMaxWidth(),
        shape = RoundedCornerShape(6.dp),
        color = colors.cardSubtle,
        border = BorderStroke(1.dp, colors.border),
        shadowElevation = 0.dp,
        tonalElevation = 0.dp
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(start = 12.dp, end = if (onDismiss != null || actionText != null) 6.dp else 12.dp, top = 8.dp, bottom = 8.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Icon(
                imageVector = kindIcon,
                contentDescription = null,
                modifier = Modifier.size(17.dp),
                tint = kindColor
            )
            Spacer(Modifier.width(8.dp))
            Text(
                text = text,
                style = AirTossType.body,
                color = colors.textPrimary,
                modifier = Modifier.weight(1f)
            )
            if (actionText != null && onAction != null) {
                TextButton(
                    onClick = onAction,
                    contentPadding = androidx.compose.foundation.layout.PaddingValues(horizontal = 10.dp, vertical = 4.dp)
                ) {
                    Text(
                        text = actionText,
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                        color = colors.accentText
                    )
                }
            }
            if (onDismiss != null) {
                WinIconButton(
                    icon = Icons.Outlined.Close,
                    label = "关闭提示",
                    onClick = onDismiss,
                    modifier = Modifier.sizeIn(minWidth = 32.dp, minHeight = 32.dp)
                )
            }
        }
    }
}

@Composable
fun WinButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    primary: Boolean = false,
    danger: Boolean = false,
    enabled: Boolean = true,
    loading: Boolean = false
) {
    val colors = LocalAirColors.current
    val effectiveEnabled = enabled && !loading
    val bgColor = when {
        primary && danger -> if (effectiveEnabled) colors.danger else colors.danger.copy(alpha = 0.45f)
        primary -> if (effectiveEnabled) colors.accent else colors.accent.copy(alpha = 0.45f)
        else -> colors.card.copy(alpha = if (effectiveEnabled) 1f else 0.6f)
    }
    val contentColor = when {
        primary && danger -> Color.White
        primary -> colors.onAccent
        danger -> if (effectiveEnabled) colors.danger else colors.danger.copy(alpha = 0.45f)
        else -> if (effectiveEnabled) colors.textPrimary else colors.textSecondary.copy(alpha = 0.55f)
    }
    val borderColor = when {
        primary -> Color.Transparent
        danger -> colors.danger.copy(alpha = if (effectiveEnabled) 0.35f else 0.18f)
        else -> colors.border
    }
    val interactionSource = remember { MutableInteractionSource() }
    val pressed by interactionSource.collectIsPressedAsState()
    val scale by animateFloatAsState(
        targetValue = if (pressed && effectiveEnabled) 0.98f else 1f,
        animationSpec = tween(120),
        label = "winButtonScale"
    )

    CompositionLocalProvider(LocalMinimumInteractiveComponentSize provides Dp.Unspecified) {
        Surface(
            onClick = onClick,
            enabled = effectiveEnabled,
            modifier = modifier
                .heightIn(min = 40.dp)
                .graphicsLayer {
                    scaleX = scale
                    scaleY = scale
                },
            shape = RoundedCornerShape(4.dp),
            color = bgColor,
            contentColor = contentColor,
            border = if (primary) null else BorderStroke(1.dp, borderColor),
            shadowElevation = 0.dp,
            tonalElevation = 0.dp,
            interactionSource = interactionSource
        ) {
            Row(
                modifier = Modifier
                    .height(40.dp)
                    .padding(horizontal = 14.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.Center
            ) {
                if (loading) {
                    CircularProgressIndicator(
                        modifier = Modifier.size(16.dp),
                        color = contentColor,
                        strokeWidth = 2.dp
                    )
                    Spacer(Modifier.width(8.dp))
                }
                Text(
                    text = text,
                    style = AirTossType.button,
                    color = contentColor,
                    maxLines = 1
                )
            }
        }
    }
}

@Composable
fun WinIconButton(
    icon: ImageVector,
    label: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true
) {
    val colors = LocalAirColors.current
    val interactionSource = remember { MutableInteractionSource() }
    val indication = LocalIndication.current
    Box(
        modifier = modifier
            .sizeIn(minWidth = 40.dp, minHeight = 40.dp)
            .minimumInteractiveComponentSize()
            .clip(RoundedCornerShape(4.dp))
            .clickable(
                interactionSource = interactionSource,
                indication = indication,
                enabled = enabled,
                onClick = onClick,
                role = Role.Button
            )
            .semantics { contentDescription = label },
        contentAlignment = Alignment.Center
    ) {
        Icon(
            imageVector = icon,
            contentDescription = null,
            modifier = Modifier.size(18.dp),
            tint = if (enabled) colors.textSecondary else colors.textSecondary.copy(alpha = 0.45f)
        )
    }
}

@Composable
fun WinSwitch(
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true
) {
    val colors = LocalAirColors.current
    Switch(
        checked = checked,
        onCheckedChange = onCheckedChange,
        enabled = enabled,
        modifier = modifier.graphicsLayer {
            scaleX = 0.9f
            scaleY = 0.9f
        },
        colors = SwitchDefaults.colors(
            checkedTrackColor = colors.accent,
            checkedThumbColor = colors.onAccent,
            checkedBorderColor = Color.Transparent,
            uncheckedTrackColor = colors.track,
            uncheckedThumbColor = colors.textSecondary,
            uncheckedBorderColor = colors.border,
            disabledCheckedTrackColor = colors.accent.copy(alpha = 0.45f),
            disabledCheckedThumbColor = colors.onAccent.copy(alpha = 0.7f),
            disabledUncheckedTrackColor = colors.track.copy(alpha = 0.5f),
            disabledUncheckedThumbColor = colors.textSecondary.copy(alpha = 0.4f),
            disabledUncheckedBorderColor = colors.border
        )
    )
}

@Composable
fun WinSegmented(
    options: List<String>,
    selectedIndex: Int,
    onSelect: (Int) -> Unit,
    modifier: Modifier = Modifier
) {
    val colors = LocalAirColors.current
    Row(
        modifier = modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(6.dp))
            .background(colors.track)
            .padding(3.dp)
            .selectableGroup(),
        verticalAlignment = Alignment.CenterVertically
    ) {
        options.forEachIndexed { index, option ->
            if (index > 0) Spacer(Modifier.width(2.dp))
            val selected = index == selectedIndex
            val targetBg = if (selected) {
                if (colors.dark) Color(0xFF404040) else colors.card
            } else {
                Color.Transparent
            }
            val bg by animateColorAsState(
                targetValue = targetBg,
                animationSpec = tween(160),
                label = "segmentBg$index"
            )
            Box(
                modifier = Modifier
                    .weight(1f)
                    .height(34.dp)
                    .clip(RoundedCornerShape(4.dp))
                    .background(bg)
                    .then(
                        if (selected) Modifier.border(1.dp, colors.border, RoundedCornerShape(4.dp))
                        else Modifier
                    )
                    .selectable(
                        selected = selected,
                        onClick = { onSelect(index) },
                        role = Role.Tab
                    ),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = option,
                    fontSize = 12.sp,
                    lineHeight = 16.sp,
                    fontWeight = if (selected) FontWeight.Medium else FontWeight.Normal,
                    color = if (selected) colors.textPrimary else colors.textSecondary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    textAlign = TextAlign.Center,
                    modifier = Modifier.padding(horizontal = 4.dp)
                )
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun WinSlider(
    value: Float,
    onValueChange: (Float) -> Unit,
    valueRange: ClosedFloatingPointRange<Float>,
    onValueChangeFinished: (() -> Unit)? = null,
    enabled: Boolean = true,
    modifier: Modifier = Modifier
) {
    val colors = LocalAirColors.current
    Slider(
        value = value,
        onValueChange = onValueChange,
        valueRange = valueRange,
        onValueChangeFinished = onValueChangeFinished,
        enabled = enabled,
        modifier = modifier,
        thumb = {
            Box(
                modifier = Modifier
                    .size(16.dp)
                    .border(
                        width = if (enabled) 2.dp else 1.dp,
                        color = if (enabled) colors.accent else colors.textSecondary.copy(alpha = 0.4f),
                        shape = CircleShape
                    )
                    .background(colors.card, CircleShape),
                contentAlignment = Alignment.Center
            ) {
                Box(
                    modifier = Modifier
                        .size(6.dp)
                        .background(
                            if (enabled) colors.accent else colors.textSecondary.copy(alpha = 0.4f),
                            CircleShape
                        )
                )
            }
        },
        colors = SliderDefaults.colors(
            thumbColor = colors.accent,
            activeTrackColor = colors.accent,
            inactiveTrackColor = colors.track,
            disabledThumbColor = colors.textSecondary.copy(alpha = 0.4f),
            disabledActiveTrackColor = colors.accent.copy(alpha = 0.4f),
            disabledInactiveTrackColor = colors.track,
            activeTickColor = Color.Transparent,
            inactiveTickColor = Color.Transparent
        )
    )
}

@Composable
fun WinTextField(
    value: String,
    onValueChange: (String) -> Unit,
    modifier: Modifier = Modifier,
    label: String? = null,
    placeholder: String = "",
    supportingText: String? = null,
    isError: Boolean = false,
    keyboardType: KeyboardType = KeyboardType.Text,
    enabled: Boolean = true
) {
    val colors = LocalAirColors.current
    OutlinedTextField(
        value = value,
        onValueChange = onValueChange,
        modifier = modifier.fillMaxWidth(),
        enabled = enabled,
        singleLine = true,
        textStyle = AirTossType.body.copy(fontSize = 14.sp, color = colors.textPrimary),
        label = label?.let { text -> { Text(text) } },
        placeholder = if (placeholder.isNotEmpty()) {
            { Text(placeholder, fontSize = 13.sp, color = colors.textSecondary.copy(alpha = 0.75f)) }
        } else {
            null
        },
        supportingText = supportingText?.let { text ->
            {
                Text(
                    text = text,
                    fontSize = 11.sp,
                    lineHeight = 15.sp,
                    color = if (isError) colors.danger else colors.textSecondary
                )
            }
        },
        isError = isError,
        keyboardOptions = KeyboardOptions(keyboardType = keyboardType),
        shape = RoundedCornerShape(4.dp),
        colors = OutlinedTextFieldDefaults.colors(
            focusedBorderColor = colors.accent,
            unfocusedBorderColor = colors.border,
            focusedLabelColor = colors.accentText,
            unfocusedLabelColor = colors.textSecondary,
            cursorColor = colors.accent,
            focusedContainerColor = colors.card,
            unfocusedContainerColor = colors.card,
            disabledContainerColor = colors.cardSubtle,
            errorBorderColor = colors.danger,
            errorLabelColor = colors.danger,
            errorCursorColor = colors.danger
        )
    )
}

@Composable
fun WinDialog(
    onDismiss: () -> Unit,
    title: String,
    subtitle: String? = null,
    confirmText: String? = null,
    onConfirm: (() -> Unit)? = null,
    dismissText: String = "取消",
    confirmEnabled: Boolean = true,
    dismissible: Boolean = true,
    content: @Composable ColumnScope.() -> Unit = {}
) {
    val colors = LocalAirColors.current
    Dialog(
        onDismissRequest = { if (dismissible) onDismiss() },
        properties = DialogProperties(
            dismissOnBackPress = dismissible,
            dismissOnClickOutside = dismissible,
            usePlatformDefaultWidth = false
        )
    ) {
        Box(
            modifier = Modifier
                .fillMaxSize()
                .imePadding(),
            contentAlignment = Alignment.Center
        ) {
            Surface(
                modifier = Modifier
                    .widthIn(max = 400.dp)
                    .fillMaxWidth(0.9f)
                    .wrapContentHeight(),
                shape = RoundedCornerShape(8.dp),
                color = colors.card,
                border = BorderStroke(1.dp, colors.border),
                shadowElevation = 6.dp,
                tonalElevation = 0.dp
            ) {
                Column(
                    modifier = Modifier
                        .padding(20.dp)
                        .verticalScroll(rememberScrollState())
                ) {
                    Text(
                        text = title,
                        fontSize = 17.sp,
                        lineHeight = 24.sp,
                        fontWeight = FontWeight.SemiBold,
                        color = colors.textPrimary
                    )
                    if (subtitle != null) {
                        Spacer(Modifier.height(6.dp))
                        Text(
                            text = subtitle,
                            style = AirTossType.caption,
                            color = colors.textSecondary
                        )
                    }
                    Spacer(Modifier.height(12.dp))
                    content()
                    Spacer(Modifier.height(16.dp))
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.End,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        if (dismissText.isNotEmpty()) {
                            TextButton(
                                onClick = { if (dismissible) onDismiss() },
                                enabled = dismissible
                            ) {
                                Text(
                                    text = dismissText,
                                    fontSize = 13.sp,
                                    color = if (dismissible) colors.accentText else colors.textSecondary
                                )
                            }
                            if (confirmText != null) Spacer(Modifier.width(8.dp))
                        }
                        if (confirmText != null) {
                            WinButton(
                                text = confirmText,
                                onClick = { onConfirm?.invoke() },
                                primary = true,
                                enabled = confirmEnabled && onConfirm != null
                            )
                        }
                    }
                }
            }
        }
    }
}

@Composable
fun WinPageHeader(
    title: String,
    breadcrumb: Boolean,
    onBreadcrumbClick: (() -> Unit)? = null,
    modifier: Modifier = Modifier,
    trailing: @Composable RowScope.() -> Unit = {}
) {
    val colors = LocalAirColors.current
    Row(
        modifier = modifier
            .fillMaxWidth()
            .padding(top = 8.dp, bottom = 12.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        if (breadcrumb) {
            Box(
                modifier = Modifier
                    .height(32.dp)
                    .clip(RoundedCornerShape(4.dp))
                    .clickable(enabled = onBreadcrumbClick != null) { onBreadcrumbClick?.invoke() }
                    .padding(horizontal = 4.dp),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = "AirToss",
                    fontSize = 14.sp,
                    color = colors.accentText
                )
            }
            Text(
                text = " › ",
                fontSize = 15.sp,
                color = colors.textSecondary
            )
        }
        Text(
            text = title,
            style = AirTossType.pageTitle,
            color = colors.textPrimary,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.widthIn(max = 220.dp)
        )
        Spacer(Modifier.weight(1f))
        Row(
            verticalAlignment = Alignment.CenterVertically,
            content = trailing
        )
    }
}

@Composable
fun AirStatusDot(color: Color, modifier: Modifier = Modifier) {
    Box(
        modifier = modifier
            .size(7.dp)
            .background(color, CircleShape)
    )
}
