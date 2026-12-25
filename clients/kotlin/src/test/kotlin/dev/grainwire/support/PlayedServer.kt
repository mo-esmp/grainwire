package dev.grainwire.support

import java.io.DataInputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.util.Base64
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.concurrent.thread

/** A server that the test plays itself: the client's connections, as MQTT packets over WebSockets. */
class PlayedServer : AutoCloseable {
    private val listener = ServerSocket(0, 50, InetAddress.getLoopbackAddress())
    val connections = CopyOnWriteArrayList<PlayedConnection>()
    val url: String get() = "ws://127.0.0.1:${listener.localPort}/mqtt"

    init {
        thread(isDaemon = true) {
            while (true) connections.add(PlayedConnection(runCatching { listener.accept() }.getOrNull() ?: break))
        }
    }

    override fun close() {
        listener.close()
        connections.forEach(PlayedConnection::close)
    }
}

/** One connection: the MQTT packets the client has sent, and a way to send it bytes. */
class PlayedConnection(private val socket: Socket) : AutoCloseable {
    val packets = CopyOnWriteArrayList<ByteArray>()

    /** Whether the client has ended the connection. */
    @Volatile
    var ended = false
        private set

    init {
        thread(isDaemon = true) {
            runCatching { read(DataInputStream(socket.getInputStream().buffered())) }
            ended = true
        }
    }

    /** Sends bytes, at most 65,535, as one WebSocket message. */
    fun send(bytes: ByteArray) {
        val header = byteArrayOf(0x82.toByte()) + if (bytes.size < 126) {
            byteArrayOf(bytes.size.toByte())
        } else {
            ByteBuffer.allocate(3).put(126).putShort(bytes.size.toShort()).array()
        }
        socket.getOutputStream().write(header + bytes)
    }

    fun send(vararg bytes: Int) = send(ByteArray(bytes.size) { bytes[it].toByte() })

    override fun close() = socket.close()

    private fun read(input: DataInputStream) {
        val lines = generateSequence { input.readHttpLine().ifEmpty { null } }.toList()
        val key = lines.first { it.startsWith("sec-websocket-key:", ignoreCase = true) }.substringAfter(':').trim()
        val digest = MessageDigest.getInstance("SHA-1").digest("${key}258EAFA5-E914-47DA-95CA-C5AB0DC85B11".toByteArray())
        val answer = listOf(
            "HTTP/1.1 101 Switching Protocols",
            "Upgrade: websocket",
            "Connection: Upgrade",
            "Sec-WebSocket-Protocol: mqtt",
            "Sec-WebSocket-Accept: ${Base64.getEncoder().encodeToString(digest)}",
        )
        socket.getOutputStream().write(answer.joinToString("") { "$it\r\n" }.plus("\r\n").toByteArray())

        var stream = ByteArray(0)
        while (true) {
            val opcode = input.readUnsignedByte() and 0x0f
            val short = input.readUnsignedByte() and 0x7f
            val mask = ByteArray(4)
            val bytes = ByteArray(if (short == 126) input.readUnsignedShort() else short)
            input.readFully(mask)
            input.readFully(bytes)
            if (opcode == 8) return
            for (i in bytes.indices) bytes[i] = (bytes[i].toInt() xor mask[i % 4].toInt()).toByte()
            if (opcode <= 2) stream += bytes

            // All the packets here are short, with a length of one byte.
            while (stream.size >= 2 && stream.size >= 2 + stream[1]) {
                packets.add(stream.copyOf(2 + stream[1]))
                stream = stream.copyOfRange(2 + stream[1], stream.size)
            }
        }
    }

    private fun DataInputStream.readHttpLine(): String {
        val line = StringBuilder()
        while (true) {
            val byte = readUnsignedByte()
            if (byte == '\n'.code) return line.toString().trimEnd()
            line.append(byte.toChar())
        }
    }
}
