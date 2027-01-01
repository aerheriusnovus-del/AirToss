package com.airtoss.android.discovery

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import com.airtoss.android.model.HomePodDevice
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import java.net.Inet4Address
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors

class HomePodDiscovery(context: Context) {
    private val nsd = context.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private var multicastLock: WifiManager.MulticastLock? = null
    private val records = ConcurrentHashMap<String, RawServiceRecord>()
    private val resolveExecutor = Executors.newSingleThreadExecutor()
    private val listeners = mutableListOf<NsdManager.DiscoveryListener>()
    private var started = false

    private val _devices = MutableStateFlow<List<HomePodDevice>>(emptyList())
    val devices: StateFlow<List<HomePodDevice>> = _devices

    fun start() {
        if (started) return
        started = true
        try {
            multicastLock = wifi.createMulticastLock("airtoss-mdns").apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (_: Exception) {
        }
        startBrowse("_airplay._tcp.")
    }

    fun stop() {
        if (!started) return
        started = false
        for (l in listeners) {
            try {
                nsd.stopServiceDiscovery(l)
            } catch (_: Exception) {
            }
        }
        listeners.clear()
        try {
            multicastLock?.takeIf { it.isHeld }?.release()
        } catch (_: Exception) {
        }
        multicastLock = null
    }

    fun refresh() {
        stop()
        records.clear()
        _devices.value = emptyList()
        start()
    }

    private fun startBrowse(serviceType: String) {
        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(regType: String) {}
            override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                resolveExecutor.execute { resolveService(serviceInfo) }
            }
            override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                records.remove(serviceInfo.serviceName)
                publish()
            }
            override fun onDiscoveryStopped(serviceType: String) {}
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {}
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
        }
        listeners.add(listener)
        try {
            nsd.discoverServices(serviceType, NsdManager.PROTOCOL_DNS_SD, listener)
        } catch (_: Exception) {
        }
    }

    @Suppress("DEPRECATION")
    private fun resolveService(serviceInfo: NsdServiceInfo) {
        try {
            nsd.resolveService(
                serviceInfo,
                object : NsdManager.ResolveListener {
                    override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) {}
                    override fun onServiceResolved(info: NsdServiceInfo) {
                        val addr = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                            info.hostAddresses.firstOrNull { it is Inet4Address }?.hostAddress
                        } else {
                            (info.host as? Inet4Address)?.hostAddress
                        } ?: return
                        val txt = info.attributes.mapValues { (_, v) ->
                            v?.let { String(it, Charsets.UTF_8) } ?: ""
                        }
                        records[info.serviceName] = RawServiceRecord(
                            instanceName = info.serviceName,
                            host = addr,
                            port = if (info.port > 0) info.port else 7000,
                            txt = txt
                        )
                        publish()
                    }
                }
            )
        } catch (_: Exception) {
        }
    }

    private fun publish() {
        _devices.value = HomePodTxtParser.buildDevices(records.values)
    }
}
