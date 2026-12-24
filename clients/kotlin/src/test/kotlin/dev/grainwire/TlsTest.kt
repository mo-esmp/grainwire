package dev.grainwire

import dev.grainwire.support.Certificate
import dev.grainwire.support.json
import kotlinx.coroutines.runBlocking
import org.junit.jupiter.api.AfterEach
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Test
import java.util.UUID

/** A connection over TLS (`wss://`), against the real server behind a certificate for `localhost`. */
class TlsTest {
    private fun trustCertificate() {
        System.setProperty("javax.net.ssl.trustStore", Certificate.store.path)
        System.setProperty("javax.net.ssl.trustStorePassword", Certificate.PASSWORD)
        System.setProperty("javax.net.ssl.trustStoreType", "PKCS12")
    }

    private val properties = listOf("trustStore", "trustStorePassword", "trustStoreType").map { "javax.net.ssl.$it" }
    private val before = properties.associateWith { System.getProperty(it) }

    @AfterEach
    fun restore() = before.forEach { (name, value) ->
        if (value == null) System.clearProperty(name) else System.setProperty(name, value)
    }

    private fun refused(url: String) {
        val error = assertThrows(ConnectException::class.java) { runBlocking { GrainWireClient.connect(url) } }
        assertNull(error.reasonCode)
    }

    @Test
    fun `connects over TLS to a host whose certificate is trusted`() = Certificate.network().use { network ->
        trustCertificate()
        runBlocking {
            GrainWireClient.connect("wss://localhost:${network.port}/mqtt").use { client ->
                val room = client.join("counter", UUID.randomUUID().toString(), create = true)
                assertEquals(2, room.request<_, Int>("add", json("amount" to 2)))
            }
        }
    }

    @Test
    fun `refuses a certificate that nobody it trusts has signed`() = Certificate.network().use { network ->
        refused("wss://localhost:${network.port}/mqtt")
    }

    @Test
    fun `refuses a trusted certificate that is for another host`() = Certificate.network().use { network ->
        trustCertificate()
        refused("wss://127.0.0.1:${network.port}/mqtt")
    }
}
