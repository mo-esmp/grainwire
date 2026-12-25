package dev.grainwire.internal

/** The time in milliseconds, from any starting point. It never goes back. */
internal fun interface Clock {
    fun now(): Long
}

/**
 * A clock that goes on while the device sleeps.
 *
 * `System.nanoTime()` stands still while a phone is suspended, and the time of day does not, but the time of day can be
 * set. So this counts with the first, and adds what the time of day moved ahead of it by. Setting the time of day forward
 * looks like sleep; the client then checks its connection for nothing, which does no harm.
 *
 * Not safe for use by more than one thread at a time.
 */
internal class SystemClock(
    private val nanoTime: () -> Long = System::nanoTime,
    private val timeOfDay: () -> Long = System::currentTimeMillis,
) : Clock {
    private val startedAt = nanoTime()
    private val startedAtTimeOfDay = timeOfDay()
    private var asleep = 0L

    /** How far the time of day was ahead of the first clock when they were last compared. */
    private var ahead = 0L

    override fun now(): Long {
        val awake = (nanoTime() - startedAt) / 1_000_000
        val nowAhead = timeOfDay() - startedAtTimeOfDay - awake
        // Less than this is the time of day being corrected in small steps.
        if (nowAhead - ahead > 1000) asleep += nowAhead - ahead
        ahead = nowAhead
        return awake + asleep
    }
}
