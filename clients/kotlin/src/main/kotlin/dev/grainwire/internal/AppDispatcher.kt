package dev.grainwire.internal

import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlin.coroutines.CoroutineContext

/**
 * Runs the app's code where the app chose, and never on the thread that hands it over: that is the client's lane, which
 * everything the client does would then wait for. An `Executor` may run what it is given at once, on the thread that calls
 * it (`Runnable::run` does), and so does [Dispatchers.Unconfined]. What one of those is given runs on [elsewhere] instead.
 *
 * @param elsewhere Runs one thing at a time, in order, on threads that the app may block.
 */
internal class AppDispatcher(
    private val chosen: CoroutineDispatcher,
    private val elsewhere: CoroutineDispatcher = threadsTheAppMayBlock(),
) : CoroutineDispatcher() {
    override fun dispatch(context: CoroutineContext, block: Runnable) {
        if (chosen === Dispatchers.Unconfined) return elsewhere.dispatch(context, block)
        val caller = Thread.currentThread()

        // Only ever read on the caller's own thread, so it needs no lock.
        var handingOver = true
        chosen.dispatch(context) {
            if (Thread.currentThread() === caller && handingOver) elsewhere.dispatch(context, block) else block.run()
        }
        handingOver = false
    }
}

private fun threadsTheAppMayBlock() = Dispatchers.IO.limitedParallelism(1)
