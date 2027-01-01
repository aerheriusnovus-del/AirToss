package com.airtoss.android.security

import com.airtoss.android.model.LanPairedClient
import com.airtoss.android.model.LanSavedPeer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Base64
import java.util.Collections
import java.util.concurrent.CountDownLatch

class CredentialStoreLogicTest {
    private fun fakeEncrypt(plain: String): String =
        Base64.getEncoder().encodeToString(plain.toByteArray(Charsets.UTF_8))

    private fun fakeDecrypt(payload: String): String? {
        if (payload.isEmpty() || payload.startsWith("bad")) return null
        return try {
            String(Base64.getDecoder().decode(payload), Charsets.UTF_8)
        } catch (_: Exception) {
            null
        }
    }

    @Test
    fun legacyPlaintextPinMigratesAndKeepsExactPin() {
        val plan = EncryptedStringCodec.planRead("082345", ::fakeDecrypt)
        assertEquals(EncryptedStringCodec.ReadPlan.MigratePlaintext("082345"), plan)
        val encoded = EncryptedStringCodec.encode("082345", ::fakeEncrypt)
        assertTrue(encoded.startsWith(EncryptedStringCodec.PREFIX))
        assertFalse(encoded.contains("082345"))
        val after: String = fakeDecrypt(encoded.removePrefix(EncryptedStringCodec.PREFIX))!!
        assertEquals("082345", after)
        assertEquals(EncryptedStringCodec.ReadPlan.Decrypted("082345"), EncryptedStringCodec.planRead(encoded, ::fakeDecrypt))
    }

    @Test
    fun freshEncryptedValueGeneratesOnceAndThenReturnsDecrypted() {
        assertEquals(EncryptedStringCodec.ReadPlan.CreateNew, EncryptedStringCodec.planRead(null, ::fakeDecrypt))
        val stored = EncryptedStringCodec.encode("778899", ::fakeEncrypt)
        assertEquals(EncryptedStringCodec.ReadPlan.Decrypted("778899"), EncryptedStringCodec.planRead(stored, ::fakeDecrypt))
    }

    @Test
    fun unreadableEncryptedValueIsNotMisreadAsPlaintext() {
        val corrupted = EncryptedStringCodec.planRead("bad-not-encrypted", ::fakeDecrypt)
        assertEquals(EncryptedStringCodec.ReadPlan.MigratePlaintext("bad-not-encrypted"), corrupted)
        val brokenEncrypted = EncryptedStringCodec.planRead("enc:bad-corrupted", ::fakeDecrypt)
        assertEquals(EncryptedStringCodec.ReadPlan.UnreadableEncrypted, brokenEncrypted)
        val plainWithColon = EncryptedStringCodec.planRead("abc:def", ::fakeDecrypt)
        assertEquals(EncryptedStringCodec.ReadPlan.MigratePlaintext("abc:def"), plainWithColon)
    }

    @Test
    fun clientMergeUpsertsCaseInsensitivelyWithoutMutatingOriginal() {
        val a = LanPairedClient("win-1", "PC1", "windows", "hash-a")
        val b = LanPairedClient("win-2", "PC2", "windows", "hash-b")
        val original = listOf(a, b)
        val updated = a.copy(name = "PC1-new", tokenHashHex = "hash-new").let { it.copy(clientId = "WIN-1") }
        val merged = LanCredentialCodec.mergeClients(original, updated)
        assertEquals(2, original.size)
        assertEquals("hash-a", original[0].tokenHashHex)
        assertEquals(2, merged.size)
        assertEquals("PC2", merged[0].name)
        assertEquals("WIN-1", merged[1].clientId)
        assertEquals("hash-new", merged[1].tokenHashHex)
    }

    @Test
    fun concurrentMergeUnderLockLosesNoClients() {
        val list = Collections.synchronizedList(mutableListOf<LanPairedClient>())
        val lock = Any()
        val startGate = CountDownLatch(1)
        val doneGate = CountDownLatch(8)
        val threads = (0 until 8).map { t ->
            Thread {
                startGate.await()
                repeat(25) { i ->
                    val c = LanPairedClient("client-${t * 25 + i}", "N", "windows", "h$t-$i")
                    synchronized(lock) {
                        val next = LanCredentialCodec.mergeClients(list.toList(), c)
                        list.clear()
                        list.addAll(next)
                    }
                }
                doneGate.countDown()
            }.apply { start() }
        }
        startGate.countDown()
        doneGate.await()
        threads.forEach { it.join(1000) }
        assertEquals(200, list.size)
    }

    @Test
    fun jsonCodecRoundTripsAndRejectsCorruptPayloadsWithoutOverwriting() {
        val clients = listOf(LanPairedClient("c-1", "手机", "android", "ab12"), LanPairedClient("c-2", "PC", "windows", "cd34"))
        val rawClients = LanCredentialCodec.encodeClients(clients)
        assertEquals(clients, LanCredentialCodec.decodeClients(rawClients))
        assertNull(LanCredentialCodec.decodeClients("not-json"))
        assertNull(LanCredentialCodec.decodeClients("""[{"client_id":"x"}]"""))
        assertEquals(emptyList<LanPairedClient>(), LanCredentialCodec.decodeClients("[]"))

        val peers = listOf(LanSavedPeer("dev-1", "WinHub", "windows", "192.168.1.20", 47892, "tok"))
        val rawPeers = LanCredentialCodec.encodePeers(peers)
        assertEquals(peers, LanCredentialCodec.decodePeers(rawPeers))
        assertNull(LanCredentialCodec.decodePeers("""[{"device_id":"dev-1"}]"""))
        assertNotNull(LanCredentialCodec.decodePeers("[]"))
    }
}
