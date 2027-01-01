package com.airtoss.android

import android.content.pm.PackageManager
import rikka.shizuku.Shizuku

internal class ShizukuAccess(private val update: (Boolean, Boolean) -> Unit) {
    private val permission = Shizuku.OnRequestPermissionResultListener { _, _ -> refresh() }
    private val received = Shizuku.OnBinderReceivedListener { refresh() }
    private val dead = Shizuku.OnBinderDeadListener { update(false, false) }

    fun refresh() {
        val available = Shizuku.pingBinder()
        val granted = available && runCatching {
            Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED
        }.getOrDefault(false)
        update(available, granted)
    }

    fun attach() {
        Shizuku.addRequestPermissionResultListener(permission)
        Shizuku.addBinderReceivedListenerSticky(received)
        Shizuku.addBinderDeadListener(dead)
        refresh()
    }

    fun detach() {
        Shizuku.removeRequestPermissionResultListener(permission)
        Shizuku.removeBinderReceivedListener(received)
        Shizuku.removeBinderDeadListener(dead)
    }

    fun request() {
        check(Shizuku.pingBinder()) { "请先在 Shizuku 中启动无线调试" }
        if (Shizuku.checkSelfPermission() != PackageManager.PERMISSION_GRANTED) Shizuku.requestPermission(1001)
    }
}
