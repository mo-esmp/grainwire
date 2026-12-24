package dev.grainwire.support

import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.file.Files
import java.security.KeyStore
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import kotlin.concurrent.thread

/** Passes TCP connections on to the test server, and can go silent like a network that is gone. */
class Network(
    private val listener: ServerSocket = ServerSocket(0, 50, InetAddress.getLoopbackAddress()),
) : AutoCloseable {
    private val sockets = CopyOnWriteArrayList<Socket>()

    /** Connections made so far, and how many of them the client has closed. */
    val opened = AtomicInteger()
    val closed = AtomicInteger()
    val port: Int get() = listener.localPort

    @Volatile
    private var silent = 0

    init {
        thread(isDaemon = true) {
            while (true) pass(runCatching { listener.accept() }.getOrNull() ?: break)
        }
    }

    /** The connections that are there pass nothing on any more. New ones work. */
    fun loseConnections() {
        silent = opened.get()
    }

    private fun pass(client: Socket) {
        val number = opened.incrementAndGet()
        val server = Socket(InetAddress.getLoopbackAddress(), TestHost.port)
        sockets.addAll(listOf(client, server))
        copy(number, client, server) { closed.incrementAndGet() }
        copy(number, server, client) {}
    }

    private fun copy(number: Int, from: Socket, to: Socket, ended: () -> Unit) = thread(isDaemon = true) {
        // It ends when either side is closed, or, with TLS, does not trust the other.
        runCatching {
            val bytes = ByteArray(8192)
            while (true) {
                val size = from.getInputStream().read(bytes)
                if (size < 0) break
                if (number > silent) to.getOutputStream().write(bytes, 0, size)
            }
        }
        ended()
        runCatching { to.close() }
    }

    override fun close() {
        listener.close()
        sockets.forEach { runCatching { it.close() } }
    }
}

/** A certificate for the host name `localhost`, made for one test run. */
object Certificate {
    const val PASSWORD = "changeit"

    /** The certificate with its key: what a server has, and what a client that trusts it can use as its trust store. */
    val store: File = Files.createTempDirectory("grainwire-tls").resolve("localhost.p12").toFile()

    init {
        val keytool = File(System.getProperty("java.home"), "bin/keytool").path
        val made = ProcessBuilder(
            keytool, "-genkeypair", "-alias", "localhost", "-dname", "CN=localhost", "-ext", "san=dns:localhost",
            "-keyalg", "EC", "-validity", "2", "-storetype", "PKCS12", "-keystore", store.path, "-storepass", PASSWORD,
        ).redirectErrorStream(true).redirectOutput(ProcessBuilder.Redirect.DISCARD).start()
        check(made.waitFor() == 0) { "keytool could not make a certificate." }
        store.deleteOnExit()
        store.parentFile.deleteOnExit()
    }

    /** The test server behind TLS with this certificate. */
    fun network(): Network {
        val keys = KeyStore.getInstance(store, PASSWORD.toCharArray())
        val managers = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
        managers.init(keys, PASSWORD.toCharArray())
        val context = SSLContext.getInstance("TLS").apply { init(managers.keyManagers, null, null) }
        return Network(context.serverSocketFactory.createServerSocket(0, 50, InetAddress.getLoopbackAddress()))
    }
}
