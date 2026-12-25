package dev.grainwire.internal

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Test

class SystemClockTest {
    private var nanoTime = 123_456_789L
    private var timeOfDay = 1_700_000_000_000L
    private val clock = SystemClock({ nanoTime }, { timeOfDay })

    private fun pass(awake: Long, timeOfDay: Long = awake) {
        nanoTime += awake * 1_000_000
        this.timeOfDay += timeOfDay
    }

    @Test
    fun `the clock counts the time the device was awake and the time it slept`() {
        assertEquals(0, clock.now())
        pass(awake = 1_500)
        assertEquals(1_500, clock.now())
        pass(awake = 10, timeOfDay = 600_010)
        assertEquals(601_510, clock.now())
        pass(awake = 1_000)
        assertEquals(602_510, clock.now())
        pass(awake = 0, timeOfDay = 5_000)
        assertEquals(607_510, clock.now())
    }

    @Test
    fun `the clock never goes back when the time of day is set back, and still sees sleep after that`() {
        pass(awake = 1_000)
        assertEquals(1_000, clock.now())
        pass(awake = 1_000, timeOfDay = -3_600_000)
        assertEquals(2_000, clock.now())
        pass(awake = 0, timeOfDay = 60_000)
        assertEquals(62_000, clock.now())
    }

    @Test
    fun `small corrections of the time of day do not count as sleep`() {
        repeat(100) {
            pass(awake = 1_000, timeOfDay = 1_020)
            clock.now()
        }
        assertEquals(100_000, clock.now())
    }
}
