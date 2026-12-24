package dev.grainwire

import dev.grainwire.support.Certificate
import dev.grainwire.support.TestHost
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import java.io.File
import java.util.concurrent.TimeUnit

/** The app of src/shrunkApp after R8 has shrunk it with the rules this library brings along, against the real server. */
class ShrunkAppTest {
    private fun run(url: String, vararg options: String) {
        val java = File(System.getProperty("java.home"), "bin/java").path
        val command = listOf(java, *options, "-cp", System.getProperty("shrunkApp"), "dev.grainwire.shrunk.MainKt", url)
        val app = ProcessBuilder(command).redirectErrorStream(true).start()
        try {
            val output = app.inputStream.bufferedReader().readText()
            assertTrue(app.waitFor(60, TimeUnit.SECONDS), output)
            assertEquals(0, app.exitValue(), output)
            assertTrue("The shrunk app works." in output, output)
        } finally {
            app.destroyForcibly()
        }
    }

    @Test
    fun `an app that was shrunk still works`() = run(TestHost.url)

    @Test
    fun `an app that was shrunk still works over TLS`() = Certificate.network().use { network ->
        run(
            "wss://localhost:${network.port}/mqtt",
            "-Djavax.net.ssl.trustStore=${Certificate.store.path}",
            "-Djavax.net.ssl.trustStorePassword=${Certificate.PASSWORD}",
            "-Djavax.net.ssl.trustStoreType=PKCS12",
        )
    }
}
