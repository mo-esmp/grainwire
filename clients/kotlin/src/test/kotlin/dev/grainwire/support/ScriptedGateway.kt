@file:OptIn(ExperimentalCoroutinesApi::class)

package dev.grainwire.support

import dev.grainwire.ClientState
import dev.grainwire.ConnectException
import dev.grainwire.GrainWireClient
import dev.grainwire.GrainWireOptions
import dev.grainwire.Room
import dev.grainwire.SnapshotInfo
import dev.grainwire.internal.Accepted
import dev.grainwire.internal.TransportConnection
import dev.grainwire.internal.TransportRequest
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestCoroutineScheduler
import kotlinx.coroutines.yield
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assertions.fail

/** The room of most scripted tests. */
const val ROOM = "counter/r1"

/** A JSON object. A field whose value is null is left out; [JsonNull] is the null of JSON. */
fun json(vararg fields: Pair<String, Any?>): JsonObject =
    JsonObject(fields.filter { it.second != null }.associate { (name, value) -> name to jsonOf(value) })

private fun jsonOf(value: Any?): JsonElement = when (value) {
    is JsonElement -> value
    is String -> JsonPrimitive(value)
    is Number -> JsonPrimitive(value)
    is Boolean -> JsonPrimitive(value)
    is List<*> -> JsonArray(value.map(::jsonOf))
    else -> error("$value has no form in JSON")
}

fun value(value: Int) = json("value" to value)

val JsonElement.value: Int get() = jsonObject.getValue("value").jsonPrimitive.int

/** An event a snapshot's catch-up carries: its position in the history, and its value. */
data class Missed(val h: Long, val value: Int)

/**
 * A snapshot of a counter. A room that keeps events has [h]; the snapshot has a catch-up when [after] is given.
 */
fun snapshot(
    at: Int = 0,
    value: Int = 0,
    se: String = "e1",
    h: Long? = null,
    after: Long? = null,
    missed: List<Missed>? = null,
    gap: Boolean = false,
) = json(
    "t" to "\$snapshot",
    "room" to ROOM,
    "ri" to "i1",
    "se" to se,
    "at" to at,
    "d" to value(value),
    "members" to emptyList<Any>(),
    "you" to json("player" to "alice", "status" to "online"),
    "h" to h,
    "after" to after,
    "missed" to missed?.map { json("t" to "changed", "h" to it.h, "d" to value(it.value)) },
    "gap" to true.takeIf { gap },
)

fun changed(seq: Int, value: Int, se: String = "e1", h: Long? = null) = json(
    "t" to "changed",
    "room" to ROOM,
    "ri" to "i1",
    "se" to se,
    "seq" to seq,
    "h" to h,
    "d" to value(value),
)

/** A message that has this many bytes, with something in it that the client ignores. */
fun sized(message: JsonObject, bytes: Int): JsonObject {
    val length = JsonObject(message + ("pad" to JsonPrimitive(""))).toString().length
    return JsonObject(message + ("pad" to JsonPrimitive("x".repeat(bytes - length))))
}

/** The answers a gateway gives most often. */
val joinedReply = json("status" to "ok", "code" to "joined")
val resynced = json("status" to "ok", "code" to "resynced")
val unavailable = json("status" to "error", "code" to "unavailable")

fun ok(data: Any) = json("status" to "ok", "d" to data)

/** What the client has published. */
class Published(val topic: String, val body: JsonObject, val qos: Int, val at: Long) {
    val cmd: String get() = body.getValue("cmd").jsonPrimitive.content
}

/** A connection the client asked for. The test decides what comes of it. */
internal class ScriptedConnection(
    private val gateway: ScriptedGateway,
    val request: TransportRequest,
    /** When the client asked for it. */
    val at: Long,
) : TransportConnection {
    private val opened = CompletableDeferred<Accepted>()
    val subscribed = mutableListOf<Pair<String, Int>>()
    var probes = 0
        private set
    var username: String? = null
        private set
    var password: String? = null
        private set
    var closedByClient = false
        private set

    /** The server accepts the connection. It names each of [versions] as its protocol version, in a property of its own. */
    fun accept(
        properties: Map<String, String> = PLAYER,
        versions: List<String> = emptyList(),
        maximumQos: Int = 2,
    ) {
        val named = if (versions.isEmpty()) emptyMap() else mapOf("gw-protocol" to versions)
        opened.complete(Accepted(properties.mapValues { listOf(it.value) } + named, maximumQos))
        gateway.settle()
    }

    fun refuse(error: ConnectException) {
        opened.completeExceptionally(error)
        gateway.settle()
    }

    /** The connection ends, as the server's DISCONNECT says when it has a [reasonCode]. */
    fun end(reasonCode: Int? = null) {
        request.onClosed(this, reasonCode)
        gateway.settle()
    }

    fun deliver(payload: ByteArray) {
        request.onMessage(this, payload)
        gateway.settle()
    }

    override suspend fun open(username: String, password: String?): Accepted {
        this.username = username
        this.password = password
        return opened.await()
    }

    override suspend fun subscribe(topic: String, qos: Int) {
        subscribed.add(topic to qos)
        if (!gateway.endsOnceSubscribed) return
        request.onClosed(this, null)
        yield()
    }

    override fun publish(topic: String, payload: ByteArray, qos: Int) {
        val body = Json.parseToJsonElement(payload.decodeToString()).jsonObject
        gateway.published.add(Published(topic, body, qos, gateway.now))
    }

    override val unacknowledged: Int get() = gateway.unacknowledged

    override suspend fun probe() {
        probes++
        if (!gateway.answersProbes) CompletableDeferred<Unit>().await()
    }

    override fun close() {
        closedByClient = true
        opened.completeExceptionally(ConnectException("Closed."))
    }

    companion object {
        val PLAYER = mapOf("gw-player" to "alice")
    }
}

/** What a call that was started comes to: pending until it has a value or an error. */
class Outcome<T> {
    internal var job: Job? = null
    var result: Result<T>? = null
        internal set

    val isPending: Boolean get() = result == null

    /** What the call returned. The test fails when it is pending, or failed. */
    val value: T get() = (result ?: fail("the call is not over")).getOrThrow()

    val error: Throwable? get() = result?.exceptionOrNull()

    /** What the call failed with. The test fails when it did not fail with an [E]. */
    inline fun <reified E : Throwable> failedWith(): E =
        error as? E ?: fail("expected ${E::class.simpleName}, and the call came to $result")

    fun cancel() = job!!.cancel()
}

/**
 * A gateway the test scripts: it records what the client does, and the test decides what comes back. Time stands still
 * until the test lets it pass.
 */
internal class ScriptedGateway {
    val scheduler = TestCoroutineScheduler()
    private val dispatcher = StandardTestDispatcher(scheduler)
    private val scope = CoroutineScope(dispatcher)
    val connections = mutableListOf<ScriptedConnection>()
    val published = mutableListOf<Published>()
    var answersProbes = true

    /** How many of the client's messages wait for an acknowledgement, as the connection says. */
    var unacknowledged = 0

    /** Whether a connection ends right after its inbox was subscribed, before the client has seen that it was. */
    var endsOnceSubscribed = false
    private var client: GrainWireClient? = null

    /** How long the device has slept: the client's clock goes on then, and its timers do not. */
    private var asleep = 0L

    /** How many times the client has looked at its clock. */
    var clockReads = 0
        private set

    /** What the client's clock says. */
    val now: Long get() = scheduler.currentTime + asleep

    val connection: ScriptedConnection get() = connections.last()

    /** Runs everything that can run without time passing. */
    fun settle() = scheduler.runCurrent()

    /** Starts a call, and runs it as far as it gets without time passing. */
    fun <T> start(call: suspend () -> T): Outcome<T> {
        val outcome = Outcome<T>()
        outcome.job = scope.launch(start = CoroutineStart.UNDISPATCHED) { outcome.result = runCatching { call() } }
        settle()
        return outcome
    }

    /** The value of a call that is over without time passing. */
    fun <T> got(call: suspend () -> T): T = start(call).value

    /**
     * Starts to connect. The random spread of the back-off is in its middle: every wait is exactly the delay. Handlers run
     * where everything else does, unless [configure] says otherwise.
     */
    fun connecting(configure: GrainWireOptions.() -> Unit = {}): Outcome<GrainWireClient> = start {
        val options = GrainWireOptions().apply {
            clientId = "c1"
            handlerDispatcher = dispatcher
            configure()
        }
        GrainWireClient.connect(
            "ws://gateway.test/mqtt",
            options,
            transport = { request -> ScriptedConnection(this, request, now).also(connections::add) },
            laneDispatcher = dispatcher,
            tokenDispatcher = dispatcher,
            clock = { now.also { clockReads++ } },
            jitter = { 0.5 },
        ).also { client = it }
    }

    /** A connected client. */
    fun connected(maximumQos: Int = 2, configure: GrainWireOptions.() -> Unit = {}): GrainWireClient {
        val connecting = connecting(configure)
        connection.accept(maximumQos = maximumQos)
        return connecting.value
    }

    /** Joins the room, and answers with a first snapshot. */
    fun join(client: GrainWireClient, first: JsonObject = snapshot()): Room {
        val joins = sent("sys/join").size
        val joining = start { client.join("counter", "r1") }
        deliver(first)
        reply(untilSent("sys/join", joins + 1), joinedReply)
        return joining.value
    }

    /** The connection drops and the next one is accepted. The client then joins its rooms again. */
    fun reconnected(properties: Map<String, String> = ScriptedConnection.PLAYER, maximumQos: Int = 2) {
        val before = connections.size
        connection.end()
        pass(1000)
        assertEquals(before + 1, connections.size, "the client reconnects within a second")
        connection.accept(properties, maximumQos = maximumQos)
    }

    /** What the client has published to topics ending in `path`, oldest first. */
    fun sent(path: String): List<Published> = published.filter { it.topic.endsWith("/$path") }

    fun deliver(message: JsonObject) = connection.deliver(message.toString().encodeToByteArray())

    /** Delivers a message that has this many bytes, with something in it that the client ignores. */
    fun deliverSized(message: JsonObject, bytes: Int) = deliver(sized(message, bytes))

    fun reply(to: Published, answer: JsonObject, room: String = ROOM) =
        deliver(JsonObject(json("t" to "\$reply", "room" to room, "cmd" to to.cmd) + answer))

    fun pass(milliseconds: Long) {
        settle()
        scheduler.advanceTimeBy(milliseconds)
        settle()
    }

    /** Runs what can run without time passing until [condition] holds: for what also depends on a real thread. */
    fun settleUntil(what: String, condition: () -> Boolean) {
        val deadline = System.nanoTime() + 10_000_000_000
        settle()
        while (!condition()) {
            if (System.nanoTime() > deadline) fail<Unit>("Timed out waiting for: $what")
            Thread.sleep(1)
            settle()
        }
    }

    /** The device sleeps: the clock goes on, the timers do not. */
    fun sleep(milliseconds: Long) {
        asleep += milliseconds
    }

    /** Lets time pass until the client has published [count] messages to [path]. */
    fun untilSent(path: String, count: Int): Published {
        var passed = 0
        while (sent(path).size < count) {
            if (passed >= 20_000) fail<Unit>("The client did not publish $path number $count within 20 s.")
            pass(10)
            passed += 10
        }

        return sent(path)[count - 1]
    }

    /** True when nothing would happen however much time passed. For the end of a test: it lets that time pass. */
    fun hasNoTimers(): Boolean {
        settle()
        val before = scheduler.currentTime
        scheduler.advanceUntilIdle()
        return scheduler.currentTime == before
    }

    fun finish() {
        client?.let {
            it.close()
            settle()
            assertEquals(ClientState.DISCONNECTED, it.state)
        }
        assertTrue(hasNoTimers(), "a closed client leaves no timer behind")
    }
}

/** Runs a test against a scripted gateway, in time that the test controls. */
internal fun scripted(body: ScriptedGateway.() -> Unit) {
    val gateway = ScriptedGateway()
    gateway.body()
    gateway.finish()
}

/**
 * Records what a room shows the app: "S5" is a snapshot with value 5, "E6#2" an event with sequence number 2, "E6h9r" a
 * replayed one at history position 9, and "S5!" a snapshot that tells of a gap.
 */
fun Room.watch(seen: MutableList<String> = mutableListOf()): MutableList<String> {
    onSnapshot { view: JsonElement, info: SnapshotInfo -> seen.add("S${view.value}${if (info.historyGap) "!" else ""}") }
    on("changed") { data: JsonElement, meta ->
        val place = if (meta.replayed) "" else "#${meta.seq}"
        val position = meta.historyPosition?.let { "h$it" }.orEmpty()
        seen.add("E${data.value}$place$position${if (meta.replayed) "r" else ""}")
    }
    return seen
}

fun JsonObject.array(name: String): JsonArray = getValue(name).jsonArray
