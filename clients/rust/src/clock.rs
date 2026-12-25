use std::time::{Duration, SystemTime, UNIX_EPOCH};

use tokio::time::Instant;

/// More than a timer is ever late: the computer slept.
pub(crate) const SUSPENDED: Duration = Duration::from_secs(5);

/// What the clocks of the system say, each since a moment of its own.
#[derive(Clone, Copy)]
pub(crate) struct Reading {
    pub(crate) monotonic: Duration,
    pub(crate) wall: Duration,
}

/// The time since the client was made, which goes on while the computer sleeps, and never goes back. The monotonic clock
/// stands still in a sleep on some systems, and the wall clock can be set: only a leap of the latter counts.
pub(crate) struct Clock {
    read: Box<dyn Fn() -> Reading + Send>,
    last: Reading,
    elapsed: Duration,
}

impl Clock {
    pub(crate) fn new(read: impl Fn() -> Reading + Send + 'static) -> Self {
        Self { last: read(), read: Box::new(read), elapsed: Duration::ZERO }
    }

    pub(crate) fn of_the_system() -> Self {
        let start = Instant::now();
        Self::new(move || Reading {
            monotonic: start.elapsed(),
            wall: SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default(),
        })
    }

    pub(crate) fn now(&mut self) -> Duration {
        let now = (self.read)();
        let passed = now.monotonic.saturating_sub(self.last.monotonic);
        let by_the_wall = now.wall.saturating_sub(self.last.wall);
        self.last = now;
        self.elapsed += if by_the_wall > passed + SUSPENDED { by_the_wall } else { passed };
        self.elapsed
    }
}
