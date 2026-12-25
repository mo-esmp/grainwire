package grainwire

import "time"

// suspended is how late a timer has to be to mean that the computer slept, or that the program stood still.
const suspended = 5 * time.Second

// newClock returns a clock that never goes back, and goes on while the computer sleeps. It counts from the first call.
//
// Go's own monotonic clock stands still in the sleep of a Linux or macOS computer. The wall clock does not, but it can be
// set. So the time is that of the monotonic clock, plus every leap of the wall clock past it. When someone sets the wall
// clock forward, that looks like a sleep: the client then checks its connection, which does no harm.
func newClock(read func() clockReading) func() time.Duration {
	last := read()
	var elapsed time.Duration
	return func() time.Duration {
		now := read()
		passed := now.monotonic - last.monotonic
		if wall := now.wall.Sub(last.wall); wall-passed > suspended {
			passed = wall
		}
		last = now
		elapsed += passed
		return elapsed
	}
}

type clockReading struct {
	monotonic time.Duration
	wall      time.Time
}

func systemClock() func() clockReading {
	start := time.Now()
	return func() clockReading {
		now := time.Now()
		return clockReading{now.Sub(start), now.Round(0)} // which takes the monotonic reading away
	}
}
