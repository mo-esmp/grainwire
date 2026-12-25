package dev.grainwire.internal

import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch
import kotlinx.coroutines.yield

/** A handler the app added. It is not called any more once it was removed, even for what waits for it already. */
internal class Handler<F>(val function: F) {
    @Volatile
    var removed = false
}

/**
 * Runs the app's handlers one at a time, in the order they were queued, on the dispatcher the app chose. However slow a
 * handler is, the client keeps reading its connection: what waits for the app waits here, where it is counted.
 *
 * @param limit How many calls may wait. The queue does not enforce it: callers ask [hasRoom] before they queue the calls
 * of a message that may be skipped, and queue the few that must not be lost (a closure, a state change) regardless.
 * @param maxBytes How many bytes the messages those calls are for may have. The same holds for it.
 * @param onError Called with what a handler throws, where the handler ran.
 * @param onCaughtUp Called once after [tellWhenCaughtUp], where the handlers run.
 */
internal class HandlerQueue(
    private val limit: Int,
    private val maxBytes: Long,
    dispatcher: CoroutineDispatcher,
    private val onError: (Throwable) -> Unit,
    private val onCaughtUp: () -> Unit,
) {
    // Not the scope of the client's lane: what waits when the client is closed still runs, the news of its closing with it.
    private val scope = CoroutineScope(dispatcher)
    private val lock = Any()

    // Guarded by the lock.
    private val waiting = ArrayDeque<Call>()
    private var waitingBytes = 0L
    private var running = false
    private var telling = false

    /**
     * Whether the handler [calls] of one more message, of [size] bytes, may be queued: they fit under the limits, or nothing
     * is waiting (so a message with more handlers than the limit is not held back for good).
     */
    fun hasRoom(calls: Int, size: Int): Boolean = synchronized(lock) {
        waiting.isEmpty() || (waiting.size + calls <= limit && waitingBytes + size <= maxBytes)
    }

    /** True once the app has worked off at least half of what may wait. When it has not, [onCaughtUp] tells once it has. */
    fun tellWhenCaughtUp(): Boolean = synchronized(lock) {
        telling = !hasCaughtUp
        !telling
    }

    /** Queues a call. [size] is its share of the bytes of the message it is for (see [share]). */
    fun <F> add(handler: Handler<F>, size: Int = 0, call: (F) -> Unit) =
        add(Call(size) { if (!handler.removed) call(handler.function) })

    private fun add(call: Call) {
        synchronized(lock) {
            waiting.addLast(call)
            waitingBytes += call.size
            if (running) return
            running = true
        }

        scope.launch { run() }
    }

    private suspend fun run() {
        var called = 0
        while (true) {
            var tell = false
            val call = synchronized(lock) {
                val next = waiting.removeFirstOrNull()
                if (next != null) waitingBytes -= next.size
                if (telling && hasCaughtUp) {
                    telling = false
                    tell = true
                }

                if (next == null) running = false
                next
            }

            if (tell) onCaughtUp()
            if (call == null) return
            try {
                call.run()
            } catch (error: Throwable) {
                tellApp(error)
            }

            // On a dispatcher the app shares with other work, such as Android's main thread, that work gets its turn.
            if (++called % TURN == 0) yield()
        }
    }

    private fun tellApp(error: Throwable) = try {
        onError(error)
    } catch (another: Throwable) {
        // The queue goes on whatever the app's own handler of errors does.
        val thread = Thread.currentThread()
        thread.uncaughtExceptionHandler.uncaughtException(thread, another)
    }

    private val hasCaughtUp get() = waiting.size <= limit / 2 && waitingBytes <= maxBytes / 2

    private class Call(val size: Int, val run: () -> Unit)

    companion object {
        /** How many handlers are called before other work on the same dispatcher gets a turn. */
        private const val TURN = 32

        /** What each call counts for when a message of [size] bytes is shared by its [calls]. */
        fun share(size: Int, calls: Int): Int = if (calls == 0 || size == 0) 0 else (size - 1) / calls + 1
    }
}
