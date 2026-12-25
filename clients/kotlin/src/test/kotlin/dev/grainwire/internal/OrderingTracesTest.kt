package dev.grainwire.internal

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.long
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertThrows
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.CsvSource
import java.io.File

/** The ordering traces that every client's tests run (docs/client-conformance.md says how to read them). */
class OrderingTracesTest {
    @ParameterizedTest
    @CsvSource("stream.json, 22", "history.json, 15", "handler-queue.json, 7", "random.json, 300")
    fun `C33 every ordering trace gives the app what it says`(file: String, count: Int) {
        val traces = Json.parseToJsonElement(File(DIRECTORY, file).readText()).jsonObject.getValue("traces").jsonArray
        assertEquals(count, traces.size)
        for (trace in traces) run(trace.jsonObject)
    }

    @Test
    fun `every file of traces is run`() {
        val files = File(DIRECTORY).list()!!.sorted()
        assertEquals(listOf("handler-queue.json", "history.json", "random.json", "stream.json"), files)
    }

    @Test
    fun `a trace that ends when something arrives is checked for the tick of that moment`() {
        // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
        val steps = """
            {"ms": 0, "snapshot": {"ri": "i1", "se": "e1", "at": 0}, "gives": ["snapshot i1/e1/0"]},
            {"ms": 10, "event": {"ri": "i1", "se": "e1", "seq": 2}},
            {"ms": 260, "event": {"ri": "i1", "se": "e1", "seq": 3}}"""
        fun trace(name: String, steps: String) =
            Json.parseToJsonElement("""{"name": "$name", "steps": [$steps]}""").jsonObject
        val error = assertThrows(AssertionError::class.java) { run(trace("short", steps)) }
        assertTrue("short: the tick at 260 ms, after the last step" in error.message!!, error.message)
        run(trace("whole", """$steps, {"ms": 260, "gives": ["sync"]}"""))
    }

    private fun run(trace: JsonObject) {
        val name = trace.text("name")
        val options = trace["options"]?.jsonObject ?: JsonObject(emptyMap())
        val defaults = OrderingOptions()
        val engine = OrderingEngine(
            OrderingOptions(
                options.number("gapWaitMs") ?: defaults.gapWait,
                options.number("syncIntervalMs") ?: defaults.syncInterval,
                options.number("syncRetryMs") ?: defaults.syncRetry,
                options.number("maxBuffered")?.toInt() ?: defaults.maxBuffered,
                options.number("maxBufferedBytes") ?: defaults.maxBufferedBytes,
            ),
            now = 0,
        )
        var ticked = 0L

        // The client sleeps until nextTick, so that has to be the very moment at which a tick asks for a sync.
        fun tick(now: Long): List<OrderingAction> {
            val next = engine.nextTick
            val actions = engine.tick(now)
            assertEquals(next != null && now >= next, actions.isNotEmpty(), "$name: nextTick is $next at $now ms")
            return actions
        }

        // Every tick the trace does not mention gives nothing.
        fun silentUntil(ms: Long, where: String) {
            while (ticked + TICK <= ms) {
                ticked += TICK
                assertEquals(emptyList<String>(), shown(tick(ticked)), "$name: the tick at $ticked ms, $where")
            }
        }

        fun apply(step: JsonObject, ms: Long): List<OrderingAction> {
            step["event"]?.let { return engine.receiveEvent(message("changed", it) as EventMessage, ms) }
            step["snapshot"]?.let { return engine.receiveSnapshot(message("\$snapshot", it) as SnapshotMessage, ms) }
            step["resynced"]?.jsonObject?.let {
                return engine.confirmResynced(it.text("ri"), it.text("se"), it.number("at"), ms)
            }
            if ("inSync" in step) return engine.confirmInSync(ms)
            if ("joined" in step) return emptyList<OrderingAction>().also { engine.expectBaseline(ms) }
            step.number("notGiven")?.let { from -> return emptyList<OrderingAction>().also { engine.historyNotGiven(from) } }
            ticked = ms
            return tick(ms)
        }

        var last = 0L
        for ((index, entry) in trace.getValue("steps").jsonArray.withIndex()) {
            val step = entry.jsonObject
            last = step.number("ms")!!

            // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
            silentUntil(last - 1, "before step $index")
            val gives = step["gives"]?.jsonArray.orEmpty().map { it.jsonPrimitive.content }
            assertEquals(gives, shown(apply(step, last)), "$name: step $index, at $last ms")
            step["current"]?.jsonObject?.let {
                val position = StreamPosition(it.text("ri"), it.text("se"), it.number("seq")!!, it.number("h"))
                assertEquals(position, engine.current, "$name: after step $index, at $last ms")
            }
        }

        // The tick of the last moment, when the last step is something that arrives.
        silentUntil(last, "after the last step")
    }

    /** The message as the wire has it, read by the client's own parser. It counts for as many bytes as the trace says. */
    private fun message(type: String, fields: JsonElement): InboxMessage {
        val message = fields.jsonObject.toMutableMap()
        message["t"] = JsonPrimitive(type)
        message["room"] = JsonPrimitive("counter/r1")
        if (type == "\$snapshot") {
            message["you"] = JsonObject(mapOf("player" to JsonPrimitive("p"), "status" to JsonPrimitive("online")))
            message["missed"]?.let { missed ->
                message["missed"] =
                    JsonArray(missed.jsonArray.map { JsonObject(mapOf("t" to JsonPrimitive("said"), "h" to it)) })
            }
        }
        return messageOf(JsonObject(message), fields.jsonObject.number("bytes")?.toInt() ?: 0)!!
    }

    private fun shown(actions: List<OrderingAction>): List<String> = actions.flatMap { action ->
        when (action) {
            is SendSync -> listOf("sync")
            is ApplyEvent -> action.event.run { listOf("event $ri/$se/$seq") }
            is ApplySnapshot -> action.replayed.map { "replayed ${it.h}" } +
                action.snapshot.run { "snapshot $ri/$se/$at${if (action.historyGap) " gap" else ""}" }
        }
    }

    private fun JsonObject.text(name: String): String? = this[name]?.jsonPrimitive?.contentOrNull

    private fun JsonObject.number(name: String): Long? = this[name]?.jsonPrimitive?.long

    private companion object {
        const val DIRECTORY = "../../docs/protocol-golden/ordering"
        const val TICK = 10L
    }
}
