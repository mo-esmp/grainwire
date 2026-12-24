package dev.grainwire.support

import dev.grainwire.GrainWireClient
import java.io.File
import java.net.HttpURLConnection
import java.net.ServerSocket
import java.net.URI
import java.net.URLEncoder
import java.util.concurrent.TimeUnit

/**
 * The real server the live tests run against: tests/GrainWire.TestHost, which also loses messages and cuts connections
 * when told to. One is started for the whole test run, and stopped when the JVM that runs the tests ends.
 */
object TestHost {
    /** The runtime the server runs on: the test host is built for net10.0 and net11.0. */
    private val framework = System.getenv("GRAINWIRE_TEST_FRAMEWORK") ?: "net11.0"
    private val project = File("../../tests/GrainWire.TestHost").canonicalFile

    val port: Int = ServerSocket(0).use { it.localPort }
    val url = "ws://127.0.0.1:$port/mqtt"

    init {
        val host = File(project, "bin/Debug/$framework/GrainWire.TestHost.dll")
        if (!host.exists()) {
            val build = ProcessBuilder("dotnet", "build", project.path, "-f", framework, "-v", "q").inheritIO().start()
            check(build.waitFor() == 0) { "Could not build tests/GrainWire.TestHost." }
        }

        val server = ProcessBuilder("dotnet", host.path, "--port", "$port")
            .redirectOutput(ProcessBuilder.Redirect.DISCARD)
            .redirectError(ProcessBuilder.Redirect.INHERIT)
            .start()
        Runtime.getRuntime().addShutdownHook(Thread { server.destroyForcibly().waitFor(10, TimeUnit.SECONDS) })
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(90)
        while (runCatching { ask("GET", "health") }.isFailure) {
            check(server.isAlive && System.nanoTime() < deadline) { "The test server did not start." }
            Thread.sleep(250)
        }
    }

    /** A control request. Returns the server's answer. */
    fun control(path: String): String = ask("POST", "control/$path")

    /** Loses the next [count] messages of this type to the client. */
    fun drop(client: GrainWireClient, type: String, count: Int) {
        control("drop?clientId=${client.clientId}&type=${URLEncoder.encode(type, "UTF-8")}&count=$count")
    }

    /** Cuts the client's connection, like a network failure. */
    fun disconnect(client: GrainWireClient) {
        control("disconnect?clientId=${client.clientId}")
    }

    /** Sends a user a notice from code on the server. Returns what became of it. */
    fun notify(player: String, game: String, keep: Boolean, pad: Int = 0): String =
        control("notify?player=$player&name=invite&game=$game&keep=$keep&pad=$pad")

    private fun ask(method: String, path: String): String {
        val connection = URI("http://127.0.0.1:$port/$path").toURL().openConnection() as HttpURLConnection
        connection.requestMethod = method
        connection.connectTimeout = 5_000
        connection.readTimeout = 10_000
        if (method == "POST") {
            connection.doOutput = true
            connection.outputStream.close()
        }
        return connection.inputStream.use { it.readBytes().decodeToString() }
    }
}
