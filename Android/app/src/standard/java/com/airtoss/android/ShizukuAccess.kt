package com.airtoss.android

internal class ShizukuAccess(private val update: (Boolean, Boolean) -> Unit) {
    fun attach() = refresh()
    fun refresh() = update(false, false)
    fun detach() = Unit
    fun request() = Unit
}
