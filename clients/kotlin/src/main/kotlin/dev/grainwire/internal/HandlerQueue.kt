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
 * @param onError Called with what a handler throws, where the handler ran.
 * @param onCaughtUp Called once after [tellWhenCaughtUp], where the handlers run.
 */
internal class HandlerQueue(
    private val limit: Int,
    dispatcher: CoroutineDispatcher,
    private val onError: (Throwable) -> Unit,
    private val onCaughtUp: () -> Unit,
) {
    // Not the scope of the client's lane: what waits when the client is closed still runs, the news of its closing with it.
    private val scope = CoroutineScope(dispatcher)
    private val lock = Any()

    // Guarded by the lock.
    private val waiting = ArrayDeque<() -> Unit>()
    private var running = false
    private var telling = false

    /**
     * Whether the handler calls of one more message may be queued: they fit under the limit, or nothing is waiting (so a
     * message with more handlers than the limit is not held back for good).
     */
    fun hasRoom(calls: Int): Boolean = synchronized(lock) { waiting.isEmpty() || waiting.size + calls <= limit }

    /** True once the app has worked off at least half of what may wait. When it has not, [onCaughtUp] tells once it has. */
    fun tellWhenCaughtUp(): Boolean = synchronized(lock) {
        telling = !hasCaughtUp
        !telling
    }

    fun <F> add(handler: Handler<F>, call: (F) -> Unit) = add { if (!handler.removed) call(handler.function) }

    private fun add(call: () -> Unit) {
        synchronized(lock) {
            waiting.addLast(call)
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
                call()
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

    private val hasCaughtUp get() = waiting.size <= limit / 2

    private companion object {
        /** How many handlers are called before other work on the same dispatcher gets a turn. */
        const val TURN = 32
    }
}
