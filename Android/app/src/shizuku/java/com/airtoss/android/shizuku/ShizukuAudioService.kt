package com.airtoss.android.shizuku

import android.annotation.SuppressLint
import android.content.AttributionSource
import android.content.Context
import android.content.ContextParams
import android.content.ContextWrapper
import android.content.res.Configuration
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.Process
import android.util.Log
import androidx.annotation.Keep
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import kotlin.system.exitProcess

@Keep
class ShizukuAudioService : IShizukuAudioService.Stub {
    @Volatile private var currentCapture: AtomicBoolean? = null
    @Volatile private var worker: Thread? = null
    @Volatile private var recorder: AudioRecord? = null
    @Volatile private var writePfd: ParcelFileDescriptor? = null
    private val savedOriginalVolume = java.util.concurrent.atomic.AtomicInteger(-1)
    private val savedOriginalMute = AtomicBoolean(false)
    private val didAdjustVolume = AtomicBoolean(false)
    private val volumeRestored = AtomicBoolean(true)

    constructor() : super()

    @Keep
    constructor(context: Context) : super() {
        appContext = context
    }

    @Volatile private var appContext: Context? = null

    private class ShellAttributionContext(base: Context) : ContextWrapper(base) {
        override fun getPackageName(): String = SHELL_PACKAGE
        override fun getOpPackageName(): String = SHELL_PACKAGE
        override fun getAttributionTag(): String? = null
        override fun getAttributionSource(): AttributionSource =
            AttributionSource.Builder(Process.myUid())
                .setPid(Process.myPid())
                .setPackageName(SHELL_PACKAGE)
                .build()

        override fun getApplicationContext(): Context = this
        override fun getDeviceId(): Int = 0
        override fun createAttributionContext(attributionTag: String?): Context = this
        override fun createConfigurationContext(overrideConfiguration: Configuration): Context = this
        override fun createContext(contextParams: ContextParams): Context = this
    }

    @SuppressLint("MissingPermission")
    @Synchronized
    override fun startCapture(sampleRate: Int, channels: Int): ParcelFileDescriptor {
        require(sampleRate in 8000..192000) { "不支持的采样率 $sampleRate" }
        require(channels == 1 || channels == 2) { "仅支持单声道或立体声采集" }
        stopCapture()
        check(Process.myUid() == 2000) { "请以无线调试模式启动 Shizuku" }
        val channelMask = if (channels == 1) AudioFormat.CHANNEL_IN_MONO else AudioFormat.CHANNEL_IN_STEREO
        val encoding = AudioFormat.ENCODING_PCM_16BIT
        val minBuf = AudioRecord.getMinBufferSize(sampleRate, channelMask, encoding)
        val context = checkNotNull(appContext) { "Shizuku 未提供服务上下文" }
        val shellContext = ShellAttributionContext(context)

        val streamTargetVolume = runCatching {
            val am = shellContext.getSystemService(AudioManager::class.java)
            val savedVol = am?.getStreamVolume(AudioManager.STREAM_MUSIC) ?: -1
            val savedMute = am?.isStreamMute(AudioManager.STREAM_MUSIC) ?: false
            savedOriginalVolume.set(savedVol)
            savedOriginalMute.set(savedMute)
            didAdjustVolume.set(false)
        volumeRestored.set(false)
            if (am != null) {
                val maxVol = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC)
                val targetVol = savedVol.coerceIn(0, maxVol).coerceAtLeast(MIN_CAPTURE_STREAM_INDEX).coerceAtMost(maxVol)
                am.setStreamMute(AudioManager.STREAM_MUSIC, false)
                am.setStreamVolume(AudioManager.STREAM_MUSIC, targetVol, 0)
                am.setStreamMute(AudioManager.STREAM_MUSIC, false)
                didAdjustVolume.set(true)
            }
            "before(vol=$savedVol,mute=$savedMute) -> after(vol=${am?.getStreamVolume(AudioManager.STREAM_MUSIC)},mute=${am?.isStreamMute(AudioManager.STREAM_MUSIC)})"
        }.getOrElse { error ->
            Log.w(TAG, "STREAM_MUSIC volume normalization failed: ${error.javaClass.simpleName}", error)
            "error=${error.javaClass.simpleName}"
        }
        Log.i(TAG, "REMOTE_SUBMIX stream normalization: $streamTargetVolume")

        Log.i(
            TAG,
            "creating REMOTE_SUBMIX record · API ${Build.VERSION.SDK_INT} · uid=${Process.myUid()} " +
                "pkg=${shellContext.attributionSource.packageName} pid=${Process.myPid()} sr=$sampleRate ch=$channels " +
                "minBuf=$minBuf streamNorm=$streamTargetVolume nowVol=${runCatching { shellContext.getSystemService(AudioManager::class.java)?.getStreamVolume(AudioManager.STREAM_MUSIC) }.getOrNull()}"
        )

        val pipe = try {
            val ar = buildRecorderOnMainLooper(sampleRate, channelMask, encoding, minBuf, shellContext)
            try {
                check(ar.state == AudioRecord.STATE_INITIALIZED) { "REMOTE_SUBMIX AudioRecord 初始化失败" }
                ar.startRecording()
                check(ar.recordingState == AudioRecord.RECORDSTATE_RECORDING) { "REMOTE_SUBMIX 未进入采集状态" }
                ar to ParcelFileDescriptor.createPipe()
            } catch (error: Throwable) {
                runCatching { ar.release() }
                throw error
            }
        } catch (error: Throwable) {
            Log.e(TAG, "REMOTE_SUBMIX AudioRecord failed at stage create/start · API ${Build.VERSION.SDK_INT}", error)
            throw IllegalStateException("REMOTE_SUBMIX 音频采集初始化失败：${error.message ?: error.javaClass.simpleName}", error)
        }
        val ar = pipe.first
        val fds = pipe.second
        val readEnd = fds[0]
        val writeEnd = fds[1]

        recorder = ar
        writePfd = writeEnd
        val running = AtomicBoolean(true)
        currentCapture = running

        val chunkSize = (sampleRate / 100) * channels * 2
        val thread = Thread({
            val buf = ByteArray(chunkSize.coerceAtLeast(1920))
            var stoppedCleanly = false
            try {
                ParcelFileDescriptor.AutoCloseOutputStream(writeEnd).use { out ->
                    while (running.get() && !Thread.currentThread().isInterrupted) {
                        val read = ar.read(buf, 0, buf.size)
                        if (read > 0) {
                            out.write(buf, 0, read)
                        } else if (read < 0) {
                            Log.w(TAG, "REMOTE_SUBMIX read returned $read")
                            break
                        }
                    }
                }
                stoppedCleanly = true
            } catch (e: Exception) {
                if (running.get()) Log.w(TAG, "REMOTE_SUBMIX pipe worker ended: ${e.javaClass.simpleName}: ${e.message}")
            } finally {
                running.set(false)
                runCatching { ar.stop() }
                runCatching { ar.release() }
                if (recorder === ar) recorder = null
                if (writePfd === writeEnd) {
                    runCatching { writeEnd.close() }
                    writePfd = null
                }
                Log.i(TAG, "REMOTE_SUBMIX worker finished cleanly=$stoppedCleanly")
            }
        }, "airtoss-shizuku-submix")
        thread.isDaemon = true
        worker = thread
        thread.start()

        return readEnd
    }

    @Synchronized
    override fun stopCapture() {
        val activeThread = worker
        currentCapture?.set(false)
        currentCapture = null
        runCatching { recorder?.stop() }
        runCatching { writePfd?.close() }
        writePfd = null
        if (activeThread != null && activeThread !== Thread.currentThread()) {
            runCatching { activeThread.join(1500) }
            if (activeThread.isAlive) Log.w(TAG, "REMOTE_SUBMIX worker still alive after stop")
        }
        runCatching { recorder?.release() }
        recorder = null
        worker = null
        restoreMediaVolumeIfNeeded()
    }

    private fun restoreMediaVolumeIfNeeded() {
        if (!didAdjustVolume.get() || volumeRestored.getAndSet(true)) return
        val ctx = appContext ?: return
        val am = runCatching { ctx.getSystemService(AudioManager::class.java) }.getOrNull() ?: return
        runCatching {
            val origVol = savedOriginalVolume.get()
            if (origVol >= 0) am.setStreamVolume(AudioManager.STREAM_MUSIC, origVol, 0)
            am.setStreamMute(AudioManager.STREAM_MUSIC, savedOriginalMute.get())
            Log.i(TAG, "restored STREAM_MUSIC volume=$origVol mute=${savedOriginalMute.get()}")
        }.onFailure { e ->
            Log.w(TAG, "restore STREAM_MUSIC volume failed: ${e.javaClass.simpleName}", e)
        }
    }

    override fun isCapturing(): Boolean = currentCapture?.get() == true && worker?.isAlive == true

    override fun destroy() {
        currentCapture?.set(false)
        currentCapture = null
        runCatching { recorder?.stop() }
        runCatching { writePfd?.close() }
        runCatching { recorder?.stop() }
        recorder = null
        restoreMediaVolumeIfNeeded()
        Log.i(TAG, "Shizuku audio service destroy requested; exiting process")
        exitProcess(0)
    }

    @SuppressLint("MissingPermission")
    private fun buildRecorderOnMainLooper(
        sampleRate: Int,
        channelMask: Int,
        encoding: Int,
        minBuf: Int,
        shellContext: Context
    ): AudioRecord {
        fun build(): AudioRecord {
            val builder = AudioRecord.Builder()
            var fixedVolumeApplied = false
            try {
                val ab = AudioAttributes.Builder()
                ab.javaClass.getMethod("setInternalCapturePreset", Int::class.javaPrimitiveType)
                    .invoke(ab, MediaRecorder.AudioSource.REMOTE_SUBMIX)
                ab.javaClass.getMethod("addTag", String::class.java)
                    .invoke(ab, SUBMIX_FIXED_VOLUME)
                val attrs = ab.build() as AudioAttributes
                AudioRecord.Builder::class.java
                    .getMethod("setAudioAttributes", AudioAttributes::class.java)
                    .invoke(builder, attrs)
                fixedVolumeApplied = true
            } catch (t: Throwable) {
                Log.w(TAG, "fixedVolume attributes unavailable (${t.javaClass.simpleName}), fallback to setAudioSource")
            }
            if (!fixedVolumeApplied) {
                builder.setAudioSource(MediaRecorder.AudioSource.REMOTE_SUBMIX)
            }
            builder.setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(encoding)
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelMask)
                    .build()
            )
            if (minBuf > 0) builder.setBufferSizeInBytes(minBuf.coerceAtLeast(4096) * 2)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                builder.setContext(shellContext)
            }
            Log.i(TAG, "REMOTE_SUBMIX builder fixedVolume=$fixedVolumeApplied")
            return builder.build()
        }
        val main = Looper.getMainLooper()
        if (main == null || main.thread === Thread.currentThread()) return build()
        val result = AtomicReference<AudioRecord?>(null)
        val error = AtomicReference<Throwable?>(null)
        val cancelled = AtomicBoolean(false)
        val latch = CountDownLatch(1)
        Handler(main).post {
            try {
                if (cancelled.get()) return@post
                val created = build()
                if (cancelled.get()) {
                    runCatching { created.release() }
                } else {
                    result.set(created)
                }
            } catch (t: Throwable) {
                error.set(t)
            } finally {
                latch.countDown()
            }
        }
        val signaled = try {
            latch.await(3, TimeUnit.SECONDS)
        } catch (t: InterruptedException) {
            Thread.currentThread().interrupt()
            false
        }
        if (!signaled) {
            cancelled.set(true)
            throw IllegalStateException("在主线程创建 REMOTE_SUBMIX AudioRecord 超时")
        }
        error.get()?.let { throw it }
        return result.get() ?: throw IllegalStateException("REMOTE_SUBMIX AudioRecord 创建失败")
    }

    companion object {
        private const val TAG = "AirTossShizuku"
        private const val SHELL_PACKAGE = "com.android.shell"
        private const val SUBMIX_FIXED_VOLUME = "fixedVolume"
        private const val MIN_CAPTURE_STREAM_INDEX = 12
    }
}
