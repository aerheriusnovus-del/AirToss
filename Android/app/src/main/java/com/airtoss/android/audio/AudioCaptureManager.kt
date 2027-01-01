package com.airtoss.android.audio

import android.annotation.SuppressLint
import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Build
import android.os.ParcelFileDescriptor
import java.util.concurrent.atomic.AtomicBoolean

class AudioCaptureManager(private val context: Context) {
    private var currentCapture: AtomicBoolean? = null
    @Volatile private var readerThread: Thread? = null
    @Volatile private var shizukuPfd: ParcelFileDescriptor? = null
    private val shizuku = ShizukuCapture(context)
    @Volatile private var playbackRecord: AudioRecord? = null

    fun isCaptureThreadAlive(): Boolean = readerThread?.isAlive == true

    fun startShizukuCapture(
        sampleRate: Int,
        channels: Int,
        onPcm: (ByteArray, Int) -> Unit,
        onError: (String) -> Unit
    ) {
        stop()
        require(channels == 1 || channels == 2) { "不支持的声道数 $channels" }
        val readPfd = runCatching { shizuku.open(sampleRate, channels) }
            .getOrElse { throw it }
        shizukuPfd = readPfd
        val active = AtomicBoolean(true)
        currentCapture = active
        val frameBytes = channels * 2
        val chunkBytes = ((sampleRate / 100) * frameBytes).coerceAtLeast(1920)

        try {
            val t = Thread({
                val buf = ByteArray(chunkBytes)
                val aligner = PcmFrameAligner(frameBytes)
            try {
                ParcelFileDescriptor.AutoCloseInputStream(readPfd).use { input ->
                    while (active.get()) {
                        val n = input.read(buf)
                        if (n > 0) {
                            val out = aligner.feed(buf, n)
                            if (out.isNotEmpty()) onPcm(out, out.size)
                        } else if (n < 0) {
                            if (active.get()) onError("Shizuku 音频流已结束，请检查 Shizuku 服务状态，或改用系统捕获。")
                            break
                        }
                    }
                }
            } catch (e: Exception) {
                    if (active.get()) {
                        onError("Shizuku 音频捕获中断（${e.javaClass.simpleName}: ${e.message ?: "未知原因"}），可改用系统捕获。")
                    }
                } finally {
                    active.set(false)
                }
            }, "airtoss-shizuku-reader")
            t.isDaemon = true
            readerThread = t
            t.start()
        } catch (e: Throwable) {
            active.set(false)
            runCatching { readPfd.close() }
            if (shizukuPfd === readPfd) shizukuPfd = null
            runCatching { shizuku.close() }
            throw e
        }
    }

    @SuppressLint("MissingPermission")
    fun startMediaProjectionCapture(
        projection: MediaProjection,
        sampleRate: Int,
        channels: Int,
        onPcm: (ByteArray, Int) -> Unit,
        onError: (String) -> Unit
    ) {
        stop()
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            throw IllegalStateException("音频播放捕获需要 Android 10 或更高版本。")
        }
        val config = try {
            AudioPlaybackCaptureConfiguration.Builder(projection)
                .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                .addMatchingUsage(AudioAttributes.USAGE_GAME)
                .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                .build()
        } catch (e: Exception) {
            throw IllegalStateException("音频回放捕获配置创建失败：${e.javaClass.simpleName}: ${e.message ?: "未知原因"}", e)
        }
        val channelMask = if (channels == 1) AudioFormat.CHANNEL_IN_MONO else AudioFormat.CHANNEL_IN_STEREO
        val format = AudioFormat.Builder()
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setSampleRate(sampleRate)
            .setChannelMask(channelMask)
            .build()
        val minBuf = AudioRecord.getMinBufferSize(sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT)
            .coerceAtLeast(4096)

        val record = try {
            AudioRecord.Builder()
                .setAudioPlaybackCaptureConfig(config)
                .setAudioFormat(format)
                .setBufferSizeInBytes(minBuf * 2)
                .build()
        } catch (e: Exception) {
            throw IllegalStateException("AudioRecord 创建失败：${e.javaClass.simpleName}: ${e.message ?: "未知原因"}", e)
        }
        try {
            check(record.state == AudioRecord.STATE_INITIALIZED) { "AudioRecord 未初始化（state=${record.state}）" }
            record.startRecording()
            check(record.recordingState == AudioRecord.RECORDSTATE_RECORDING) { "系统音频未进入采集状态（recordingState=${record.recordingState}）" }
        } catch (error: Exception) {
            runCatching { record.release() }
            throw error
        }

        playbackRecord = record
        val active = AtomicBoolean(true)
        currentCapture = active
        val frameBytes = channels * 2
        val chunkBytes = ((sampleRate / 100) * frameBytes).coerceAtLeast(1920)

        val t = Thread({
            val buf = ByteArray(chunkBytes)
            val aligner = PcmFrameAligner(frameBytes)
            try {
                while (active.get()) {
                    val n = record.read(buf, 0, buf.size)
                    if (n > 0) {
                        val out = aligner.feed(buf, n)
                        if (out.isNotEmpty()) onPcm(out, out.size)
                    } else if (n < 0) {
                        if (active.get()) {
                            onError("系统音频读取中断（错误码 $n）。请重新授权并在系统弹窗选择「共享整个屏幕」，同时关闭其他录屏或投屏应用。")
                        }
                        break
                    }
                }
            } catch (e: Exception) {
                if (active.get()) {
                    onError("系统音频捕获异常（${e.javaClass.simpleName}: ${e.message ?: "未知原因"}）。请重新连接授权，并关闭其他录屏或投屏应用。")
                }
            } finally {
                active.set(false)
                runCatching { record.stop() }
                runCatching { record.release() }
                if (playbackRecord === record) playbackRecord = null
            }
        }, "airtoss-playback-capture")
        t.isDaemon = true
        readerThread = t
        t.start()
    }

    fun stop() {
        currentCapture?.set(false)
        currentCapture = null
        val t = readerThread
        readerThread = null
        runCatching { playbackRecord?.stop() }
        playbackRecord = null
        runCatching { shizukuPfd?.close() }
        shizukuPfd = null
        runCatching { shizuku.close() }
        if (t != null && t !== Thread.currentThread()) {
            runCatching { t.join(1500) }
        }
    }
}
