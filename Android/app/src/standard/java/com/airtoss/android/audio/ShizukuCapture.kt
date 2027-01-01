package com.airtoss.android.audio

import android.content.Context
import android.os.ParcelFileDescriptor

@Suppress("UNUSED_PARAMETER")
internal class ShizukuCapture(context: Context) {
    fun open(rate: Int, channels: Int): ParcelFileDescriptor = error("标准版使用系统音频捕获")
    fun close() = Unit
}
