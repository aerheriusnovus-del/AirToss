package com.airtoss.android.engine

interface EngineCallback {
    fun onEvent(json: String)
}

interface PairCallback {
    fun onEvent(json: String)
}

object NativeEngine {
    init {
        System.loadLibrary("airtoss_engine")
    }

    external fun nativeVersion(): String
    external fun nativeStartSession(configJson: String, callback: EngineCallback): Long
    external fun nativePushPcm16(handle: Long, data: ByteArray, length: Int, sampleRate: Int, channels: Int)
    external fun nativeSetVolume(handle: Long, sequence: Long, percent: Int)
    external fun nativeSetGain(handle: Long, gain: Float)
    external fun nativeSetEq(handle: Long, gains11: FloatArray)
    external fun nativeStopSession(handle: Long)
    external fun nativeProbeInfo(host: String, port: Int): String
    external fun nativePairStart(host: String, port: Int, callback: PairCallback): Long
    external fun nativePairSubmitPin(pairHandle: Long, pin: String)
    external fun nativePairCancel(pairHandle: Long)
}
