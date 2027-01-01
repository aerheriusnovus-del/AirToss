package com.airtoss.android.audio

import android.content.ComponentName
import android.content.Context
import android.content.ServiceConnection
import android.os.IBinder
import android.os.ParcelFileDescriptor
import com.airtoss.android.BuildConfig
import com.airtoss.android.shizuku.IShizukuAudioService
import com.airtoss.android.shizuku.ShizukuAudioService
import rikka.shizuku.Shizuku
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

internal class ShizukuCapture(private val context: Context) {
    private val lock = Any()
    @Volatile private var shizukuService: IShizukuAudioService? = null
    @Volatile private var shizukuConnection: ServiceConnection? = null
    private val args = Shizuku.UserServiceArgs(ComponentName(context.packageName, ShizukuAudioService::class.java.name))
        .daemon(false).processNameSuffix("audio_capture").version(BuildConfig.VERSION_CODE)

    fun open(rate: Int, channels: Int): ParcelFileDescriptor {
        val service = bind() ?: throw IllegalStateException("无法连接 Shizuku 音频服务，请检查授权")
        try {
            return service.startCapture(rate, channels)
        } catch (t: Throwable) {
            close()
            throw t
        }
    }

    fun close() {
        val svc: IShizukuAudioService?
        val conn: ServiceConnection?
        synchronized(lock) {
            svc = shizukuService
            conn = shizukuConnection
            shizukuService = null
            shizukuConnection = null
        }
        if (conn != null) {
            runCatching { Shizuku.unbindUserService(args, conn, false) }
        }
        if (svc != null) {
            runCatching { svc.stopCapture() }
            runCatching { svc.destroy() }
        }
    }

    private fun bind(): IShizukuAudioService? {
        synchronized(lock) {
            shizukuService?.let {
                if (it.asBinder().isBinderAlive) return it
            }
            shizukuConnection?.let { old ->
                runCatching { Shizuku.unbindUserService(args, old, false) }
                shizukuConnection = null
            }
        }

        val latch = CountDownLatch(1)
        val connectedOnce = AtomicBoolean(false)
        var bound: IShizukuAudioService? = null
        val conn = object : ServiceConnection {
            override fun onServiceConnected(name: ComponentName, service: IBinder) {
                if (service.isBinderAlive && connectedOnce.compareAndSet(false, true)) {
                    bound = IShizukuAudioService.Stub.asInterface(service)
                    synchronized(lock) {
                        if (shizukuConnection === this) shizukuService = bound
                    }
                }
                latch.countDown()
            }

            override fun onServiceDisconnected(name: ComponentName) {
                synchronized(lock) {
                    if (shizukuConnection === this) shizukuService = null
                }
                latch.countDown()
            }

            override fun onBindingDied(name: ComponentName) {
                synchronized(lock) {
                    if (shizukuConnection === this) shizukuService = null
                }
                latch.countDown()
            }

            override fun onNullBinding(name: ComponentName) {
                synchronized(lock) {
                    if (shizukuConnection === this) shizukuService = null
                }
                latch.countDown()
            }
        }

        synchronized(lock) {
            shizukuConnection = conn
        }
        try {
            Shizuku.bindUserService(args, conn)
        } catch (t: Throwable) {
            synchronized(lock) { if (shizukuConnection === conn) shizukuConnection = null }
            runCatching { Shizuku.unbindUserService(args, conn, false) }
            throw IllegalStateException("无法绑定 Shizuku 服务：${t.message ?: t.javaClass.simpleName}", t)
        }

        val signalled = try {
            latch.await(8, java.util.concurrent.TimeUnit.SECONDS)
        } catch (t: InterruptedException) {
            Thread.currentThread().interrupt()
            false
        }
        if (!signalled || bound == null || !bound!!.asBinder().isBinderAlive) {
            synchronized(lock) { if (shizukuConnection === conn) shizukuConnection = null }
            runCatching { Shizuku.unbindUserService(args, conn, false) }
            if (!signalled) throw IllegalStateException("连接 Shizuku 音频服务超时（8 秒）")
            throw IllegalStateException("Shizuku 音频服务连接被中断")
        }
        return bound
    }
}
