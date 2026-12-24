package dev.grainwire.internal

import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlin.coroutines.EmptyCoroutineContext

/**
 * The one lane that owns all state of a client: everything that reads or changes it runs here, one piece at a time, in
 * the order in which it was posted. Nothing on the lane waits, and none of the app's code runs on it.
 *
 * @param dispatcher Runs one thing at a time, in order.
 */
internal class Lane(private val dispatcher: CoroutineDispatcher) {
    /** For what takes time, such as connecting or a timer. */
    val scope = CoroutineScope(SupervisorJob() + dispatcher)

    /** Runs [block] on the lane after everything that was posted before it. Works after [scope] was cancelled, too. */
    fun post(block: Runnable) = dispatcher.dispatch(EmptyCoroutineContext, block)
}
